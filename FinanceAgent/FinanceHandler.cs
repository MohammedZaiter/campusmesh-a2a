using System.Collections.Concurrent;
using A2A;
using CampusMesh.Shared;

namespace FinanceAgent;

/// <summary>
/// Finance agent. Can: balances, payment plans, payment requests (through the partner bank).
/// Never: give refunds or discounts.
/// The payment-plan task is a multi-turn A2A task: it pauses in input-required twice
/// (choose full/plan, then "pay and reply paid") and keeps its state per task ID.
/// </summary>
public sealed class FinanceHandler(FinanceData db, Partners partners, ILogger<FinanceHandler> log) : IAgentHandler
{
    private enum Stage { New, ChooseOption, AwaitPayment }

    private sealed class PlanState
    {
        public Stage Stage = Stage.New;
        public bool Plan;
        public decimal Amount;
        public string? PaymentRef;
    }

    private static readonly ConcurrentDictionary<string, PlanState> States = new();

    public static AgentCard Card(string endpointUrl) => Mesh.Card(
        "Finance Agent",
        "Finance office: fee balances, payment plans and payment requests.",
        endpointUrl,
        Mesh.Skill("fee-balance", "Fee balance", "Current tuition and fee balance.", "fees", "balance"),
        Mesh.Skill("payment-plan", "Pay or set up a payment plan", "Pay a balance in full or in monthly installments; clears finance holds once paid.", "fees", "payment"));

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var task = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        var @case = Mesh.ReadCase(context.Message);
        log.LogInformation("Task {TaskId} (context {ContextId}) continuation={Cont}: skill={Skill} hops={Hops}",
            context.TaskId, context.ContextId, context.IsContinuation, @case?.Skill, @case?.Hops);

        if (context.Task is null) await task.SubmitAsync(cancellationToken: cancellationToken);
        await task.StartWorkAsync(cancellationToken: cancellationToken);

        if (@case is null || @case.Hops > Mesh.MaxHops)
        {
            await task.RejectAsync(Mesh.AgentText("Rejected: missing case data or hop limit exceeded."), cancellationToken: cancellationToken);
            return;
        }
        if (!db.IsCurrent)
        {
            await task.FailAsync(Mesh.AgentText($"My {db.Term} data expired on {db.ValidUntil}."), cancellationToken: cancellationToken);
            return;
        }
        if (@case.StudentRef is null)
        {
            await task.RequireAuthAsync(Mesh.AgentText("A verified student reference is required."), cancellationToken: cancellationToken);
            return;
        }

        try
        {
            switch (@case.Skill)
            {
                case "fee-balance":
                    var balance = db.BalanceOf(@case.StudentRef);
                    await task.AddArtifactAsync([Mesh.DataPart(new { balance, currency = db.Currency })], cancellationToken: cancellationToken);
                    await task.CompleteAsync(Mesh.AgentText($"Your {db.Term} balance is {balance:0.00} {db.Currency}."), cancellationToken: cancellationToken);
                    break;

                case "payment-plan":
                    await PaymentPlanAsync(task, context, @case, cancellationToken);
                    break;

                default:
                    await task.RejectAsync(Mesh.AgentText($"'{@case.Skill}' is not a Finance skill."), cancellationToken: cancellationToken);
                    break;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or A2AException)
        {
            log.LogWarning(ex, "Partner call failed for task {TaskId}", context.TaskId);
            States.TryRemove(context.TaskId, out _);
            await task.FailAsync(Mesh.AgentText("A partner system did not answer in time. Nothing was charged."), cancellationToken: cancellationToken);
        }
    }

    public async Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        States.TryRemove(context.TaskId, out _); // nothing was charged; forget the half-finished plan
        await new TaskUpdater(eventQueue, context.TaskId, context.ContextId).CancelAsync(cancellationToken: cancellationToken);
    }

    private async Task PaymentPlanAsync(TaskUpdater task, RequestContext context, CaseData @case, CancellationToken ct)
    {
        var studentRef = @case.StudentRef!;
        var state = States.GetOrAdd(context.TaskId, _ => new PlanState());
        var answer = (context.UserText ?? "").Trim().ToLowerInvariant();

        switch (state.Stage)
        {
            case Stage.New:
            {
                var balance = db.BalanceOf(studentRef);
                if (balance <= 0)
                {
                    States.TryRemove(context.TaskId, out _);
                    await task.CompleteAsync(Mesh.AgentText("You have no outstanding balance."), cancellationToken: ct);
                    return;
                }
                state.Stage = Stage.ChooseOption;
                var installment = Math.Round(balance / db.PlanInstallments, 2);
                await task.RequireInputAsync(Mesh.AgentText(
                    $"Your {db.Term} balance is {balance:0.00} {db.Currency}. Reply \"full\" to pay it now, " +
                    $"or \"plan\" for {db.PlanInstallments} monthly payments of {installment:0.00}."), cancellationToken: ct);
                return;
            }

            case Stage.ChooseOption:
            {
                bool? plan = answer switch
                {
                    _ when answer.Contains("plan") || answer.Contains("installment") || answer.Contains("تقسيط") || answer.Contains("mensualit") => true,
                    _ when answer.Contains("full") || answer.Contains("all") || answer.Contains("كامل") || answer.Contains("total") => false,
                    _ => null,
                };
                if (plan is null)
                {
                    await task.RequireInputAsync(Mesh.AgentText("Please reply \"full\" or \"plan\"."), cancellationToken: ct);
                    return;
                }

                var balance = db.BalanceOf(studentRef);
                state.Plan = plan.Value;
                state.Amount = plan.Value ? Math.Round(balance / db.PlanInstallments, 2) : balance;

                await task.StartWorkAsync(Mesh.AgentText("Requesting a secure payment link from the partner bank…"), cancellationToken: ct);
                var bank = await partners.GetAsync(CampusRegistry.Bank, ct);
                // Phase 3: the bank gets an amount and a case reference. No student ID, no academic data.
                var linkTask = await MeshClient.SendAsync(bank, "Create a payment link",
                    new CaseData(@case.CaseId, StudentRef: null, "create-payment-link", @case.Hops + 1,
                        new() { ["amount"] = state.Amount.ToString("0.00"), ["currency"] = db.Currency }),
                    cancellationToken: ct);

                var info = Mesh.ReadArtifactData<PaymentInfo>(linkTask);
                var link = Mesh.UrlParts(linkTask).FirstOrDefault();
                if (linkTask.Status.State != TaskState.Completed || info is null || link is null)
                    throw new InvalidOperationException("Bank did not return a payment link.");

                state.PaymentRef = info.PaymentRef;
                state.Stage = Stage.AwaitPayment;
                await task.AddArtifactAsync([link], name: "payment-link", cancellationToken: ct);
                await task.RequireInputAsync(Mesh.AgentText(
                    $"Pay {state.Amount:0.00} {db.Currency} with the secure link, then reply \"paid\"."), cancellationToken: ct);
                return;
            }

            case Stage.AwaitPayment:
            {
                await task.StartWorkAsync(Mesh.AgentText("Checking the payment with the partner bank…"), cancellationToken: ct);
                var bank = await partners.GetAsync(CampusRegistry.Bank, ct);
                var confirm = await MeshClient.SendAsync(bank, "Confirm payment",
                    new CaseData(@case.CaseId, StudentRef: null, "confirm-payment", @case.Hops + 1,
                        new() { ["paymentRef"] = state.PaymentRef! }),
                    cancellationToken: ct);

                if (Mesh.ReadArtifactData<PaymentStatus>(confirm)?.Paid != true)
                {
                    await task.RequireInputAsync(Mesh.AgentText(
                        "The bank hasn't received the payment yet. Open the link, pay, then reply \"paid\"."), cancellationToken: ct);
                    return;
                }

                var remaining = db.RecordPayment(studentRef, state.Amount);
                await task.StartWorkAsync(Mesh.AgentText("Payment confirmed. Asking the Registrar to lift the finance hold…"), cancellationToken: ct);
                var registrar = await partners.GetAsync(CampusRegistry.Registrar, ct);
                var release = await MeshClient.SendAsync(registrar, "Release finance hold",
                    new CaseData(@case.CaseId, studentRef, "release-finance-hold", @case.Hops + 1),
                    cancellationToken: ct);

                States.TryRemove(context.TaskId, out _);
                var paidText = state.Plan
                    ? $"Your first plan payment of {state.Amount:0.00} {db.Currency} is confirmed; {remaining:0.00} remains over {db.PlanInstallments - 1} monthly payments."
                    : $"Your payment of {state.Amount:0.00} {db.Currency} is confirmed; your balance is now 0.";
                var holdText = release.Status.State == TaskState.Completed
                    ? " Your hold is lifted and you can register now."
                    : " The Registrar could not lift the hold automatically; a staff member will follow up.";
                await task.CompleteAsync(Mesh.AgentText(paidText + holdText), cancellationToken: ct);
                return;
            }
        }
    }
}
