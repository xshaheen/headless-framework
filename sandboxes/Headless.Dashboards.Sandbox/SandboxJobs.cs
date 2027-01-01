// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Reliability;

namespace Headless.Dashboards.Sandbox;

/// <summary>Shape of a <see cref="ProgressJob"/> run; the scenarios pick values that make each dashboard state last long enough to observe.</summary>
/// <param name="Steps">How many steps the run reports, one report per step.</param>
/// <param name="StepDelayMs">How long each step takes.</param>
/// <param name="FailAtStep">The step at which the run throws, or <see langword="null"/> to finish.</param>
/// <param name="Label">Text shown in each progress message.</param>
public sealed record ProgressJobArgs(int Steps, int StepDelayMs, int? FailAtStep, string Label);

/// <summary>Reports progress once per step, so the dashboard shows a moving bar, then finishes or fails as asked.</summary>
[Job(SandboxJobIds.Progress)]
public sealed class ProgressJob : IJob<ProgressJobArgs>
{
    public async ValueTask<Result> ExecuteAsync(
        JobContext<ProgressJobArgs> context,
        CancellationToken cancellationToken
    )
    {
        var args = context.Request;
        for (var step = 1; step <= args.Steps; step++)
        {
            await Task.Delay(args.StepDelayMs, cancellationToken);
            context.ReportProgress(
                100d * step / args.Steps,
                string.Create(CultureInfo.InvariantCulture, $"{args.Label}: step {step} of {args.Steps}")
            );

            if (step == args.FailAtStep)
            {
                throw new InvalidOperationException(
                    string.Create(CultureInfo.InvariantCulture, $"{args.Label} failed at step {step} of {args.Steps}.")
                );
            }
        }

        return Result.Success;
    }
}

/// <summary>The file a <see cref="ReportExportJob"/> run writes.</summary>
public enum ReportFormat
{
    Csv,
    Excel,
}

/// <summary>
/// A request with a required value, an enum, a list, and a dictionary, so the add forms show each kind of field.
/// </summary>
/// <param name="Folder">Where the export is written.</param>
/// <param name="Format">The file to write.</param>
/// <param name="Accounts">The accounts to export.</param>
/// <param name="Labels">Labels copied onto the file.</param>
/// <param name="BatchSize">Rows read at a time.</param>
/// <param name="Compress">Whether the file is compressed.</param>
public sealed record ReportExportArgs(
    [property: JsonRequired] string Folder,
    [property: JsonRequired] ReportFormat Format,
    int[] Accounts,
    Dictionary<string, string>? Labels = null,
    [property: Range(1, 500)] int BatchSize = 100,
    bool Compress = false
);

/// <summary>Does nothing; it exists to show the form its request draws.</summary>
[Job(SandboxJobIds.ReportExport)]
public sealed class ReportExportJob : IJob<ReportExportArgs>
{
    public ValueTask<Result> ExecuteAsync(JobContext<ReportExportArgs> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

/// <summary>Runs briefly without reporting progress, the baseline a row with no progress must keep.</summary>
[Job(SandboxJobIds.Quiet)]
public sealed class QuietJob : IJob
{
    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

        return Result.Success;
    }
}

/// <summary>Fails at once without reporting progress, so the dashboard has a Failed row to requeue.</summary>
[Job(SandboxJobIds.AlwaysFails)]
public sealed class AlwaysFailsJob : IJob
{
    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        throw new InvalidOperationException("Sandbox job failed on purpose.");
    }
}

/// <summary>
/// Fails at once with a <see cref="TimeoutException"/>, so the Failed list shows a second exception type beside the
/// <see cref="InvalidOperationException"/> every other failing sandbox job throws.
/// </summary>
[Job(SandboxJobIds.TimesOut)]
public sealed class TimesOutJob : IJob
{
    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        throw new TimeoutException("The warehouse API did not answer within 30 seconds.");
    }
}

/// <summary>Retries once immediately so a hung job produces two timed-out attempts in the dashboard history.</summary>
public sealed class HungTimeoutFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(1);
}

/// <summary>
/// Ignores its cancellation token past its 2-second execution timeout so the executor abandons each attempt with
/// <see cref="JobTimeoutException"/> and settles the run without waiting for the handler.
/// </summary>
[Job(SandboxJobIds.HungTimeout, TimeoutSeconds = 2, FailurePolicy = typeof(HungTimeoutFailurePolicy))]
public sealed class HungTimeoutJob : IJob
{
    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        // Deliberately ignores cancellationToken to demonstrate uncooperative handler abandonment; bounded at 10 s so
        // the sandbox process does not retain tasks indefinitely.
        await Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None);

        return Result.Success;
    }
}

/// <summary>The order a <see cref="OrderSyncJob"/> run syncs; only this id differs between the runs of one scenario.</summary>
/// <param name="OrderId">The order the run fails to sync.</param>
public sealed record OrderSyncArgs(int OrderId);

/// <summary>
/// Fails with a message that carries the order id, so every run's message differs while the cause does not: the
/// failures share one fingerprint and the dashboard groups them into one Needs you item.
/// </summary>
[Job(SandboxJobIds.OrderSync)]
public sealed class OrderSyncJob : IJob<OrderSyncArgs>
{
    public ValueTask<Result> ExecuteAsync(JobContext<OrderSyncArgs> context, CancellationToken cancellationToken)
    {
        throw new InvalidOperationException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Order {context.Request.OrderId} could not be synced: the warehouse API answered 503."
            )
        );
    }
}

/// <summary>One step of the sandbox chain: its name, and whether it fails.</summary>
/// <param name="Step">The step's name, shown in its failure message.</param>
/// <param name="Fails">Whether the step throws instead of finishing.</param>
public sealed record ChainStepArgs(string Step, bool Fails);

/// <summary>A chain step that runs briefly, then finishes or fails as its arguments say.</summary>
[Job(SandboxJobIds.ChainStep)]
public sealed class ChainStepJob : IJob<ChainStepArgs>
{
    public async ValueTask<Result> ExecuteAsync(JobContext<ChainStepArgs> context, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);

        if (context.Request.Fails)
        {
            throw new InvalidOperationException($"Chain step '{context.Request.Step}' failed on purpose.");
        }

        return Result.Success;
    }
}

/// <summary>
/// Runs 15 s, then fails. Its scenario schedules it every 10 s under the skip overlap policy, so occurrences that fall
/// due while one still runs are skipped and every occurrence that runs fails.
/// </summary>
[Job(SandboxJobIds.OverlapFails)]
public sealed class OverlapFailsJob : IJob
{
    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);

        throw new InvalidOperationException("The nightly ledger export timed out.");
    }
}

/// <summary>
/// A cron job defined in code: the host seeds its definition as it starts, so the Cron jobs view always lists it. It
/// runs at 03:00 each day and does nothing.
/// </summary>
[Job(SandboxJobIds.NightlyReport, Cron = "0 0 3 * * *")]
public sealed class NightlyReportJob : IJob
{
    public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

/// <summary>
/// Reports progress for 5 minutes and never observes its cancellation token, so Cancel only requests a stop: the
/// dashboard shows the request while the run keeps going until it ends on its own.
/// </summary>
[Job(SandboxJobIds.Stubborn)]
public sealed class StubbornJob : IJob
{
    private const int _Steps = 300;

    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        for (var step = 1; step <= _Steps; step++)
        {
            // CancellationToken.None, not cancellationToken: the job stands in for code that cannot be interrupted.
            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
            context.ReportProgress(
                100d * step / _Steps,
                string.Create(CultureInfo.InvariantCulture, $"ignoring cancellation: second {step} of {_Steps}")
            );
        }

        return Result.Success;
    }
}

/// <summary>The order a <see cref="TraceCheckoutJob"/> run checks out, carried into the message it publishes.</summary>
/// <param name="OrderId">The order the run checks out.</param>
public sealed record TraceCheckoutArgs(int OrderId);

/// <summary>
/// Publishes <see cref="SandboxCheckoutCompleted"/> and passes no correlation id: the message takes the run's
/// correlation id and the run as its cause, so the trace page shows the run with its message under it.
/// </summary>
[Job(SandboxJobIds.TraceCheckout)]
public sealed class TraceCheckoutJob(IBus bus) : IJob<TraceCheckoutArgs>
{
    public async ValueTask<Result> ExecuteAsync(
        JobContext<TraceCheckoutArgs> context,
        CancellationToken cancellationToken
    )
    {
        await bus.PublishAsync(
            SandboxCheckoutCompleted.Topic,
            new SandboxCheckoutCompleted(context.Request.OrderId),
            cancellationToken
        );

        return Result.Success;
    }
}

/// <summary>The order a <see cref="TraceFollowUpJob"/> run follows up.</summary>
/// <param name="OrderId">The order the run follows up.</param>
public sealed record TraceFollowUpArgs(int OrderId);

/// <summary>
/// The job <see cref="SandboxFulfilmentConsumer"/> schedules while it consumes a checkout, the last row of the same
/// trace. It does nothing.
/// </summary>
[Job(SandboxJobIds.TraceFollowUp)]
public sealed class TraceFollowUpJob : IJob<TraceFollowUpArgs>
{
    public ValueTask<Result> ExecuteAsync(JobContext<TraceFollowUpArgs> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

/// <summary>Shared workflow step-result, checkpoint, signal, and decision keys demonstrated by the sandbox workflow jobs.</summary>
public static class SandboxWorkflowKeys
{
    public static readonly JobStepKey<string> Quote = new("sandbox.quote", "v1");
    public static readonly JobCheckpointKey<int> ProgressCursor = new("sandbox.cursor", "v1");
    public static readonly JobSignalKey<string> PaymentCaptured = new("sandbox.payment-captured", "v1");
    public static readonly JobDecisionPath Approve = new("approve");
    public static readonly JobDecisionPath Review = new("review");
}

/// <summary>Input for <see cref="WorkflowRiskDeciderJob"/>.</summary>
/// <param name="OrderId">Identifier of the order being scored.</param>
/// <param name="Approve">Whether to select <see cref="SandboxWorkflowKeys.Approve"/> instead of <see cref="SandboxWorkflowKeys.Review"/>.</param>
public sealed record WorkflowRiskDeciderArgs(int OrderId, bool Approve);

/// <summary>Decider step that routes an order workflow down the approved or manual-review path.</summary>
[Job(SandboxJobIds.WorkflowRiskDecider)]
public sealed class WorkflowRiskDeciderJob : IJob<WorkflowRiskDeciderArgs>
{
    public ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowRiskDeciderArgs> context,
        CancellationToken cancellationToken
    )
    {
        context.Decide(context.Request.Approve ? SandboxWorkflowKeys.Approve : SandboxWorkflowKeys.Review);
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>Input for <see cref="WorkflowQuoteStepJob"/>.</summary>
/// <param name="OrderId">Identifier of the order being quoted.</param>
public sealed record WorkflowQuoteStepArgs(int OrderId);

/// <summary>Workflow step that records a typed durable output via <see cref="JobContext.SetResult{T}"/>.</summary>
[Job(SandboxJobIds.WorkflowQuoteStep)]
public sealed class WorkflowQuoteStepJob : IJob<WorkflowQuoteStepArgs>
{
    public ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowQuoteStepArgs> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResult(
            SandboxWorkflowKeys.Quote,
            string.Create(CultureInfo.InvariantCulture, $"quote-{context.Request.OrderId}")
        );
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>Input for <see cref="WorkflowChargeStepJob"/>.</summary>
/// <param name="OrderId">Identifier of the order being charged.</param>
public sealed record WorkflowChargeStepArgs(int OrderId);

/// <summary>Workflow step that reads a predecessor step result and saves a resumable checkpoint.</summary>
[Job(SandboxJobIds.WorkflowChargeStep)]
public sealed class WorkflowChargeStepJob : IJob<WorkflowChargeStepArgs>
{
    public async ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowChargeStepArgs> context,
        CancellationToken cancellationToken
    )
    {
        var quote = await context.GetStepResultAsync(SandboxWorkflowKeys.Quote, cancellationToken);
        if (!quote.TryGetValue(out _))
        {
            context.Fail("Cannot charge order without a prior quote result.");
        }

        var cursor = await context.GetCheckpointAsync(SandboxWorkflowKeys.ProgressCursor, cancellationToken);
        var next = cursor.TryGetValue(out var current) ? current + 1 : 1;
        await context.SaveCheckpointAsync(SandboxWorkflowKeys.ProgressCursor, next, cancellationToken);

        return Result.Success;
    }
}

/// <summary>The stable job identities the scenarios and the feature map name.</summary>
public static class SandboxJobIds
{
    public const string Progress = "sandbox.progress";
    public const string Quiet = "sandbox.quiet";
    public const string ReportExport = "sandbox.report-export";
    public const string AlwaysFails = "sandbox.always-fails";
    public const string TimesOut = "sandbox.times-out";
    public const string HungTimeout = "sandbox.hung-timeout";
    public const string OrderSync = "sandbox.order-sync";
    public const string ChainStep = "sandbox.chain-step";
    public const string OverlapFails = "sandbox.overlap-fails";
    public const string NightlyReport = "sandbox.nightly-report";
    public const string Stubborn = "sandbox.stubborn";
    public const string TraceCheckout = "sandbox.trace-checkout";
    public const string TraceFollowUp = "sandbox.trace-follow-up";
    public const string WorkflowQuoteStep = "sandbox.workflow-quote";
    public const string WorkflowChargeStep = "sandbox.workflow-charge";
    public const string WorkflowRiskDecider = "sandbox.workflow-risk-decider";
    public const string WorkflowPostPaymentStep = "sandbox.workflow-post-payment";
    public const string WorkflowReserveStock = "sandbox.workflow-reserve-stock";
    public const string WorkflowReleaseStock = "sandbox.workflow-release-stock";
    public const string WorkflowCapturePayment = "sandbox.workflow-capture-payment";
    public const string WorkflowRefundPayment = "sandbox.workflow-refund-payment";
    public const string WorkflowShipOrderFails = "sandbox.workflow-ship-order-fails";
    public const string WorkflowRetryOnce = "sandbox.workflow-retry-once";
}

/// <summary>Input for <see cref="WorkflowReserveStockJob"/>.</summary>
/// <param name="OrderId">Identifier of the order whose stock is reserved.</param>
public sealed record WorkflowReserveStockArgs(int OrderId);

/// <summary>Input for <see cref="WorkflowReleaseStockJob"/>.</summary>
/// <param name="OrderId">Identifier of the order whose stock reservation is released.</param>
public sealed record WorkflowReleaseStockArgs(int OrderId);

/// <summary>Workflow step that reserves inventory for an order.</summary>
[Job(SandboxJobIds.WorkflowReserveStock)]
public sealed class WorkflowReserveStockJob : IJob<WorkflowReserveStockArgs>
{
    public ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowReserveStockArgs> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);
}

/// <summary>Compensation undo that releases reserved inventory.</summary>
[Job(SandboxJobIds.WorkflowReleaseStock)]
public sealed class WorkflowReleaseStockJob : IJob<WorkflowReleaseStockArgs>
{
    public ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowReleaseStockArgs> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);
}

/// <summary>Input for <see cref="WorkflowCapturePaymentJob"/>.</summary>
/// <param name="OrderId">Identifier of the order being charged.</param>
/// <param name="RefundShouldFail">Whether the dynamically registered refund undo should fail to demonstrate operator repair.</param>
public sealed record WorkflowCapturePaymentArgs(int OrderId, bool RefundShouldFail);

/// <summary>Input for <see cref="WorkflowRefundPaymentJob"/>.</summary>
/// <param name="OrderId">Identifier of the order being refunded.</param>
/// <param name="ShouldFail">Whether the refund undo throws to leave the workflow in <c>CompensationFailed</c>.</param>
public sealed record WorkflowRefundPaymentArgs(int OrderId, bool ShouldFail);

/// <summary>Workflow step that captures payment and registers its dynamic refund compensation.</summary>
[Job(SandboxJobIds.WorkflowCapturePayment)]
public sealed class WorkflowCapturePaymentJob : IJob<WorkflowCapturePaymentArgs>
{
    public async ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowCapturePaymentArgs> context,
        CancellationToken cancellationToken
    )
    {
        await context.RegisterCompensationAsync(
            new WorkflowRefundPaymentArgs(context.Request.OrderId, context.Request.RefundShouldFail),
            new JobCompensationOptions { OperationKey = "refund-payment", Retries = 0 },
            cancellationToken
        );

        return Result.Success;
    }
}

/// <summary>Compensation undo that refunds payment or fails on purpose so the dashboard shows a repairable workflow.</summary>
[Job(SandboxJobIds.WorkflowRefundPayment)]
public sealed class WorkflowRefundPaymentJob : IJob<WorkflowRefundPaymentArgs>
{
    public ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowRefundPaymentArgs> context,
        CancellationToken cancellationToken
    )
    {
        if (context.Request.ShouldFail)
        {
            throw new InvalidOperationException("Refund gateway returned 503.");
        }

        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>Input for <see cref="WorkflowShipOrderFailsJob"/>.</summary>
/// <param name="OrderId">Identifier of the order whose shipment step fails to trigger compensation.</param>
public sealed record WorkflowShipOrderFailsArgs(int OrderId);

/// <summary>Workflow step that fails permanently to trigger reverse-order compensation.</summary>
[Job(SandboxJobIds.WorkflowShipOrderFails)]
public sealed class WorkflowShipOrderFailsJob : IJob<WorkflowShipOrderFailsArgs>
{
    public ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowShipOrderFailsArgs> context,
        CancellationToken cancellationToken
    )
    {
        context.Fail("Carrier rejected shipment.");
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>Input for <see cref="WorkflowPostPaymentStepJob"/>.</summary>
/// <param name="OrderId">Identifier of the order being fulfilled after payment capture.</param>
public sealed record WorkflowPostPaymentStepArgs(int OrderId);

/// <summary>Workflow step that reads an external signal payload after a workflow wait completes.</summary>
[Job(SandboxJobIds.WorkflowPostPaymentStep)]
public sealed class WorkflowPostPaymentStepJob : IJob<WorkflowPostPaymentStepArgs>
{
    public async ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowPostPaymentStepArgs> context,
        CancellationToken cancellationToken
    )
    {
        var payment = await context.GetSignalAsync(SandboxWorkflowKeys.PaymentCaptured, cancellationToken);
        if (!payment.TryGetValue(out _))
        {
            context.Fail("Expected a captured payment signal before fulfilling the order.");
        }

        return Result.Success;
    }
}

/// <summary>Input for <see cref="WorkflowRetryOnceJob"/>.</summary>
/// <param name="OrderId">Identifier of the order whose payment step fails on the first run and succeeds on retry.</param>
public sealed record WorkflowRetryOnceArgs(int OrderId);

/// <summary>
/// Workflow step that reads the upstream quote result, persists a durable checkpoint and fails on its first execution
/// so the workflow ends <c>Failed</c> with <c>Retry</c> available, then succeeds once reopened by an operator.
/// </summary>
[Job(SandboxJobIds.WorkflowRetryOnce)]
public sealed class WorkflowRetryOnceJob : IJob<WorkflowRetryOnceArgs>
{
    public async ValueTask<Result> ExecuteAsync(
        JobContext<WorkflowRetryOnceArgs> context,
        CancellationToken cancellationToken
    )
    {
        var quote = await context.GetStepResultAsync(SandboxWorkflowKeys.Quote, cancellationToken);
        if (!quote.TryGetValue(out _))
        {
            context.Fail("Upstream quote result was unavailable.");
        }

        var checkpoint = await context.GetCheckpointAsync(SandboxWorkflowKeys.ProgressCursor, cancellationToken);
        if (!checkpoint.IsAvailable)
        {
            await context.SaveCheckpointAsync(SandboxWorkflowKeys.ProgressCursor, 1, cancellationToken);
            context.Fail("Transient downstream outage on first attempt; retry after recovery.");
        }

        return Result.Success;
    }
}
