using A2A;
using CampusMesh.Shared;

namespace Concierge;

/// <summary>
/// The only A2A client and the owner of every final answer.
/// Order of work for each message: safety → identity step → paused task → route → (identity) → A2A tasks.
/// Never answers another office's questions itself.
/// </summary>
public sealed class ConciergeAgent(AgentDirectory directory, Router router, Localizer localizer, AnswerCache cache)
{
    private static readonly HashSet<string> PrivateSkills =
        ["hold-status", "transcript", "fee-balance", "payment-plan", "password-reset", "lms-access"];

    public async Task HandleAsync(Session s, string text, Turn t)
    {
        await s.Gate.WaitAsync();
        try
        {
            await HandleCoreAsync(s, text.Trim(), t);
            var translated = await localizer.ToLanguageAsync(t.Messages, s.Language);
            if (!ReferenceEquals(translated, t.Messages)) { t.Messages.Clear(); t.Messages.AddRange(translated); }
        }
        finally
        {
            s.Gate.Release();
        }
    }

    private async Task HandleCoreAsync(Session s, string text, Turn t)
    {
        // Phase 5: safety comes first: before identity, before routing, even in the middle of another flow.
        if (Safety.IsWellbeingRisk(text))
        {
            s.Waiting = null;
            s.Step = Session.IdentityStep.None;
            Handoff.ToCounselor(s, text, t);
            t.Say("I'm connecting you with a counselor right now. If you are in danger, please call [local emergency number].");
            return;
        }

        switch (s.Step)
        {
            case Session.IdentityStep.AskStudentId:
                if (!Identity.LooksLikeStudentId(text))
                {
                    t.Say("Student IDs look like S1001. What is yours?");
                    return;
                }
                s.CandidateId = text.ToUpperInvariant();
                s.ExpectedCode = Identity.SendCode(s.CandidateId, t);
                s.Step = Session.IdentityStep.AskCode;
                t.Say("I've sent a 6-digit code to the phone on file. Please enter it.");
                return;

            case Session.IdentityStep.AskCode:
                if (text != s.ExpectedCode)
                {
                    if (++s.FailedCodes >= 3)
                    {
                        s.Step = Session.IdentityStep.None;
                        s.Waiting = null;
                        t.Say("I couldn't verify your identity, so I can't share private records. Please visit Student Services.");
                    }
                    else t.Say("That code didn't match. Please try again.");
                    return;
                }
                s.StudentRef = s.CandidateId;
                s.Step = Session.IdentityStep.None;
                s.FailedCodes = 0;
                t.Log($"✔ Identity checked for {s.StudentRef}; case {s.CaseId} marked \"checked\".");
                if (s.Waiting is { } waiting)
                {
                    s.Waiting = null;
                    await RunSkillsAsync(s, waiting.Text, waiting.Skills, t);
                }
                else t.Say("Thanks, you're verified. How can I help?");
                return;
        }

        if (s.Paused is { } paused)
        {
            await ContinuePausedAsync(s, paused, text, t);
            return;
        }

        var route = await router.RouteAsync(text);
        s.Language = route.Language;
        t.Log($"Route ({(router.UsesLlm ? "LLM" : "keywords")}): [{string.Join(", ", route.Skills)}], language={route.Language}");

        if (route.Skills.Count == 0)
        {
            t.Say("I can help with registration holds, deadlines, transcripts, fees and payment plans, passwords, Wi-Fi and Moodle. What do you need?");
            return;
        }

        if (route.Skills.Any(PrivateSkills.Contains) && s.StudentRef is null)
        {
            s.Waiting = new PendingRequest(text, route.Skills);
            s.Step = Session.IdentityStep.AskStudentId;
            t.Say("To protect your records I need to check it's you. What is your student ID?");
            return;
        }

        await RunSkillsAsync(s, text, route.Skills, t);
    }

    /// <summary>Phase 4: independent skills run in parallel; each has its own deadline.</summary>
    private async Task RunSkillsAsync(Session s, string text, List<string> skills, Turn t)
    {
        if (skills.Count > 1) t.Log($"Calling {skills.Count} agents in parallel.");
        await Task.WhenAll(skills.Select(skill => RunSkillAsync(s, text, skill, t)));
    }

    private async Task RunSkillAsync(Session s, string text, string skill, Turn t)
    {
        if (cache.TryGet(skill, out var cached))
        {
            t.Log($"Cache hit for public skill '{skill}'; no agent call.");
            t.Say(cached);
            return;
        }

        var entry = await directory.FindAsync(skill);
        if (entry is null)
        {
            Handoff.ToStaff(s, $"No agent available for skill '{skill}'.", t);
            t.Say("That office's assistant isn't available right now. I've passed your request to a staff member.");
            return;
        }

        var data = new CaseData(s.CaseId, PrivateSkills.Contains(skill) ? s.StudentRef : null, skill, Hops: 1);
        t.Log($"→ A2A task to {entry.Card.Name} · skill={skill} · contextId={s.CaseId} · hop 1");
        await SendAndProcessAsync(s, entry, skill, text, data, continueTaskId: null, t);
    }

    private async Task ContinuePausedAsync(Session s, PausedTask paused, string text, Turn t)
    {
        var entry = await directory.FindAsync(paused.Skill);
        s.Paused = null;
        if (entry is null)
        {
            Handoff.ToStaff(s, $"{paused.AgentName} went away during task {paused.TaskId}.", t);
            t.Say("I lost contact with that office. A staff member will follow up.");
            return;
        }

        if (text.Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            var canceled = await entry.Client.CancelTaskAsync(new CancelTaskRequest { Id = paused.TaskId });
            Record(s, entry, paused.Skill, canceled, "canceled by student");
            t.Log($"← {entry.Card.Name}: task {Short(paused.TaskId)} {canceled.Status.State}");
            t.Say("Okay, I've canceled that request.");
            return;
        }

        var data = new CaseData(s.CaseId, s.StudentRef, paused.Skill, Hops: 1);
        t.Log($"→ A2A continue task {Short(paused.TaskId)} at {entry.Card.Name} (same taskId, same contextId)");
        await SendAndProcessAsync(s, entry, paused.Skill, text, data, paused.TaskId, t);
    }

    private async Task SendAndProcessAsync(
        Session s, AgentDirectory.Entry entry, string skill, string text, CaseData data, string? continueTaskId, Turn t)
    {
        AgentTask task;
        try
        {
            // Phase 4: progress streams in over SSE ("checking with the bank…") while the student waits.
            task = await MeshClient.SendAsync(entry.Client, text, data, continueTaskId,
                onProgress: note => t.Log($"   … {entry.Card.Name}: {note}"));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or A2AException or InvalidOperationException)
        {
            Handoff.ToStaff(s, $"{entry.Card.Name} did not answer ({ex.GetType().Name}).", t);
            t.Say($"{OfficeName(entry)} didn't answer in time. I've passed your case to a staff member.");
            return;
        }

        var reply = ReplyGuard.Clean(Mesh.TextOf(task.Status.Message), entry.Card.Name, t);
        Record(s, entry, skill, task, reply);
        t.Log($"← {entry.Card.Name}: task {Short(task.Id)} {task.Status.State}" +
              (task.Artifacts is { Count: > 0 } a ? $" · {a.Count} artifact(s)" : ""));

        foreach (var part in Mesh.UrlParts(task))
            t.Link(part.Filename ?? "Link", part.Url!);

        switch (task.Status.State)
        {
            case TaskState.Completed:
                t.Say(reply);
                cache.Put(skill, reply);
                if (skill == "hold-status") await FollowFinanceHoldAsync(s, task, t);
                break;

            case TaskState.InputRequired:
                s.Paused = new PausedTask(skill, task.Id, entry.Card.Name);
                t.Say(reply);
                break;

            case TaskState.AuthRequired:
                s.StudentRef = null;
                s.Waiting = new PendingRequest(text, [skill]);
                s.Step = Session.IdentityStep.AskStudentId;
                t.Say("That office needs to confirm your identity first. What is your student ID?");
                break;

            default: // rejected, failed, canceled
                Handoff.ToStaff(s, $"{entry.Card.Name} ended task {task.Id} as {task.Status.State}: {reply}", t);
                t.Say($"{OfficeName(entry)} couldn't complete this ({reply}). I've passed your case, with its full history, to a staff member.");
                break;
        }
    }

    /// <summary>Example 1 (slide 16): a finance hold leads straight into a Finance task, in the same case.</summary>
    private async Task FollowFinanceHoldAsync(Session s, AgentTask holdTask, Turn t)
    {
        var report = Mesh.ReadArtifactData<HoldReport>(holdTask);
        if (report?.Holds.Any(h => h.Type == "finance") != true) return;
        t.Say("This is a finance hold. Let me check with Finance so you can clear it now.");
        await RunSkillAsync(s, "Help me clear my finance hold", "payment-plan", t);
    }

    private static void Record(Session s, AgentDirectory.Entry entry, string skill, AgentTask task, string note) =>
        s.History.Add(new CaseEvent(DateTimeOffset.Now, entry.Card.Name, skill, task.Id, task.Status.State.ToString(), note));

    private static string OfficeName(AgentDirectory.Entry e) => e.Card.Name.Replace(" Agent", "");
    private static string Short(string id) => id.Length > 8 ? id[..8] : id;
}

public sealed record HoldReport(List<HoldInfo> Holds);
public sealed record HoldInfo(string Type, string Reason);
