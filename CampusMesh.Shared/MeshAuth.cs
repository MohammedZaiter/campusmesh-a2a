using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace CampusMesh.Shared;

/// <summary>
/// Phase 3: every A2A call carries a bearer token, and every agent checks who is calling.
/// DEMO ONLY: static tokens stand in for OAuth client-credentials tokens (e.g. Keycloak / Entra ID) and mTLS.
/// </summary>
public static class MeshAuth
{
    private static readonly Dictionary<string, string> TokenToCaller = new()
    {
        ["dev-token-concierge"] = "concierge",
        ["dev-token-finance"] = "finance",
        ["dev-token-registrar"] = "registrar",
        ["dev-token-it"] = "it-helpdesk",
    };

    public const string CallerItem = "mesh.caller";

    /// <summary>HttpClient that identifies the calling agent on every A2A request.</summary>
    public static HttpClient HttpClientFor(string caller)
    {
        var token = TokenToCaller.First(kv => kv.Value == caller).Key;
        var http = new HttpClient { Timeout = Mesh.TaskDeadline + TimeSpan.FromSeconds(5) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>Rejects A2A calls (under <paramref name="a2aPath"/>) from callers not on this agent's list.</summary>
    public static void UseMeshAuth(this WebApplication app, string a2aPath, params string[] allowedCallers)
    {
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments(a2aPath))
            {
                var header = ctx.Request.Headers.Authorization.ToString();
                var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..] : "";
                if (!TokenToCaller.TryGetValue(token, out var caller) || !allowedCallers.Contains(caller))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await ctx.Response.WriteAsync("Caller is not on this agent's allowlist.");
                    return;
                }
                ctx.Items[CallerItem] = caller;
            }
            await next();
        });
    }

    public static string? CallerOf(HttpContext? ctx) => ctx?.Items[CallerItem] as string;
}
