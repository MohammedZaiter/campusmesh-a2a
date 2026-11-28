using A2A;
using A2A.AspNetCore;
using CampusMesh.Shared;
using RegistrarAgent;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(CampusRegistry.Registrar);

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton(RegistrarData.Load(Path.Combine(builder.Environment.ContentRootPath, "data", "registrar.json")));
builder.Services.AddA2AAgent<RegistrarHandler>(RegistrarHandler.Card(CampusRegistry.Registrar + "a2a"));

var app = builder.Build();
app.UseMeshAuth("/a2a", "concierge", "finance");                         // who may call this agent
app.MapA2A("/a2a");                                                     // A2A JSON-RPC endpoint
app.MapWellKnownAgentCard(app.Services.GetRequiredService<AgentCard>()); // /.well-known/agent-card.json
app.Run();
