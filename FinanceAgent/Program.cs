using A2A;
using A2A.AspNetCore;
using CampusMesh.Shared;
using FinanceAgent;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(CampusRegistry.Finance);

builder.Services.AddSingleton(FinanceData.Load(Path.Combine(builder.Environment.ContentRootPath, "data", "finance.json")));
builder.Services.AddSingleton<Partners>();
builder.Services.AddA2AAgent<FinanceHandler>(FinanceHandler.Card(CampusRegistry.Finance + "a2a"));

var app = builder.Build();
app.UseMeshAuth("/a2a", "concierge");
app.MapA2A("/a2a");
app.MapWellKnownAgentCard(app.Services.GetRequiredService<AgentCard>());
app.Run();
