using Anthropic;
using Microsoft.Extensions.AI;

namespace CampusMesh.Shared;

/// <summary>
/// Optional LLM. Enabled when ANTHROPIC_API_KEY (or ANTHROPIC_AUTH_TOKEN) is set and CAMPUSMESH_LLM is not "off".
/// Every caller has a rule-based fallback, so the whole mesh runs without a key.
/// Model: CAMPUSMESH_MODEL, default claude-opus-5-5. Routing is a small task, so claude-haiku-5-5 is a cheaper option.
/// </summary>
public static class Llm
{
    public static string Model => Environment.GetEnvironmentVariable("CAMPUSMESH_MODEL") ?? "claude-opus-5-5";

    public static IChatClient? TryCreate()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("CAMPUSMESH_LLM"), "off", StringComparison.OrdinalIgnoreCase))
            return null;
        if (Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is null &&
            Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN") is null)
            return null;

        return new AnthropicClient().AsIChatClient(Model);
    }
}
