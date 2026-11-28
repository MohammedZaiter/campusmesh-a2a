using A2A;
using CampusMesh.Shared;

namespace Concierge;

/// <summary>
/// Reads the Agent Card of every allowlisted agent and builds a skill → agent map.
/// Phase 1: one owner per skill (duplicates are refused). Phase 3: only allowlisted agents are ever called,
/// and only at the endpoint their registered host advertises. Skills tagged "internal" are never routed to.
/// </summary>
public sealed class AgentDirectory(ILogger<AgentDirectory> log)
{
    public sealed record Entry(AgentCard Card, AgentSkill Skill, A2AClient Client);

    private readonly HttpClient _http = MeshAuth.HttpClientFor("concierge");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, Entry> _bySkill = new();
    private DateTime _lastDiscovery = DateTime.MinValue;

    public IReadOnlyCollection<Entry> Entries => _bySkill.Values;

    public async Task<Entry?> FindAsync(string skill)
    {
        if (!_bySkill.ContainsKey(skill)) await DiscoverAsync(force: false);
        return _bySkill.GetValueOrDefault(skill);
    }

    /// <summary>(Re)reads all cards. Throttled so a missing agent doesn't cause a discovery storm.</summary>
    public async Task DiscoverAsync(bool force = true)
    {
        await _gate.WaitAsync();
        try
        {
            if (!force && DateTime.UtcNow - _lastDiscovery < TimeSpan.FromSeconds(10)) return;
            _lastDiscovery = DateTime.UtcNow;

            var map = new Dictionary<string, Entry>();
            foreach (var baseUrl in CampusRegistry.ConciergeAllowlist)
            {
                try
                {
                    var card = await new A2ACardResolver(new Uri(baseUrl), _http).GetAgentCardAsync();
                    var endpoint = card.SupportedInterfaces[0].Url;
                    if (!endpoint.StartsWith(baseUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        log.LogWarning("{Agent} advertises an endpoint outside its registered host ({Endpoint}); skipped.", card.Name, endpoint);
                        continue;
                    }

                    var client = new A2AClient(new Uri(endpoint), _http);
                    foreach (var skill in card.Skills.Where(s => !s.Tags.Contains("internal")))
                    {
                        if (map.TryGetValue(skill.Id, out var owner))
                        {
                            log.LogWarning("Skill '{Skill}' claimed by both {A} and {B}; keeping {A}.", skill.Id, owner.Card.Name, card.Name);
                            continue;
                        }
                        map[skill.Id] = new Entry(card, skill, client);
                    }
                    log.LogInformation("Discovered {Agent}: [{Skills}]", card.Name, string.Join(", ", card.Skills.Select(s => s.Id)));
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or A2AException)
                {
                    log.LogInformation("No agent reachable at {Url} yet.", baseUrl);
                }
            }
            _bySkill = map;
        }
        finally
        {
            _gate.Release();
        }
    }
}
