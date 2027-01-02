// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using System.Security.Cryptography;
using Headless.Checks;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.RateLimiting;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Headless.Dashboards.Sandbox;

/// <summary>The services a scenario drives; the scenario endpoint binds each one from the container.</summary>
/// <param name="Jobs">Schedules and cancels the Jobs fixtures.</param>
/// <param name="CronJobs">Stores a cron definition with settings the scheduler's recurring API does not take.</param>
/// <param name="Bus">Publishes the Bus-lane messages.</param>
/// <param name="Queue">Enqueues the Queue-lane messages.</param>
/// <param name="Storage">The Messaging store, for the operator actions a scenario applies to a received row.</param>
/// <param name="Clock">Times the wait for a consumer to finish.</param>
/// <param name="Limiter">Spends attempts for the rate-limit fixtures.</param>
/// <param name="Provider">Resolves what only some stores register, such as the Coordination membership store and the Dev inbox senders.</param>
public sealed record SandboxScenarioServices(
    IJobScheduler Jobs,
    ICronJobManager CronJobs,
    IBus Bus,
    IQueue Queue,
    IDataStorage Storage,
    TimeProvider Clock,
    IAttemptLimiter Limiter,
    IServiceProvider Provider
);

/// <summary>
/// Named fixtures that put the dashboards into the states a tester needs, each one call away:
/// <c>POST /sandbox/scenarios/{name}</c>, or <c>make seed SCENARIO=name</c>. Every call creates new rows, so a
/// scenario is safe to run again; durations are long enough to watch a state and short enough to finish in a test.
/// </summary>
public static class SandboxScenarios
{
    private static readonly JobOptions _NoRetries = new() { Retries = 0 };

    // In-process consumption finishes in milliseconds; the bound only keeps a stuck consumer from hanging the call.
    private static readonly TimeSpan _ConsumeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _ConsumePollInterval = TimeSpan.FromMilliseconds(50);

    // The store records who acted on a row, so the scenarios act as one fixed, recognizable operator.
    private static readonly OperatorAuthorizationContext _SeedOperator = new(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "sandbox-seed")], "SandboxSeed"))
    );

    /// <summary>Every scenario name with what it creates, in the order <c>all</c> runs them.</summary>
    public static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>(
        StringComparer.Ordinal
    )
    {
        ["progress-running"] = "Time job that reports progress for about 60 s (120 steps of 500 ms), then succeeds.",
        ["progress-quick"] = "Time job that reports progress for about 2 s, then succeeds at 100%.",
        ["progress-failing"] = "Time job that reports progress and fails at step 25 of 40 (62.5%), with no retries.",
        ["quiet"] = "Time job that runs 2 s without reporting progress.",
        ["failing"] = "Time job that fails at once without progress, with no retries: a row to requeue.",
        ["cron-progress"] = "Cron definition every 30 s whose occurrences report progress for about 10 s.",
        ["failures-by-id"] =
            "Five time jobs that fail with the same cause and a different order id in each message: one Needs you item.",
        ["chain-failed-middle"] =
            "Three-step chain whose second step fails: the first succeeds and the third never runs.",
        ["fan-out-join"] =
            "Workflow that fans out three branches after its first step: one succeeds, one fails, one reports progress for about 60 s; the join runs once all three end.",
        ["workflow-decision"] =
            "Workflow whose decider selects the approve path, running its continuation while durably pruning the review path and its descendants.",
        ["workflow-waits"] =
            "Workflow parked on an armed external payment-capture wait (30-minute timeout) beside an unmatched early reply so both the wait inspector and unmatched signals list are populated.",
        ["workflow-compensation"] =
            "Two saga workflows whose shipping step fails: one rolls back cleanly into Compensated, and one fails its refund undo into CompensationFailed for operator repair.",
        ["workflow-deadline"] =
            "Three workflows with deadlines: one whose deadline passes while waiting with an armed undo (Compensated, cause Deadline), one whose deadline passes before its delayed root is due (Failed, cause Deadline), and one Running with an upcoming deadline.",
        ["workflow-lateness"] =
            "Workflow whose root is due five minutes ago with a one-minute maximum lateness: Skipped (end reason MaxLateness) without running.",
        ["workflow-retry"] =
            "Retryable failed workflow whose second step fails after saving a checkpoint and succeeds when an operator retries it from the dashboard.",
        ["cron-workflow"] =
            "Recurring workflow every 30 s under the skip overlap policy: each firing starts a two-step workflow that its cron occurrence and run link to.",
        ["cron-no-overlap-failing"] =
            "Cron definition every 10 s under the skip overlap policy whose occurrences run 15 s, then fail: skipped and failed occurrences.",
        ["cron-paused"] = "Cron definition every 5 minutes, paused as soon as it is created.",
        ["schedule-policy"] =
            "A weekday calendar, a recurring job under it, and a time job asked for a Saturday and moved to Monday.",
        ["cancel-stubborn"] =
            "Time job that reports progress for 5 minutes and ignores its cancellation token: Cancel requests a stop it never honors.",
        ["cancelled-before-start"] =
            "Time job scheduled an hour ahead and cancelled at once: a Cancelled row that never ran.",
        ["failing-timeout"] =
            "Time job that fails at once with a TimeoutException, with no retries: a second exception type on the Failed list.",
        ["execution-timeout"] =
            "Time job with a 2-second execution timeout whose handler ignores cancellation: times out on attempt 1, retries once, and ends Failed with JobTimeoutException and two timed-out attempts.",
        ["messages"] = "Ten published messages: eight consumed, two failing in the consumer.",
        ["message-failures-by-cause"] =
            "Seven received messages that fail with two causes and a different order id in each: two Needs you groups.",
        ["scheduled-message"] = "One message published with a 10 minute delay: a row on the Scheduled view.",
        ["message-contracts"] =
            "One consumed message of each of the four declared contracts, two on the Bus lane and two on the Queue lane.",
        ["message-retrying"] =
            "Three Queue-lane messages that fail in sandbox.shipments with a retry pending: retried after a minute, then at doubling delays for over an hour.",
        ["message-held"] = "One consumed message that the operator sandbox-seed holds: a held row to release.",
        ["message-operator-log"] =
            "One failed message re-executed, and one consumed message held then released, by sandbox-seed: three kinds of entry in the operator log.",
        ["message-circuit-open"] =
            "Two messages that time out in sandbox.payments, whose circuit opens after two failures and stays open for 30 minutes.",
        ["message-backlog"] =
            "Five Queue-lane messages that sandbox.stock-counts takes 45 s to 165 s to handle: a received backlog that drains one row every 30 s.",
        ["message-rate-limited"] =
            "Six Queue-lane messages for sandbox.carrier-quotes, which handles one every 30 s: rows that wait for a permit past the dispatch grace while other consumers' retries still run on time.",
        ["message-batch"] =
            "1,100 Queue-lane stock movements for sandbox.stock-levels, which handles them in batches of up to 500 or 1 s of waiting.",
        ["message-parked-key"] =
            "Five Queue-lane changes for sandbox.accounts, which handles an account's changes in order: the first of three for one account fails for good and parks the other two, while another account's two changes run.",
        ["claim-check"] =
            "Two documents over the documents lane's 1 KiB claim-check threshold and one under it: two claimed published rows and their claimed received rows, whose bodies sit as files under the claim-check folder, beside one stored whole.",
        ["message-publish-failed"] =
            "One message published with a delivery deadline that has passed by the time it is sent: a published row that failed for good.",
        ["trace"] =
            "Time job that publishes a message to sandbox.invoices and sandbox.fulfilment, which schedules a follow-up job: one correlation id, the run's id, opens all of it on the trace page.",
        ["attempts"] =
            "Two new sign-in.password subjects: one locked out with 5 of 5 attempts, one with 2 of 5; returns each subject, its purpose, and its window end.",
        ["idempotency"] =
            "Four new idempotency keys: one completed under tenant acme, one in flight with a recovery point, one that stalls after its 1 s lease, and one in flight past its 1 s retention; returns each key, its tenant, its state, and when it reaches it.",
        ["sequences"] =
            "Sequence numbers in the host scope and the tenants acme and globex: a gap-free yearly invoice with a closed previous-year partition, monthly fast orders, never-resetting tickets, a reported shipment count, and a quote counter under the default policy; returns each counter and its last number.",
        ["notifications"] =
            "Notification dispatches in the host scope and the tenants acme and globex across email, SMS, and push channels, including localized sends, a missing-destination denial, and a preference opt-out denial.",
        ["notification-bounce"] =
            "One email of the tenant acme that bounces for good: the ledger records it, and the delivery-failure handler gets it from the queue and logs it.",
        ["notification-schedule"] =
            "Payment reminders of the tenant acme for two orders, planned three days ahead by email and SMS, with one order's reminders cancelled: two Cancelled sends, and two Pending ones with a later Due time.",
        ["health-healthy"] = "The sandbox-dependency health check reports Healthy from its next probe on.",
        ["health-degraded"] = "The sandbox-dependency health check reports Degraded from its next probe on.",
        ["health-unhealthy"] = "The sandbox-dependency health check reports Unhealthy from its next probe on.",
        ["cluster-peers"] =
            "Three peer nodes in the membership store (STORE=postgres only): orders-api-1 keeps beating, orders-worker-1 beats once then turns Suspected and Dead, and orders-worker-2 never beats and leaves once pruned; orders-worker-1 carries app.version 4.2.0 against 4.2.1.",
        ["dev-inbox"] = SandboxDevInbox.Descriptions["dev-inbox"],
        ["dev-inbox-send"] = SandboxDevInbox.Descriptions["dev-inbox-send"],
        ["leases"] =
            "Fenced leases in every state across the host scope and the tenants acme and globex, in the kinds ledger-export, invoice-batch, and search-reindex: live (two with progress), two expired, settled, released, revoked, one taken over after expiry, and one abandoned by a sweep.",
        ["locks"] =
            "Four held distributed locks: three with a two-minute TTL that the sandbox renews while it runs, and one with no expiry.",
    };

    public static async Task<IReadOnlyList<string>> RunAsync(
        string name,
        SandboxScenarioServices services,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(services);
        var (jobs, cronJobs, bus, queue, _, _, _, provider) = services;

        return name switch
        {
            "progress-running" =>
            [
                await _EnqueueProgressAsync(
                    jobs,
                    new(Steps: 120, StepDelayMs: 500, FailAtStep: null, Label: "import"),
                    cancellationToken
                ),
            ],
            "progress-quick" =>
            [
                await _EnqueueProgressAsync(
                    jobs,
                    new(Steps: 10, StepDelayMs: 200, FailAtStep: null, Label: "quick"),
                    cancellationToken
                ),
            ],
            "progress-failing" =>
            [
                await _EnqueueProgressAsync(
                    jobs,
                    new(Steps: 40, StepDelayMs: 250, FailAtStep: 25, Label: "export"),
                    cancellationToken
                ),
            ],
            "quiet" => [_Id(await jobs.EnqueueAsync<QuietJob>(cancellationToken))],
            "failing" => [_Id(await jobs.EnqueueAsync<AlwaysFailsJob>(_NoRetries, cancellationToken))],
            "cron-progress" =>
            [
                _Id(
                    await jobs.ScheduleRecurringAsync(
                        new ProgressJobArgs(Steps: 20, StepDelayMs: 500, FailAtStep: null, Label: "cron sweep"),
                        "*/30 * * * * *",
                        cancellationToken
                    )
                ),
            ],
            "failures-by-id" => await _EnqueueOrderSyncFailuresAsync(jobs, cancellationToken),
            "chain-failed-middle" => [_Id(await jobs.EnqueueAsync(_FailedMiddleChain(), cancellationToken))],
            "fan-out-join" => [_Id(await jobs.EnqueueAsync(_FanOutJoin(), cancellationToken))],
            "workflow-decision" => [_Id(await jobs.EnqueueAsync(_WorkflowDecision(), cancellationToken))],
            "workflow-waits" => await _RunWorkflowWaitsAsync(jobs, cancellationToken),
            "workflow-compensation" => await _RunWorkflowCompensationAsync(jobs, cancellationToken),
            "workflow-deadline" => await _RunWorkflowDeadlineAsync(jobs, services.Clock, cancellationToken),
            "workflow-lateness" => [await _RunWorkflowLatenessAsync(jobs, services.Clock, cancellationToken)],
            "workflow-retry" => [await _RunWorkflowRetryAsync(jobs, cancellationToken)],
            "cron-workflow" => [_Id(await _AddRecurringWorkflowAsync(jobs, cancellationToken))],
            "cron-no-overlap-failing" => [_Id(await _AddNoOverlapFailingCronAsync(cronJobs, cancellationToken))],
            "cron-paused" => [_Id(await _AddPausedCronAsync(jobs, cancellationToken))],
            "schedule-policy" => await _AddSchedulePolicyAsync(jobs, services.Clock, cancellationToken),
            "cancel-stubborn" => [_Id(await jobs.EnqueueAsync<StubbornJob>(_NoRetries, cancellationToken))],
            "cancelled-before-start" => [_Id(await _ScheduleThenCancelAsync(jobs, cancellationToken))],
            "failing-timeout" => [_Id(await jobs.EnqueueAsync<TimesOutJob>(_NoRetries, cancellationToken))],
            "execution-timeout" => [_Id(await jobs.EnqueueAsync<HungTimeoutJob>(cancellationToken))],
            "messages" => await _PublishOrdersAsync(bus, cancellationToken),
            "message-failures-by-cause" => await _PublishFailuresByCauseAsync(bus, cancellationToken),
            "scheduled-message" =>
            [
                _Id(
                    await bus.PublishAsync(
                        SandboxOrderPlaced.Topic,
                        new SandboxOrderPlaced(OrderId: 999, ShouldFail: false),
                        new PublishOptions { Delay = TimeSpan.FromMinutes(10) },
                        cancellationToken
                    )
                ),
            ],
            "message-contracts" => await _PublishEachContractAsync(bus, queue, cancellationToken),
            "message-retrying" => await _EnqueueFailingShipmentsAsync(queue, cancellationToken),
            "message-held" => [await _HoldConsumedOrderAsync(services, cancellationToken)],
            "message-operator-log" => await _RecordOperatorActionsAsync(services, cancellationToken),
            "message-circuit-open" => await _TripPaymentsCircuitAsync(bus, cancellationToken),
            "message-backlog" => await _EnqueueStockCountsAsync(queue, cancellationToken),
            "message-rate-limited" => await _EnqueueQuotesAsync(queue, cancellationToken),
            "message-batch" => await _EnqueueStockMovementsAsync(queue, cancellationToken),
            "message-parked-key" => await _EnqueueAccountChangesAsync(queue, cancellationToken),
            "claim-check" => await _PublishDocumentsAsync(bus, cancellationToken),
            "message-publish-failed" =>
            [
                _Id(
                    await bus.PublishAsync(
                        SandboxOrderPlaced.Topic,
                        new SandboxOrderPlaced(OrderId: 9404, ShouldFail: false),
                        // The shortest deadline there is: it has passed by the time the stored row is dispatched, so
                        // the row ends Failed without a send. The in-memory transport never fails a send on its own.
                        new PublishOptions { DeliverWithin = TimeSpan.FromTicks(1) },
                        cancellationToken
                    )
                ),
            ],
            // The run's own id is its correlation id; the message, both generations, and the follow-up job inherit it.
            "trace" =>
            [
                _Id(await jobs.EnqueueAsync(new TraceCheckoutArgs(OrderId: 9501), _NoRetries, cancellationToken)),
            ],
            "attempts" => await SandboxRateLimits.SeedAsync(services.Limiter, cancellationToken),
            "idempotency" => await SandboxIdempotency.SeedAsync(provider, cancellationToken),
            "sequences" => await SandboxSequences.SeedAsync(provider, cancellationToken),
            "notifications" => await SandboxNotifications.SeedAsync(provider, cancellationToken),
            "notification-bounce" => await SandboxNotifications.BounceAsync(provider, cancellationToken),
            "notification-schedule" => await SandboxNotifications.ScheduleThenCancelAsync(provider, cancellationToken),
            "health-healthy" => _SetHealth(provider, HealthStatus.Healthy),
            "health-degraded" => _SetHealth(provider, HealthStatus.Degraded),
            "health-unhealthy" => _SetHealth(provider, HealthStatus.Unhealthy),
            "cluster-peers" => await SandboxCluster.AddPeersAsync(provider, cancellationToken),
            "dev-inbox" or "dev-inbox-send" => await SandboxDevInbox.RunAsync(name, provider, cancellationToken),
            "leases" => await SandboxLeases.SeedLeasesAsync(provider, cancellationToken),
            "locks" => await SandboxLeases.HoldLocksAsync(provider, cancellationToken),
            "all" => await _RunAllAsync(services, cancellationToken),
            _ => throw new KeyNotFoundException(
                $"Unknown scenario '{name}'. Known: all, {string.Join(", ", Descriptions.Keys)}."
            ),
        };
    }

    private static IReadOnlyList<string> _SetHealth(IServiceProvider provider, HealthStatus status)
    {
        provider.GetRequiredService<SandboxHealthToggle>().Status = status;

        return [SandboxHealthToggle.CheckName];
    }

    private static async Task<IReadOnlyList<string>> _RunAllAsync(
        SandboxScenarioServices services,
        CancellationToken cancellationToken
    )
    {
        var created = new List<string>();
        foreach (var scenario in Descriptions.Keys)
        {
            try
            {
                created.AddRange(await RunAsync(scenario, services, cancellationToken));
            }
            catch (SandboxScenarioUnavailableException)
            {
                // A scenario this store cannot run, such as the cluster peers on the memory store, is left out of all.
            }
        }

        return created;
    }

    // An hour ahead, so the job is still waiting when the cancel lands whatever the scheduler is doing.
    private static async Task<Guid> _ScheduleThenCancelAsync(IJobScheduler jobs, CancellationToken cancellationToken)
    {
        var id = await jobs.ScheduleAfterAsync<QuietJob>(TimeSpan.FromHours(1), _NoRetries, cancellationToken);
        await jobs.CancelAsync(id, cancellationToken);

        return id;
    }

    private static async Task<IReadOnlyList<string>> _EnqueueOrderSyncFailuresAsync(
        IJobScheduler jobs,
        CancellationToken cancellationToken
    )
    {
        var ids = new List<string>();
        foreach (var orderId in new[] { 4711, 4712, 4719, 4802, 5120 })
        {
            ids.Add(_Id(await jobs.EnqueueAsync(new OrderSyncArgs(orderId), _NoRetries, cancellationToken)));
        }

        return ids;
    }

    private static JobWorkflow _FailedMiddleChain()
    {
        var chain = JobWorkflow.Start(new ChainStepArgs("reserve stock", Fails: false), _NoRetries);
        chain
            .Root.Then(new ChainStepArgs("charge card", Fails: true), _NoRetries)
            .Then(new ChainStepArgs("ship order", Fails: false), _NoRetries);

        return chain.Build();
    }

    // AllCompleted runs the join whatever the branches end as, so the failed branch shows beside the others while the
    // slow one keeps the group open for about a minute.
    private static JobWorkflow _FanOutJoin()
    {
        var workflow = JobWorkflow
            .Named("order-fulfilment")
            .Start(new ChainStepArgs("plan shipment", Fails: false), _NoRetries);
        workflow
            .Root.FanOut(branches =>
                branches
                    .Add(new ChainStepArgs("pack items", Fails: false), _NoRetries)
                    .Add(new ChainStepArgs("charge card", Fails: true), _NoRetries)
                    .Add(
                        new ProgressJobArgs(Steps: 120, StepDelayMs: 500, FailAtStep: null, Label: "labels"),
                        _NoRetries
                    )
            )
            .Join(new ChainStepArgs("ship order", Fails: false), JoinPolicy.AllCompleted, _NoRetries);

        return workflow.Build();
    }

    private static Task<Guid> _AddRecurringWorkflowAsync(IJobScheduler jobs, CancellationToken cancellationToken)
    {
        var workflow = JobWorkflow
            .Named("nightly-settlement")
            .Start(new ChainStepArgs("close ledger", Fails: false), _NoRetries);
        workflow.Root.Then(
            new ProgressJobArgs(Steps: 20, StepDelayMs: 500, FailAtStep: null, Label: "settlement"),
            _NoRetries
        );

        return jobs.ScheduleRecurringAsync(
            workflow.Build(),
            "*/30 * * * * *",
            new RecurringJobOptions { OnOverlap = CronOverlapPolicy.Skip },
            cancellationToken
        );
    }

    private static JobWorkflow _WorkflowDecision()
    {
        var workflow = JobWorkflow
            .Named("order-risk-routing")
            .Start(new WorkflowRiskDeciderArgs(OrderId: 9601, Approve: true), _NoRetries);
        workflow.Root.Decide(paths =>
        {
            paths
                .Path(SandboxWorkflowKeys.Approve, path =>
                    path.Then(new ChainStepArgs("ship approved order", Fails: false), _NoRetries)
                )
                .Path(SandboxWorkflowKeys.Review, path =>
                    path.Then(new ChainStepArgs("hold for manual review", Fails: false), _NoRetries)
                        .Then(new ChainStepArgs("notify compliance", Fails: false), _NoRetries)
                );
        });

        return workflow.Build();
    }

    private static async Task<IReadOnlyList<string>> _RunWorkflowWaitsAsync(
        IJobScheduler jobs,
        CancellationToken cancellationToken
    )
    {
        var armedOccurrence = $"pay-{Guid.NewGuid():N}"[..16];
        var unmatchedOccurrence = $"early-{Guid.NewGuid():N}"[..18];

        var workflow = JobWorkflow
            .Named("order-payment-wait")
            .Start(new WorkflowQuoteStepArgs(OrderId: 9701), _NoRetries);
        workflow
            .Root.Named(SandboxWorkflowKeys.Quote)
            .WaitFor(SandboxWorkflowKeys.PaymentCaptured, armedOccurrence, TimeSpan.FromMinutes(30))
            .Named("await-payment")
            .Then(new WorkflowPostPaymentStepArgs(OrderId: 9701), _NoRetries);

        var workflowId = await jobs.EnqueueAsync(workflow.Build(), cancellationToken);
        await jobs.SignalAsync(
            SandboxWorkflowKeys.PaymentCaptured,
            unmatchedOccurrence,
            "captured-before-enqueue",
            cancellationToken
        );

        return [_Id(workflowId), unmatchedOccurrence];
    }

    private static async Task<IReadOnlyList<string>> _RunWorkflowCompensationAsync(
        IJobScheduler jobs,
        CancellationToken cancellationToken
    )
    {
        var compensated = JobWorkflow
            .Named("order-checkout-compensated")
            .Start(new WorkflowReserveStockArgs(OrderId: 9801), _NoRetries);
        compensated
            .Root.Named("reserve-stock")
            .CompensateWith(new WorkflowReleaseStockArgs(OrderId: 9801), new JobCompensationOptions { Retries = 0 })
            .Then(new WorkflowCapturePaymentArgs(OrderId: 9801, RefundShouldFail: false), _NoRetries)
            .Named("capture-payment")
            .Then(new WorkflowShipOrderFailsArgs(OrderId: 9801), _NoRetries)
            .Named("ship-order");

        var needsRepair = JobWorkflow
            .Named("order-checkout-needs-repair")
            .Start(new WorkflowReserveStockArgs(OrderId: 9802), _NoRetries);
        needsRepair
            .Root.Named("reserve-stock")
            .CompensateWith(new WorkflowReleaseStockArgs(OrderId: 9802), new JobCompensationOptions { Retries = 0 })
            .Then(new WorkflowCapturePaymentArgs(OrderId: 9802, RefundShouldFail: true), _NoRetries)
            .Named("capture-payment")
            .Then(new WorkflowShipOrderFailsArgs(OrderId: 9802), _NoRetries)
            .Named("ship-order");

        var compensatedId = await jobs.EnqueueAsync(compensated.Build(), cancellationToken);
        var needsRepairId = await jobs.EnqueueAsync(needsRepair.Build(), cancellationToken);

        return [_Id(compensatedId), _Id(needsRepairId)];
    }

    private static async Task<IReadOnlyList<string>> _RunWorkflowDeadlineAsync(
        IJobScheduler jobs,
        TimeProvider clock,
        CancellationToken cancellationToken
    )
    {
        var waitOccurrence = $"dl-pay-{Guid.NewGuid():N}"[..18];
        var upcomingOccurrence = $"dl-up-{Guid.NewGuid():N}"[..18];

        var compensated = JobWorkflow
            .Named("order-deadline-compensated")
            .Deadline(TimeSpan.FromSeconds(2))
            .Start(new WorkflowReserveStockArgs(OrderId: 9901), _NoRetries);
        compensated
            .Root.Named("reserve-stock")
            .CompensateWith(new WorkflowReleaseStockArgs(OrderId: 9901), new JobCompensationOptions { Retries = 0 })
            .WaitFor(SandboxWorkflowKeys.PaymentCaptured, waitOccurrence, TimeSpan.FromMinutes(10))
            .Named("await-payment")
            .Then(new WorkflowPostPaymentStepArgs(OrderId: 9901), _NoRetries);

        var failed = JobWorkflow
            .Named("order-deadline-failed")
            .Deadline(TimeSpan.FromSeconds(1))
            .Start(new WorkflowQuoteStepArgs(OrderId: 9902), clock.GetUtcNow().AddMinutes(30), _NoRetries);
        failed.Root.Named("delayed-quote");

        var upcoming = JobWorkflow
            .Named("order-deadline-upcoming")
            .Deadline(TimeSpan.FromMinutes(30))
            .Start(new WorkflowQuoteStepArgs(OrderId: 9903), _NoRetries);
        upcoming
            .Root.Named(SandboxWorkflowKeys.Quote)
            .WaitFor(SandboxWorkflowKeys.PaymentCaptured, upcomingOccurrence, TimeSpan.FromMinutes(60))
            .Named("await-payment")
            .Then(new WorkflowPostPaymentStepArgs(OrderId: 9903), _NoRetries);

        var compensatedId = await jobs.EnqueueAsync(compensated.Build(), cancellationToken);
        var failedId = await jobs.EnqueueAsync(failed.Build(), cancellationToken);
        var upcomingId = await jobs.EnqueueAsync(upcoming.Build(), cancellationToken);

        return [_Id(compensatedId), _Id(failedId), _Id(upcomingId)];
    }

    private static async Task<string> _RunWorkflowLatenessAsync(
        IJobScheduler jobs,
        TimeProvider clock,
        CancellationToken cancellationToken
    )
    {
        var workflow = JobWorkflow
            .Named("order-too-late")
            .Start(new WorkflowQuoteStepArgs(OrderId: 9961), clock.GetUtcNow().AddMinutes(-5), _NoRetries);
        workflow.MaxLateness(TimeSpan.FromMinutes(1));
        workflow.Root.Named(SandboxWorkflowKeys.Quote).Then(new WorkflowPostPaymentStepArgs(OrderId: 9961), _NoRetries);

        return _Id(await jobs.EnqueueAsync(workflow.Build(), cancellationToken));
    }

    private static async Task<string> _RunWorkflowRetryAsync(IJobScheduler jobs, CancellationToken cancellationToken)
    {
        var workflow = JobWorkflow
            .Named("order-retryable-failure")
            .Deadline(TimeSpan.FromHours(1))
            .Start(new WorkflowQuoteStepArgs(OrderId: 9951), _NoRetries);
        workflow
            .Root.Named(SandboxWorkflowKeys.Quote)
            .Then(new WorkflowRetryOnceArgs(OrderId: 9951), _NoRetries)
            .Named("charge-order")
            .Then(new ChainStepArgs("fulfil retried order", Fails: false), _NoRetries)
            .Named("fulfil-order");

        return _Id(await jobs.EnqueueAsync(workflow.Build(), cancellationToken));
    }

    // The scheduler's recurring API takes no overlap policy, so the definition goes through the cron job manager, which
    // stores the one the entity carries.
    private static async Task<Guid> _AddNoOverlapFailingCronAsync(
        ICronJobManager cronJobs,
        CancellationToken cancellationToken
    )
    {
        var definition = await cronJobs.AddAsync(
            new CronJobEntity
            {
                Function = SandboxJobIds.OverlapFails,
                Expression = "*/10 * * * * *",
                OnOverlap = CronOverlapPolicy.Skip,
                Retries = 0,
                Description = "Ledger export: runs longer than its interval and fails.",
            },
            cancellationToken
        );

        return definition.Id;
    }

    private static async Task<IReadOnlyList<string>> _AddSchedulePolicyAsync(
        IJobScheduler jobs,
        TimeProvider clock,
        CancellationToken cancellationToken
    )
    {
        const string policy = "sandbox-weekdays";

        await jobs.UpsertSchedulePolicyAsync(
            new SchedulePolicyBuilder(policy)
                .Describe("Working days only")
                .AllowWeekdays(
                    DayOfWeek.Monday,
                    DayOfWeek.Tuesday,
                    DayOfWeek.Wednesday,
                    DayOfWeek.Thursday,
                    DayOfWeek.Friday
                )
                .Build(),
            cancellationToken
        );

        var cronJob = await jobs.ScheduleRecurringAsync<QuietJob>(
            "0 0 9 * * *",
            new RecurringJobOptions { SchedulePolicyName = policy },
            cancellationToken
        );

        var today = clock.GetUtcNow();
        var saturday = today.AddDays((((int)DayOfWeek.Saturday - (int)today.DayOfWeek + 7) % 7) + 7);
        var moved = await jobs.ScheduleAsync<QuietJob>(
            saturday,
            new JobOptions
            {
                SchedulePolicyName = policy,
                SchedulePolicyViolationAction = SchedulePolicyViolationAction.MoveForward,
            },
            cancellationToken
        );

        return [policy, _Id(cronJob), _Id(moved)];
    }

    private static async Task<Guid> _AddPausedCronAsync(IJobScheduler jobs, CancellationToken cancellationToken)
    {
        var id = await jobs.ScheduleRecurringAsync<QuietJob>("0 */5 * * * *", cancellationToken);
        await jobs.PauseCronAsync(id, cancellationToken);

        return id;
    }

    private static async Task<string> _EnqueueProgressAsync(
        IJobScheduler jobs,
        ProgressJobArgs args,
        CancellationToken cancellationToken
    )
    {
        return _Id(await jobs.EnqueueAsync(args, _NoRetries, cancellationToken));
    }

    // Two bodies over the threshold and one under it, so the claimed rows read beside one the store keeps whole.
    private static async Task<IReadOnlyList<string>> _PublishDocumentsAsync(
        IBus bus,
        CancellationToken cancellationToken
    )
    {
        var receipts = new List<string>();
        foreach (var (documentId, length) in new[] { (1, 4096), (2, 64 * 1024), (3, 64) })
        {
            var receipt = await bus.PublishAsync(
                SandboxDocumentAttached.Topic,
                new SandboxDocumentAttached(documentId, new string('x', length)),
                cancellationToken
            );
            receipts.Add(_Id(receipt));
        }

        return receipts;
    }

    private static async Task<IReadOnlyList<string>> _PublishOrdersAsync(IBus bus, CancellationToken cancellationToken)
    {
        var receipts = new List<string>();
        for (var orderId = 1; orderId <= 10; orderId++)
        {
            var receipt = await bus.PublishAsync(
                SandboxOrderPlaced.Topic,
                new SandboxOrderPlaced(orderId, ShouldFail: orderId % 5 == 0),
                cancellationToken
            );
            receipts.Add(_Id(receipt));
        }

        return receipts;
    }

    // Four declined payments and three warehouse timeouts: the order id differs in every message, so the fingerprint
    // folds each cause into one group while the two causes stay apart.
    private static async Task<IReadOnlyList<string>> _PublishFailuresByCauseAsync(
        IBus bus,
        CancellationToken cancellationToken
    )
    {
        var receipts = new List<string>();
        foreach (var orderId in new[] { 7101, 7102, 7135, 7240 })
        {
            var message = new SandboxOrderPlaced(orderId, ShouldFail: true, "payment was declined");
            receipts.Add(_Id(await bus.PublishAsync(SandboxOrderPlaced.Topic, message, cancellationToken)));
        }

        foreach (var orderId in new[] { 8301, 8317, 8452 })
        {
            var message = new SandboxOrderPlaced(orderId, ShouldFail: true, SandboxOrderPlaced.StockTimeoutCause);
            receipts.Add(_Id(await bus.PublishAsync(SandboxOrderPlaced.Topic, message, cancellationToken)));
        }

        return receipts;
    }

    private static async Task<IReadOnlyList<string>> _PublishEachContractAsync(
        IBus bus,
        IQueue queue,
        CancellationToken cancellationToken
    )
    {
        return
        [
            _Id(
                await bus.PublishAsync(
                    SandboxOrderPlaced.Topic,
                    new SandboxOrderPlaced(OrderId: 2001, ShouldFail: false),
                    cancellationToken
                )
            ),
            _Id(
                await bus.PublishAsync(
                    SandboxPaymentCaptured.Topic,
                    new SandboxPaymentCaptured(PaymentId: 2002, ShouldFail: false),
                    cancellationToken
                )
            ),
            _Id(
                await queue.EnqueueAsync(
                    SandboxShipmentRequested.Topic,
                    new SandboxShipmentRequested(ShipmentId: 2003, ShouldFail: false),
                    cancellationToken
                )
            ),
            _Id(
                await queue.EnqueueAsync(
                    SandboxStockCounted.Topic,
                    new SandboxStockCounted(Sku: 2004, CountSeconds: 0),
                    cancellationToken
                )
            ),
        ];
    }

    private static async Task<IReadOnlyList<string>> _EnqueueFailingShipmentsAsync(
        IQueue queue,
        CancellationToken cancellationToken
    )
    {
        var receipts = new List<string>();
        foreach (var shipmentId in new[] { 3101, 3102, 3107 })
        {
            var message = new SandboxShipmentRequested(shipmentId, ShouldFail: true);
            receipts.Add(_Id(await queue.EnqueueAsync(SandboxShipmentRequested.Topic, message, cancellationToken)));
        }

        return receipts;
    }

    private static async Task<string> _HoldConsumedOrderAsync(
        SandboxScenarioServices services,
        CancellationToken cancellationToken
    )
    {
        var order = new SandboxOrderPlaced(OrderId: 6001, ShouldFail: false);
        var receipt = await services.Bus.PublishAsync(SandboxOrderPlaced.Topic, order, cancellationToken);
        var generation = await _WaitUntilConsumedAsync(services, receipt, cancellationToken);
        var inbox = services.Storage.GetInboxOperationsApi();
        await _ApplyAsync(
            inbox.HoldAsync,
            generation,
            "Kept as evidence for the audit of order 6001.",
            cancellationToken
        );

        return _Id(receipt);
    }

    // The held row's scenario writes one kind of receipt. A re-execution and a release add two more, so the operator
    // log has operation types to tell apart and filter by.
    private static async Task<IReadOnlyList<string>> _RecordOperatorActionsAsync(
        SandboxScenarioServices services,
        CancellationToken cancellationToken
    )
    {
        var inbox = services.Storage.GetInboxOperationsApi();

        var failing = new SandboxOrderPlaced(OrderId: 6101, ShouldFail: true, "was rejected by the fraud check");
        var failed = await services.Bus.PublishAsync(SandboxOrderPlaced.Topic, failing, cancellationToken);
        var failedGeneration = await _WaitUntilConsumedAsync(services, failed, cancellationToken);
        await _ApplyAsync(
            inbox.ForceReprocessAsync,
            failedGeneration,
            "Fraud check rule fixed; running order 6101 again.",
            cancellationToken
        );

        var consumed = await services.Bus.PublishAsync(
            SandboxOrderPlaced.Topic,
            new SandboxOrderPlaced(OrderId: 6102, ShouldFail: false),
            cancellationToken
        );
        var consumedGeneration = await _WaitUntilConsumedAsync(services, consumed, cancellationToken);
        await _ApplyAsync(
            inbox.HoldAsync,
            consumedGeneration,
            "Kept while the refund of order 6102 is open.",
            cancellationToken
        );
        await _ApplyAsync(
            inbox.ReleaseHoldAsync,
            consumedGeneration,
            "Refund of order 6102 closed.",
            cancellationToken
        );

        return [_Id(failed), _Id(consumed)];
    }

    // Exactly the consumer's failure threshold, so every run stores the same two failed rows: a third message would
    // race the pause and be stored on some runs only.
    private static async Task<IReadOnlyList<string>> _TripPaymentsCircuitAsync(
        IBus bus,
        CancellationToken cancellationToken
    )
    {
        var receipts = new List<string>();
        foreach (var paymentId in new[] { 5201, 5202 })
        {
            var message = new SandboxPaymentCaptured(paymentId, ShouldFail: true);
            receipts.Add(_Id(await bus.PublishAsync(SandboxPaymentCaptured.Topic, message, cancellationToken)));
        }

        return receipts;
    }

    // Staggered durations, so the backlog count steps down while a tester watches instead of emptying at once.
    private static async Task<IReadOnlyList<string>> _EnqueueStockCountsAsync(
        IQueue queue,
        CancellationToken cancellationToken
    )
    {
        var receipts = new List<string>();
        for (var index = 0; index < 5; index++)
        {
            var message = new SandboxStockCounted(Sku: 4001 + index, CountSeconds: 45 + (30 * index));
            receipts.Add(_Id(await queue.EnqueueAsync(SandboxStockCounted.Topic, message, cancellationToken)));
        }

        return receipts;
    }

    // A new pair of accounts on every run, so a key an earlier run left parked holds none of this run's changes.
    private static async Task<IReadOnlyList<string>> _EnqueueAccountChangesAsync(
        IQueue queue,
        CancellationToken cancellationToken
    )
    {
        var parked = RandomNumberGenerator.GetInt32(10_000, 1_000_000);
        var running = parked + 1_000_000;
        SandboxAccountChanged[] changes =
        [
            new(parked, Change: 1, ShouldFail: true),
            new(parked, Change: 2, ShouldFail: false),
            new(parked, Change: 3, ShouldFail: false),
            new(running, Change: 1, ShouldFail: false),
            new(running, Change: 2, ShouldFail: false),
        ];

        var receipts = new List<string>();
        foreach (var change in changes)
        {
            var options = new QueueOptions
            {
                RoutingAffinityKey = change.AccountId.ToString(CultureInfo.InvariantCulture),
            };
            receipts.Add(
                _Id(await queue.EnqueueAsync(SandboxAccountChanged.Topic, change, options, cancellationToken))
            );
        }

        return receipts;
    }

    // One more than a 30 s window handles before the dispatch grace ends, so the later rows are due for retry pickup
    // while their deliveries still wait.
    private static async Task<IReadOnlyList<string>> _EnqueueQuotesAsync(
        IQueue queue,
        CancellationToken cancellationToken
    )
    {
        var receipts = new List<string>();
        for (var index = 0; index < 6; index++)
        {
            var message = new SandboxQuoteRequested(QuoteId: 5001 + index);
            receipts.Add(_Id(await queue.EnqueueAsync(SandboxQuoteRequested.Topic, message, cancellationToken)));
        }

        return receipts;
    }

    // Two full batches and a partial one, so the last batch closes on the wait rather than the size.
    private static async Task<IReadOnlyList<string>> _EnqueueStockMovementsAsync(
        IQueue queue,
        CancellationToken cancellationToken
    )
    {
        var receipts = new List<string>();
        for (var index = 0; index < 1_100; index++)
        {
            var message = new SandboxStockMoved(MovementId: 6001 + index, Quantity: 1 + (index % 5));
            receipts.Add(_Id(await queue.EnqueueAsync(SandboxStockMoved.Topic, message, cancellationToken)));
        }

        return receipts;
    }

    /// <summary>
    /// Waits until <see cref="SandboxOrderPlacedConsumer"/> has finished the published order, because an operator
    /// action is refused on a row that is still being processed.
    /// </summary>
    /// <exception cref="TimeoutException">The consumer did not finish the message in time.</exception>
    private static async Task<InboxGenerationView> _WaitUntilConsumedAsync(
        SandboxScenarioServices services,
        PublishReceipt receipt,
        CancellationToken cancellationToken
    )
    {
        var inbox = services.Storage.GetInboxOperationsApi();
        var query = new InboxGenerationQuery
        {
            MessageId = Ensure.NotNull(receipt.MessageId),
            ConsumerIdentity = SandboxConsumerIds.Orders,
        };
        var started = services.Clock.GetTimestamp();

        while (true)
        {
            var generations = await inbox.QueryAsync(query, _SeedOperator, cancellationToken);
            var finished = generations.Items.FirstOrDefault(static generation =>
                generation is { IsCurrentGeneration: true, TerminalAt: not null }
            );

            if (finished is not null)
            {
                return finished;
            }

            if (services.Clock.GetElapsedTime(started) > _ConsumeTimeout)
            {
                throw new TimeoutException(
                    $"{SandboxConsumerIds.Orders} did not finish message {query.MessageId} within {_ConsumeTimeout}."
                );
            }

            await Task.Delay(_ConsumePollInterval, services.Clock, cancellationToken);
        }
    }

    /// <summary>Applies one inbox operation as the seed operator, the way the dashboard's command applies it.</summary>
    /// <exception cref="InvalidOperationException">The store refused the operation.</exception>
    private static async Task _ApplyAsync(
        Func<InboxOperationRequest, CancellationToken, ValueTask<InboxOperationResult>> operation,
        InboxGenerationView generation,
        string reason,
        CancellationToken cancellationToken
    )
    {
        var request = new InboxOperationRequest(
            Guid.CreateVersion7(),
            generation.IncarnationId,
            generation.Status,
            reason,
            _SeedOperator
        );
        var result = await operation(request, cancellationToken);

        if (result.Outcome != InboxOperationOutcome.Applied)
        {
            throw new InvalidOperationException(
                $"The store refused {result.OperationType} on message {generation.MessageId}: {result.Outcome}."
            );
        }
    }

    private static string _Id(Guid id) => id.ToString("D");

    private static string _Id(PublishReceipt receipt) =>
        receipt.StorageId?.ToString("D") ?? receipt.MessageId ?? "(not stored)";
}
