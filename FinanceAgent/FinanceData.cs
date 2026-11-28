using System.Collections.Concurrent;
using System.Text.Json;
using A2A;
using CampusMesh.Shared;

namespace FinanceAgent;

/// <summary>Stand-in for the finance system. Phase 2: own source, with an owner, a term and an end date.</summary>
public sealed record FinanceData(
    string Owner, string Term, DateOnly ValidUntil, string Currency, int PlanInstallments, Dictionary<string, decimal> Balances)
{
    private readonly Lock _gate = new();

    public static FinanceData Load(string path) =>
        JsonSerializer.Deserialize<FinanceData>(File.ReadAllText(path), Mesh.Json)
        ?? throw new InvalidOperationException($"Could not read {path}");

    public bool IsCurrent => DateOnly.FromDateTime(DateTime.Today) <= ValidUntil;

    public decimal BalanceOf(string studentRef)
    {
        lock (_gate) return Balances.GetValueOrDefault(studentRef);
    }

    /// <summary>Records a payment the bank has confirmed. Finance never invents refunds or discounts.</summary>
    public decimal RecordPayment(string studentRef, decimal amount)
    {
        lock (_gate) return Balances[studentRef] = Math.Max(0, Balances.GetValueOrDefault(studentRef) - amount);
    }
}

/// <summary>A2A clients for the agents Finance itself works with, discovered from their Agent Cards.</summary>
public sealed class Partners
{
    private readonly HttpClient _http = MeshAuth.HttpClientFor("finance");
    private readonly ConcurrentDictionary<string, A2AClient> _clients = new();

    public async Task<A2AClient> GetAsync(string baseUrl, CancellationToken ct)
    {
        if (_clients.TryGetValue(baseUrl, out var cached)) return cached;
        var card = await new A2ACardResolver(new Uri(baseUrl), _http).GetAgentCardAsync(ct);
        return _clients[baseUrl] = new A2AClient(new Uri(card.SupportedInterfaces[0].Url), _http);
    }
}

public sealed record PaymentInfo(string PaymentRef, decimal Amount);
public sealed record PaymentStatus(string PaymentRef, bool Paid);
