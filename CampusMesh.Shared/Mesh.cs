using System.Text.Json;
using A2A;

namespace CampusMesh.Shared;

/// <summary>
/// The minimum data that travels with every A2A task (Phase 3: "send only what the task needs").
/// No chat history and no names: a case reference, the checked student reference (only when the
/// receiving office needs it), the skill asked for, the hop count, and skill-specific arguments.
/// </summary>
public sealed record CaseData(
    string CaseId,
    string? StudentRef,
    string Skill,
    int Hops,
    Dictionary<string, string>? Args = null)
{
    public string? Arg(string key) => Args is not null && Args.TryGetValue(key, out var v) ? v : null;
}

/// <summary>Campus registry: the only agents the mesh will ever call (Phase 3: allowlist).</summary>
public static class CampusRegistry
{
    public const string Concierge = "http://localhost:5000/";
    public const string Registrar = "http://localhost:5001/";
    public const string Finance = "http://localhost:5002/";
    public const string ItHelpdesk = "http://localhost:5003/";
    public const string Bank = "http://localhost:5004/";

    /// <summary>Agents the Concierge may route students to. The bank is a partner of Finance, not of the Concierge.</summary>
    public static readonly IReadOnlyList<string> ConciergeAllowlist = [Registrar, Finance, ItHelpdesk];
}

public static class Mesh
{
    /// <summary>Phase 3: at most 3 hops per request.</summary>
    public const int MaxHops = 3;

    /// <summary>Phase 3: a deadline on every task.</summary>
    public static readonly TimeSpan TaskDeadline = TimeSpan.FromSeconds(30);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static Part ToPart(CaseData data) => Part.FromData(JsonSerializer.SerializeToElement(data, Json));

    public static Part DataPart<T>(T value) => Part.FromData(JsonSerializer.SerializeToElement(value, Json));

    public static CaseData? ReadCase(Message? message)
    {
        var part = message?.Parts?.FirstOrDefault(p => p.ContentCase == PartContentCase.Data);
        return part?.Data is JsonElement e ? e.Deserialize<CaseData>(Json) : null;
    }

    /// <summary>First structured data part found in a task's artifacts, deserialized as T.</summary>
    public static T? ReadArtifactData<T>(AgentTask? task)
    {
        var part = task?.Artifacts?.SelectMany(a => a.Parts).FirstOrDefault(p => p.ContentCase == PartContentCase.Data);
        return part?.Data is JsonElement e ? e.Deserialize<T>(Json) : default;
    }

    public static IEnumerable<Part> UrlParts(AgentTask? task) =>
        task?.Artifacts?.SelectMany(a => a.Parts).Where(p => p.ContentCase == PartContentCase.Url) ?? [];

    public static string TextOf(Message? message) =>
        message?.Parts is null
            ? ""
            : string.Join(" ", message.Parts.Where(p => p.ContentCase == PartContentCase.Text).Select(p => p.Text));

    public static Message AgentText(string text) => new()
    {
        MessageId = Guid.NewGuid().ToString("N"),
        Role = Role.Agent,
        Parts = [Part.FromText(text)],
    };

    public static AgentSkill Skill(string id, string name, string description, params string[] tags) => new()
    {
        Id = id,
        Name = name,
        Description = description,
        Tags = [.. tags],
    };

    public static AgentCard Card(string name, string description, string endpointUrl, params AgentSkill[] skills) => new()
    {
        Name = name,
        Description = description,
        Version = "1.0.0",
        SupportedInterfaces =
        [
            new AgentInterface { Url = endpointUrl, ProtocolBinding = "JSONRPC", ProtocolVersion = "1.0" },
        ],
        DefaultInputModes = ["text/plain", "application/json"],
        DefaultOutputModes = ["text/plain", "application/json"],
        Capabilities = new AgentCapabilities { Streaming = true },
        Skills = [.. skills],
    };
}
