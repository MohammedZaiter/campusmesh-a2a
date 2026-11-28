using A2A;
using CampusMesh.Shared;

namespace RegistrarAgent;

/// <summary>Registrar agent. Can: hold status, deadlines, transcripts. Never: change grades or waive prerequisites.</summary>
public sealed class RegistrarHandler(RegistrarData db, IHttpContextAccessor http, ILogger<RegistrarHandler> log) : IAgentHandler
{
    public static AgentCard Card(string endpointUrl) => Mesh.Card(
        "Registrar Agent",
        "Registrar's office: registration holds, academic calendar, transcript requests.",
        endpointUrl,
        Mesh.Skill("hold-status", "Registration hold status", "Explains why a student's registration is blocked.", "registration", "holds"),
        Mesh.Skill("deadlines", "Academic deadlines", "Current-term registration and add/drop dates.", "calendar", "add-drop"),
        Mesh.Skill("transcript", "Transcript request", "Issues an unofficial transcript link.", "transcript"),
        Mesh.Skill("release-finance-hold", "Release finance hold", "Lifts a finance hold. Callable by the Finance agent only.", "internal"));

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var task = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        var @case = Mesh.ReadCase(context.Message);
        var caller = MeshAuth.CallerOf(http.HttpContext);
        log.LogInformation("Task {TaskId} (context {ContextId}) from {Caller}: skill={Skill} hops={Hops}",
            context.TaskId, context.ContextId, caller, @case?.Skill, @case?.Hops);

        if (context.Task is null)
            await task.SubmitAsync(cancellationToken: cancellationToken);
        await task.StartWorkAsync(cancellationToken: cancellationToken);

        if (@case is null || @case.Hops > Mesh.MaxHops)
        {
            await task.RejectAsync(Mesh.AgentText("Rejected: missing case data or hop limit exceeded."), cancellationToken: cancellationToken);
            return;
        }

        if (!db.IsCurrent)
        {
            await task.FailAsync(Mesh.AgentText($"My {db.Term} data expired on {db.ValidUntil}; please contact the Registrar's office."), cancellationToken: cancellationToken);
            return;
        }

        switch (@case.Skill)
        {
            case "deadlines":
                await task.CompleteAsync(Mesh.AgentText(
                    $"{db.Term}: registration opens {db.Calendar.RegistrationOpens}, add/drop closes {db.Calendar.AddDropDeadline}."),
                    cancellationToken: cancellationToken);
                break;

            case "hold-status" or "transcript" or "release-finance-hold" when @case.StudentRef is null:
                // Private data needs a checked identity first.
                await task.RequireAuthAsync(Mesh.AgentText("A verified student reference is required."), cancellationToken: cancellationToken);
                break;

            case "hold-status":
                await HoldStatusAsync(task, @case.StudentRef!, cancellationToken);
                break;

            case "transcript":
                await task.AddArtifactAsync(
                    [Part.FromUrl($"https://registrar.campus.example/transcripts/{@case.StudentRef}.pdf", "application/pdf", "transcript.pdf")],
                    cancellationToken: cancellationToken);
                await task.CompleteAsync(Mesh.AgentText("Your unofficial transcript is ready."), cancellationToken: cancellationToken);
                break;

            case "release-finance-hold" when caller != "finance":
                // One owner per decision: only Finance can say a fee is settled.
                await task.RejectAsync(Mesh.AgentText("Only the Finance agent may release a finance hold."), cancellationToken: cancellationToken);
                break;

            case "release-finance-hold":
                var released = db.ReleaseHold(@case.StudentRef!, "finance");
                await task.CompleteAsync(Mesh.AgentText(released
                    ? "Finance hold lifted; registration is open."
                    : "There was no finance hold to lift."), cancellationToken: cancellationToken);
                break;

            default:
                await task.RejectAsync(Mesh.AgentText($"'{@case.Skill}' is not a Registrar skill."), cancellationToken: cancellationToken);
                break;
        }
    }

    private async Task HoldStatusAsync(TaskUpdater task, string studentRef, CancellationToken ct)
    {
        if (!db.Students.TryGetValue(studentRef, out var student))
        {
            await task.FailAsync(Mesh.AgentText("No record found for that student reference."), cancellationToken: ct);
            return;
        }

        var holds = db.HoldsOf(studentRef);
        // Structured result so the Concierge can decide the next hop (e.g. Finance) without parsing prose.
        await task.AddArtifactAsync([Mesh.DataPart(new HoldReport(holds))], cancellationToken: ct);

        var text = holds.Count == 0
            ? "No holds on your account; registration is open to you."
            : "Registration is blocked by: " + string.Join("; ", holds.Select(h => $"{h.Reason} ({h.Type} hold)"));
        await task.CompleteAsync(Mesh.AgentText(text), cancellationToken: ct);
    }
}

public sealed record HoldReport(List<Hold> Holds);
