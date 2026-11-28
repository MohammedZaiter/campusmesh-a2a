using System.Text.Json;
using System.Text.RegularExpressions;
using CampusMesh.Shared;
using Microsoft.Extensions.AI;

namespace Concierge;

public sealed record RouteDecision(List<string> Skills, string Language);

/// <summary>
/// Picks the skill(s) a message needs, using the skill list read from the Agent Cards.
/// With an LLM: the model chooses from the advertised skills only (anything else is dropped).
/// Without: keyword rules. Either way, routing is by skill ID, never by guessing an agent.
/// </summary>
public sealed partial class Router(AgentDirectory directory, ILogger<Router> log)
{
    private readonly IChatClient? _chat = Llm.TryCreate();

    public bool UsesLlm => _chat is not null;

    private static readonly (string Skill, string[] Keywords)[] Rules =
    [
        ("hold-status", ["blocked", "hold", "can't register", "cannot register", "cant register", "bloqué", "محظور"]),
        ("deadlines", ["deadline", "add/drop", "add drop", "registration open", "date limite"]),
        ("transcript", ["transcript", "relevé de notes"]),
        ("payment-plan", ["payment plan", "pay my", "pay the", "installment", "clear my finance"]),
        ("fee-balance", ["balance", "how much do i owe", "fees", "solde", "frais"]),
        ("password-reset", ["password", "locked out", "mot de passe", "كلمة المرور"]),
        ("wifi-help", ["wifi", "wi-fi"]),
        ("lms-access", ["moodle", "lms"]),
    ];

    public async Task<RouteDecision> RouteAsync(string text, CancellationToken ct = default)
    {
        if (_chat is not null)
        {
            try
            {
                return await RouteWithLlmAsync(text, ct);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "LLM routing failed; using keyword rules.");
            }
        }
        return RouteWithKeywords(text);
    }

    private async Task<RouteDecision> RouteWithLlmAsync(string text, CancellationToken ct)
    {
        await directory.DiscoverAsync(force: false);
        var skills = string.Join("\n", directory.Entries.Select(e => $"- {e.Skill.Id}: {e.Skill.Description} ({e.Card.Name})"));
        var response = await _chat!.GetResponseAsync(
        [
            new ChatMessage(ChatRole.System, $$"""
                You route student messages for a university help desk. Available skills:
                {{skills}}

                Pick every skill the message needs (several if it asks several things; none if no skill fits).
                Prefer "payment-plan" over "fee-balance" when the student wants to pay.
                Detect the message language: "en", "fr" or "ar".
                Reply with JSON only: {"skills": ["<skill id>", ...], "language": "<code>"}
                """),
            new ChatMessage(ChatRole.User, text),
        ], cancellationToken: ct);

        var json = response.Text;
        var start = json.IndexOf('{');
        var end = json.LastIndexOf('}');
        var parsed = JsonSerializer.Deserialize<RouteDecision>(json[start..(end + 1)], Mesh.Json)
                     ?? throw new InvalidOperationException("Empty routing decision.");

        var known = directory.Entries.Select(e => e.Skill.Id).ToHashSet();
        return parsed with { Skills = parsed.Skills.Where(known.Contains).Distinct().ToList() };
    }

    public static RouteDecision RouteWithKeywords(string text)
    {
        var lower = text.ToLowerInvariant();
        var skills = Rules.Where(r => r.Keywords.Any(lower.Contains)).Select(r => r.Skill).ToList();
        if (skills.Contains("payment-plan")) skills.Remove("fee-balance");
        return new RouteDecision(skills, DetectLanguage(text));
    }

    private static string DetectLanguage(string text) =>
        ArabicLetters().IsMatch(text) ? "ar"
        : FrenchWords().IsMatch(text) ? "fr"
        : "en";

    [GeneratedRegex(@"[؀-ۿ]")]
    private static partial Regex ArabicLetters();

    [GeneratedRegex(@"\b(je|mon|ma|mes|est|quand|bonjour|merci|frais|inscription)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FrenchWords();
}
