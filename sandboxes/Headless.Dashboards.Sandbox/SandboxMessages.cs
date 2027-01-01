// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.Extensions.Logging;

namespace Headless.Dashboards.Sandbox;

/// <summary>A message whose consumer succeeds or fails as the publisher asks, so failed rows are deterministic.</summary>
/// <param name="OrderId">Sequence number, visible in the message content.</param>
/// <param name="ShouldFail">Whether the consumer throws.</param>
/// <param name="Cause">What the failure says, so failures group by cause; <see langword="null"/> uses the default.</param>
public sealed record SandboxOrderPlaced(int OrderId, bool ShouldFail, string? Cause = null)
{
    public static readonly SignalTopic<SandboxOrderPlaced> Topic = new(nameof(SandboxOrderPlaced));

    /// <summary>The cause whose failures throw <see cref="TimeoutException"/>, a group of their own.</summary>
    public const string StockTimeoutCause = "timed out reserving stock";
}

/// <summary>Consumes <see cref="SandboxOrderPlaced"/>; throws when the message asks to fail.</summary>
[BusConsumer(SandboxConsumerIds.Orders)]
public sealed class SandboxOrderPlacedConsumer : IConsume<SandboxOrderPlaced>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<SandboxOrderPlaced> context,
        CancellationToken cancellationToken
    )
    {
        if (context.Message.ShouldFail)
        {
            var text = string.Create(
                CultureInfo.InvariantCulture,
                $"Sandbox order {context.Message.OrderId} {context.Message.Cause ?? "failed on purpose"}."
            );

            // A failure fingerprint hashes the exception type and throw site, never the message, so a cause that
            // must form its own Needs you group throws its own exception type.
            throw context.Message.Cause is SandboxOrderPlaced.StockTimeoutCause
                ? new TimeoutException(text)
                : new InvalidOperationException(text);
        }

        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>A Queue-lane message whose consumer retries a failure later instead of ending it.</summary>
/// <param name="ShipmentId">Sequence number, visible in the message content.</param>
/// <param name="ShouldFail">Whether the consumer throws.</param>
public sealed record SandboxShipmentRequested(int ShipmentId, bool ShouldFail)
{
    public static readonly SignalTopic<SandboxShipmentRequested> Topic = new(nameof(SandboxShipmentRequested));
}

/// <summary>
/// Retries a failed shipment eight times, a minute after the first failure and then at doubling delays up to 15
/// minutes, so a failing row stays <c>Failed</c> with a retry pending for over an hour and its retry count moves
/// while a tester watches.
/// </summary>
public sealed class SandboxShipmentRetryPolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy)
    {
        policy.Delayed(retries: 8, initialDelay: TimeSpan.FromMinutes(1), maxDelay: TimeSpan.FromMinutes(15));
    }
}

/// <summary>Consumes <see cref="SandboxShipmentRequested"/>; a failure is retried under <see cref="SandboxShipmentRetryPolicy"/>.</summary>
[QueueConsumer(SandboxConsumerIds.Shipments, FailurePolicy = typeof(SandboxShipmentRetryPolicy))]
public sealed class SandboxShipmentRequestedConsumer : IConsume<SandboxShipmentRequested>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<SandboxShipmentRequested> context,
        CancellationToken cancellationToken
    )
    {
        if (context.Message.ShouldFail)
        {
            // IOException, not TimeoutException: the circuit breaker counts a timeout as transient, and eight retries
            // of three rows would open this consumer's circuit and defer the retries a tester is waiting to see.
            throw new IOException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Sandbox shipment {context.Message.ShipmentId} could not be booked: the carrier connection was reset."
                )
            );
        }

        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>A message whose consumer times out on request, the failure its circuit breaker counts.</summary>
/// <param name="PaymentId">Sequence number, visible in the message content.</param>
/// <param name="ShouldFail">Whether the consumer throws.</param>
public sealed record SandboxPaymentCaptured(int PaymentId, bool ShouldFail)
{
    public static readonly SignalTopic<SandboxPaymentCaptured> Topic = new(nameof(SandboxPaymentCaptured));
}

/// <summary>
/// Consumes <see cref="SandboxPaymentCaptured"/>. The host tunes its circuit breaker to open after two timeouts in a
/// row and stay open for 30 minutes, so two failing messages leave an open circuit to reset.
/// </summary>
[BusConsumer(SandboxConsumerIds.Payments)]
public sealed class SandboxPaymentCapturedConsumer : IConsume<SandboxPaymentCaptured>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<SandboxPaymentCaptured> context,
        CancellationToken cancellationToken
    )
    {
        if (context.Message.ShouldFail)
        {
            throw new TimeoutException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Sandbox payment {context.Message.PaymentId} timed out at the payment gateway."
                )
            );
        }

        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>A Queue-lane message whose consumer takes as long as the publisher asks before it succeeds.</summary>
/// <param name="Sku">Sequence number, visible in the message content.</param>
/// <param name="CountSeconds">How long the consumer takes; while it runs, the received row counts as backlog.</param>
public sealed record SandboxStockCounted(int Sku, int CountSeconds)
{
    public static readonly SignalTopic<SandboxStockCounted> Topic = new(nameof(SandboxStockCounted));
}

/// <summary>
/// Consumes <see cref="SandboxStockCounted"/> slowly and always succeeds, so its received rows stay stored and
/// unhandled long enough to read as a backlog.
/// </summary>
[QueueConsumer(SandboxConsumerIds.StockCounts)]
public sealed class SandboxStockCountedConsumer : IConsume<SandboxStockCounted>
{
    public async ValueTask<Result> ConsumeAsync(
        ConsumeContext<SandboxStockCounted> context,
        CancellationToken cancellationToken
    )
    {
        await Task.Delay(TimeSpan.FromSeconds(context.Message.CountSeconds), cancellationToken);

        return Result.Success;
    }
}

/// <summary>A Queue-lane message whose consumer handles the changes of one account in order.</summary>
/// <param name="AccountId">The account, which the publisher also sends as the routing affinity key.</param>
/// <param name="Change">The change's place in its account, visible in the message content.</param>
/// <param name="ShouldFail">Whether the consumer throws.</param>
public sealed record SandboxAccountChanged(int AccountId, int Change, bool ShouldFail)
{
    public static readonly SignalTopic<SandboxAccountChanged> Topic = new(nameof(SandboxAccountChanged));
}

/// <summary>
/// Consumes <see cref="SandboxAccountChanged"/>, one change of an account at a time. The host parks an account whose
/// change fails for good, so its later changes wait for an operator.
/// </summary>
[QueueConsumer(SandboxConsumerIds.Accounts)]
public sealed class SandboxAccountChangedConsumer : IConsume<SandboxAccountChanged>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<SandboxAccountChanged> context,
        CancellationToken cancellationToken
    )
    {
        return context.Message.ShouldFail
            ? throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Change {context.Message.Change} of account {context.Message.AccountId} was rejected"
                )
            )
            : ValueTask.FromResult(Result.Success);
    }
}

/// <summary>A Queue-lane message whose consumer the host limits to one delivery every 30 seconds.</summary>
/// <param name="QuoteId">Sequence number, visible in the message content.</param>
public sealed record SandboxQuoteRequested(int QuoteId)
{
    public static readonly SignalTopic<SandboxQuoteRequested> Topic = new(nameof(SandboxQuoteRequested));
}

/// <summary>
/// Consumes <see cref="SandboxQuoteRequested"/> at once and always succeeds. The host's rate limit is what makes a
/// burst wait, so its received rows stay stored and unhandled past the dispatch grace, where retry pickup finds them.
/// </summary>
[QueueConsumer(SandboxConsumerIds.CarrierQuotes)]
public sealed class SandboxQuoteRequestedConsumer : IConsume<SandboxQuoteRequested>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<SandboxQuoteRequested> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>A Queue-lane message its consumer handles in batches.</summary>
/// <param name="MovementId">Sequence number, visible in the message content.</param>
/// <param name="Quantity">How many units moved; the projection sums them per batch.</param>
public sealed record SandboxStockMoved(int MovementId, int Quantity)
{
    public static readonly SignalTopic<SandboxStockMoved> Topic = new(nameof(SandboxStockMoved));
}

/// <summary>
/// Retries a stock movement that failed inside a batch three times, from 30 s up to 5 minutes. A batch consumer needs
/// at least one delayed retry, because a member that fails is retried on its own later; the host's default policy has
/// none.
/// </summary>
public sealed class SandboxStockLevelRetryPolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy)
    {
        policy.Delayed(retries: 3, initialDelay: TimeSpan.FromSeconds(30), maxDelay: TimeSpan.FromMinutes(5));
    }
}

/// <summary>
/// Consumes <see cref="SandboxStockMoved"/> in batches and always succeeds. The host tunes it to batches of up to 500
/// messages or 1 s of waiting, so the consumer details show batch settings.
/// </summary>
[QueueConsumer(SandboxConsumerIds.StockLevels, FailurePolicy = typeof(SandboxStockLevelRetryPolicy))]
public sealed class SandboxStockLevelProjection : IConsumeBatch<SandboxStockMoved>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<SandboxStockMoved> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>
/// Logs how many messages each batch of <see cref="SandboxStockLevelProjection"/> held and how long it took, so the
/// consumer details list a batch middleware.
/// </summary>
public sealed class SandboxBatchTimingMiddleware(ILogger<SandboxBatchTimingMiddleware> logger)
    : IConsumeBatchMiddleware<ConsumeBatchContext>
{
    public async ValueTask<Result> InvokeAsync(
        ConsumeBatchContext context,
        ConsumeNext next,
        CancellationToken cancellationToken
    )
    {
        var startedAt = Stopwatch.GetTimestamp();
        var outcome = await next(cancellationToken);
        if (!logger.IsEnabled(LogLevel.Information))
        {
            return Result.Success;
        }

        logger.LogInformation(
            "Consumed a batch of {Count} {MessageType} messages in {Elapsed}",
            context.Messages.Count,
            context.MessageType.Name,
            Stopwatch.GetElapsedTime(startedAt)
        );

        return outcome;
    }
}

/// <summary>The message <see cref="TraceCheckoutJob"/> publishes, consumed by two subscribers.</summary>
/// <param name="OrderId">The order checked out, visible in the message content.</param>
public sealed record SandboxCheckoutCompleted(int OrderId)
{
    public static readonly SignalTopic<SandboxCheckoutCompleted> Topic = new(nameof(SandboxCheckoutCompleted));
}

/// <summary>Consumes <see cref="SandboxCheckoutCompleted"/> and does nothing: one of the two received generations.</summary>
[BusConsumer(SandboxConsumerIds.Invoices)]
public sealed class SandboxInvoiceConsumer : IConsume<SandboxCheckoutCompleted>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<SandboxCheckoutCompleted> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>
/// Consumes <see cref="SandboxCheckoutCompleted"/> and schedules a <see cref="TraceFollowUpJob"/> with no correlation
/// id: the job takes the message's correlation id and this subscriber's received row as its cause.
/// </summary>
[BusConsumer(SandboxConsumerIds.Fulfilment)]
public sealed class SandboxFulfilmentConsumer(IJobScheduler jobs) : IConsume<SandboxCheckoutCompleted>
{
    public async ValueTask<Result> ConsumeAsync(
        ConsumeContext<SandboxCheckoutCompleted> context,
        CancellationToken cancellationToken
    )
    {
        await jobs.EnqueueAsync(new TraceFollowUpArgs(context.Message.OrderId), cancellationToken);

        return Result.Success;
    }
}

/// <summary>
/// A message whose body the host stores in the claim-check store when it is over 1 KiB, so its published and received
/// rows keep only a reference.
/// </summary>
/// <param name="DocumentId">Sequence number, visible in the message content.</param>
/// <param name="Text">The document's text; its length decides whether the body is claimed.</param>
public sealed record SandboxDocumentAttached(int DocumentId, string Text)
{
    public static readonly SignalTopic<SandboxDocumentAttached> Topic = new(nameof(SandboxDocumentAttached));

    /// <summary>The body size over which the host claims a document's body.</summary>
    public const int ClaimCheckThresholdBytes = 1024;
}

/// <summary>Consumes <see cref="SandboxDocumentAttached"/> and does nothing: its received row is the claimed one.</summary>
[BusConsumer(SandboxConsumerIds.Documents)]
public sealed class SandboxDocumentAttachedConsumer : IConsume<SandboxDocumentAttached>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<SandboxDocumentAttached> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>The stable consumer identities the host tunes and the scenarios name.</summary>
public static class SandboxConsumerIds
{
    public const string Orders = "sandbox.orders";
    public const string Shipments = "sandbox.shipments";
    public const string Payments = "sandbox.payments";
    public const string StockCounts = "sandbox.stock-counts";
    public const string CarrierQuotes = "sandbox.carrier-quotes";
    public const string StockLevels = "sandbox.stock-levels";
    public const string Invoices = "sandbox.invoices";
    public const string Fulfilment = "sandbox.fulfilment";
    public const string Documents = "sandbox.documents";
    public const string Accounts = "sandbox.accounts";
}
