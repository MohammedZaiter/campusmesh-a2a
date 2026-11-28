using System.Text.Json;
using CampusMesh.Shared;

namespace RegistrarAgent;

public sealed record Hold(string Type, string Reason);
public sealed record StudentRecord(List<Hold> Holds);
public sealed record Calendar(string RegistrationOpens, string AddDropDeadline);

/// <summary>
/// Stand-in for the student information system. Phase 2: the Registrar answers only from
/// its own source, which has an owner, a term and an end date. Changes are kept in memory.
/// </summary>
public sealed record RegistrarData(
    string Owner, string Term, DateOnly ValidUntil, Calendar Calendar, Dictionary<string, StudentRecord> Students)
{
    private readonly Lock _gate = new();

    public static RegistrarData Load(string path) =>
        JsonSerializer.Deserialize<RegistrarData>(File.ReadAllText(path), Mesh.Json)
        ?? throw new InvalidOperationException($"Could not read {path}");

    public bool IsCurrent => DateOnly.FromDateTime(DateTime.Today) <= ValidUntil;

    public List<Hold> HoldsOf(string studentRef)
    {
        lock (_gate) return [.. Students[studentRef].Holds];
    }

    public bool ReleaseHold(string studentRef, string type)
    {
        lock (_gate)
            return Students.TryGetValue(studentRef, out var s) && s.Holds.RemoveAll(h => h.Type == type) > 0;
    }
}
