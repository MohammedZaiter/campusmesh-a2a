using System.Collections.Concurrent;
using A2A;
using A2A.AspNetCore;
using BankAgent;
using CampusMesh.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(CampusRegistry.Bank);

builder.Services.AddSingleton<PaymentLedger>();
builder.Services.AddA2AAgent<BankHandler>(BankHandler.Card(CampusRegistry.Bank + "a2a"));

var app = builder.Build();
app.UseMeshAuth("/a2a", "finance"); // the bank only talks to the university's Finance agent
app.MapA2A("/a2a");
app.MapWellKnownAgentCard(app.Services.GetRequiredService<AgentCard>());

// The "secure payment page" a student opens from the link (simulated).
app.MapGet("/pay/{paymentRef}", (string paymentRef, PaymentLedger ledger) =>
    ledger.Payments.TryGetValue(paymentRef, out var p)
        ? Results.Content(PayPage.Render(paymentRef, p), "text/html")
        : Results.NotFound("Unknown payment reference."));

app.MapPost("/pay/{paymentRef}", (string paymentRef, PaymentLedger ledger) =>
{
    if (!ledger.Payments.TryGetValue(paymentRef, out var p)) return Results.NotFound();
    ledger.Payments[paymentRef] = p with { Paid = true };
    return Results.Content(PayPage.Render(paymentRef, ledger.Payments[paymentRef]), "text/html");
});

app.Run();

namespace BankAgent
{
    public sealed record Payment(decimal Amount, string Currency, string CaseReference, bool Paid);

    public sealed class PaymentLedger
    {
        public ConcurrentDictionary<string, Payment> Payments { get; } = new();
    }

    /// <summary>
    /// Partner bank agent, "its own stack". Can: create payment links, confirm payments.
    /// Never: see academic data. It receives an amount and a case reference, nothing else.
    /// </summary>
    public sealed class BankHandler(PaymentLedger ledger, ILogger<BankHandler> log) : IAgentHandler
    {
        public static AgentCard Card(string endpointUrl) => Mesh.Card(
            "Partner Bank Payments Agent",
            "Creates secure payment links and confirms payments for the university.",
            endpointUrl,
            Mesh.Skill("create-payment-link", "Create payment link", "Returns a one-time secure payment link for an amount.", "payments"),
            Mesh.Skill("confirm-payment", "Confirm payment", "Reports whether a payment reference has been paid.", "payments"));

        public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
        {
            var task = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
            var @case = Mesh.ReadCase(context.Message);
            log.LogInformation("Task {TaskId} (context {ContextId}): skill={Skill} studentRefPresent={HasRef}",
                context.TaskId, context.ContextId, @case?.Skill, @case?.StudentRef is not null);

            if (context.Task is null) await task.SubmitAsync(cancellationToken: cancellationToken);
            await task.StartWorkAsync(cancellationToken: cancellationToken);

            if (@case is null || @case.Hops > Mesh.MaxHops)
            {
                await task.RejectAsync(Mesh.AgentText("Rejected: missing case data or hop limit exceeded."), cancellationToken: cancellationToken);
                return;
            }

            switch (@case.Skill)
            {
                case "create-payment-link" when decimal.TryParse(@case.Arg("amount"), out var amount) && amount > 0:
                    var paymentRef = $"PAY-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
                    ledger.Payments[paymentRef] = new Payment(amount, @case.Arg("currency") ?? "USD", @case.CaseId, Paid: false);
                    await task.AddArtifactAsync(
                        [
                            Part.FromUrl($"{CampusRegistry.Bank}pay/{paymentRef}", "text/html", "Secure payment link"),
                            Mesh.DataPart(new { paymentRef, amount }),
                        ],
                        cancellationToken: cancellationToken);
                    await task.CompleteAsync(Mesh.AgentText($"Payment link created for {amount:0.00}."), cancellationToken: cancellationToken);
                    break;

                case "confirm-payment" when @case.Arg("paymentRef") is { } reference && ledger.Payments.TryGetValue(reference, out var payment):
                    await task.AddArtifactAsync([Mesh.DataPart(new { paymentRef = reference, paid = payment.Paid })], cancellationToken: cancellationToken);
                    await task.CompleteAsync(Mesh.AgentText(payment.Paid ? "Payment received." : "Payment not received yet."), cancellationToken: cancellationToken);
                    break;

                default:
                    await task.RejectAsync(Mesh.AgentText("Unsupported skill or missing arguments."), cancellationToken: cancellationToken);
                    break;
            }
        }
    }

    public static class PayPage
    {
        public static string Render(string paymentRef, Payment p) => $$"""
            <!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Partner Bank · Secure payment</title>
            <style>body{font-family:system-ui,sans-serif;background:#f3efe8;display:grid;place-items:center;min-height:100vh;margin:0}
            .card{background:#fff;padding:32px;border-radius:14px;max-width:360px;box-shadow:0 2px 12px #0001}
            button{background:#0f1424;color:#fff;border:0;padding:12px 20px;border-radius:8px;font-size:16px;cursor:pointer}
            .ok{color:#0a7a55;font-weight:600}</style></head><body><div class="card">
            <h2>Partner Bank (simulated)</h2>
            <p>Reference <code>{{paymentRef}}</code><br>Amount <b>{{p.Amount:0.00}} {{p.Currency}}</b></p>
            {{(p.Paid
                ? "<p class=ok>Payment received. Go back to CampusMesh and reply \"paid\".</p>"
                : "<form method=post><button>Pay now</button></form>")}}
            </div></body></html>
            """;
    }
}
