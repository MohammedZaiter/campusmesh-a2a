using System.Collections.Concurrent;
using CampusMesh.Shared;
using Concierge;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(CampusRegistry.Concierge);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);

builder.Services.AddSingleton<AgentDirectory>();
builder.Services.AddSingleton<Router>();
builder.Services.AddSingleton<Localizer>();
builder.Services.AddSingleton<AnswerCache>();
builder.Services.AddSingleton<ConciergeAgent>();

var app = builder.Build();
var concierge = app.Services.GetRequiredService<ConciergeAgent>();
await app.Services.GetRequiredService<AgentDirectory>().DiscoverAsync();

if (args.Contains("--console"))
{
    await ConsoleChannel.RunAsync(concierge);
    return;
}

// Web chat channel (stands in for the CPaaS gateway: WhatsApp, SMS, voice and web chat all arrive as text here).
var sessions = new ConcurrentDictionary<string, Session>();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapPost("/api/chat", async (ChatIn input) =>
{
    var session = sessions.GetOrAdd(input.SessionId, id => new Session(id, input.Channel ?? "web-chat"));
    var turn = new Turn();
    await concierge.HandleAsync(session, input.Text, turn);
    return Results.Ok(new { caseId = session.CaseId, messages = turn.Messages, links = turn.Links, trace = turn.Trace });
});
app.MapPost("/api/rediscover", async (AgentDirectory directory) =>
{
    await directory.DiscoverAsync();
    return Results.Ok(directory.Entries.Select(e => new { agent = e.Card.Name, skill = e.Skill.Id }));
});

Console.WriteLine($"CampusMesh web chat: {CampusRegistry.Concierge}");
app.Run();

public sealed record ChatIn(string SessionId, string Text, string? Channel);

public static class ConsoleChannel
{
    public static async Task RunAsync(ConciergeAgent concierge)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("CampusMesh Concierge (console channel). Type 'exit' to quit.");
        var session = new Session("console", "console");

        while (true)
        {
            Console.Write("\nStudent > ");
            var input = Console.ReadLine();
            if (input is null || input.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase)) break;
            if (string.IsNullOrWhiteSpace(input)) continue;

            var turn = new Turn(line => Write(ConsoleColor.DarkGray, "  " + line));
            await concierge.HandleAsync(session, input, turn);
            foreach (var m in turn.Messages) Write(ConsoleColor.Cyan, $"CampusMesh > {m}");
            foreach (var l in turn.Links) Write(ConsoleColor.Cyan, $"           📎 {l.Label}: {l.Url}");
        }
    }

    private static void Write(ConsoleColor color, string text)
    {
        Console.ForegroundColor = color;
        Console.WriteLine(text);
        Console.ResetColor();
    }
}
