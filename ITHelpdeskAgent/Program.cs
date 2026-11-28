using System.ComponentModel;
using A2A;
using A2A.AspNetCore;
using CampusMesh.Shared;
using ITHelpdeskAgent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(CampusRegistry.ItHelpdesk);
builder.Services.AddA2AAgent<ItHelpdeskHandler>(ItHelpdeskHandler.Card(CampusRegistry.ItHelpdesk + "a2a"));

var app = builder.Build();
app.UseMeshAuth("/a2a", "concierge");
app.MapA2A("/a2a");
app.MapWellKnownAgentCard(app.Services.GetRequiredService<AgentCard>());
app.Run();

namespace ITHelpdeskAgent
{
    /// <summary>
    /// IT Helpdesk, built on Microsoft Agent Framework and exposed over A2A.
    /// The A2A layer does not care which framework is inside: that is the point of slide 11 ("A2A is the contract, not the code").
    /// Can: password resets, Wi-Fi, LMS access. Never: read a student's email or files.
    /// </summary>
    public sealed class ItHelpdeskHandler(ILogger<ItHelpdeskHandler> log) : IAgentHandler
    {
        private static readonly IChatClient? Chat = Llm.TryCreate();
        private static readonly HashSet<string> PrivateSkills = ["password-reset", "lms-access"];

        public static AgentCard Card(string endpointUrl) => Mesh.Card(
            "IT Helpdesk Agent",
            "IT department: password resets, campus Wi-Fi and LMS (Moodle) access.",
            endpointUrl,
            Mesh.Skill("password-reset", "Password reset", "Issues a one-time SSO password reset link.", "password", "account"),
            Mesh.Skill("wifi-help", "Wi-Fi help", "How to connect to campus Wi-Fi.", "wifi", "network"),
            Mesh.Skill("lms-access", "LMS access", "Checks Moodle account and course access.", "moodle", "lms"));

        public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
        {
            var task = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
            var @case = Mesh.ReadCase(context.Message);
            log.LogInformation("Task {TaskId} (context {ContextId}): skill={Skill} llm={Llm}",
                context.TaskId, context.ContextId, @case?.Skill, Chat is not null);

            if (context.Task is null) await task.SubmitAsync(cancellationToken: cancellationToken);
            await task.StartWorkAsync(cancellationToken: cancellationToken);

            if (@case is null || @case.Hops > Mesh.MaxHops || !Card("").Skills.Any(s => s.Id == @case.Skill))
            {
                await task.RejectAsync(Mesh.AgentText("Rejected: unknown skill, missing case data or hop limit exceeded."), cancellationToken: cancellationToken);
                return;
            }
            if (PrivateSkills.Contains(@case.Skill) && @case.StudentRef is null)
            {
                await task.RequireAuthAsync(Mesh.AgentText("A verified student reference is required."), cancellationToken: cancellationToken);
                return;
            }

            // The verified student reference is bound into the tools here; the model never sees or chooses it.
            var tools = new ItTools(@case.StudentRef);
            string answer;
            if (Chat is null)
            {
                answer = tools.Fallback(@case.Skill);
            }
            else
            {
                AIAgent agent = Chat.AsAIAgent(
                    instructions: """
                        You are the university IT Helpdesk agent. Answer only IT questions: password resets,
                        campus Wi-Fi and Moodle (LMS) access, using your tools. Never ask for or reveal passwords,
                        and never access a student's email or files. Reply in two or three short sentences.
                        """,
                    name: "IT Helpdesk",
                    tools: [AIFunctionFactory.Create(tools.ResetPassword), AIFunctionFactory.Create(tools.WifiGuide), AIFunctionFactory.Create(tools.LmsStatus)]);
                var response = await agent.RunAsync($"Skill requested: {@case.Skill}. Student message: {context.UserText}", cancellationToken: cancellationToken);
                answer = response.Text;
            }

            if (tools.ResetLink is { } link)
                await task.AddArtifactAsync([Part.FromUrl(link, "text/html", "Password reset link")], cancellationToken: cancellationToken);
            await task.CompleteAsync(Mesh.AgentText(answer), cancellationToken: cancellationToken);
        }
    }

    /// <summary>MCP-style tools the IT agent uses to reach its own systems (simulated SSO and Moodle).</summary>
    public sealed class ItTools(string? studentRef)
    {
        public string? ResetLink { get; private set; }

        [Description("Issue a one-time single-sign-on password reset link for the verified student. Valid for 15 minutes.")]
        public string ResetPassword()
        {
            if (studentRef is null) return "Identity not verified; cannot reset.";
            ResetLink = $"https://sso.campus.example/reset/{Guid.NewGuid():N}";
            return $"Reset link issued (valid 15 minutes): {ResetLink}";
        }

        [Description("Step-by-step instructions for connecting to campus Wi-Fi.")]
        public string WifiGuide() =>
            "Connect to the 'Campus-Secure' network (WPA2-Enterprise, PEAP). Username: your student ID; password: your SSO password. Guests use 'Campus-Guest'.";

        [Description("Check the verified student's Moodle (LMS) account and course access.")]
        public string LmsStatus() =>
            studentRef is null ? "Identity not verified." : $"Moodle account for {studentRef} is active. Courses sync from registration within 2 hours.";

        public string Fallback(string skill) => skill switch
        {
            "password-reset" => FallbackReset(),
            "wifi-help" => WifiGuide(),
            "lms-access" => LmsStatus(),
            _ => "Unsupported request.",
        };

        private string FallbackReset()
        {
            ResetPassword();
            return ResetLink is null
                ? "I couldn't issue a reset link."
                : "I've issued a one-time password reset link, valid for 15 minutes. Never share it with anyone.";
        }
    }
}
