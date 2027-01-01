// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using Headless.Messaging;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.RequestReply;

internal sealed record ConformanceQuoteRequest(string Sku);

internal sealed record ConformanceFailingRequest(string Sku);

/// <summary>A request whose responder waits for the scenario's release before it answers.</summary>
internal sealed record ConformanceHeldRequest(string Sku);

/// <summary>A request whose responder returns an error.</summary>
internal sealed record ConformanceRefusedRequest(string Sku);

/// <summary>A request whose only consumer is a plain consumer, not a responder.</summary>
internal sealed record ConformancePlainRequest(string Sku);

internal sealed record ConformanceAuditMessage(string Marker);

/// <summary>The response every conformance responder returns, carrying the tenant the responder saw.</summary>
internal sealed record ConformanceQuote(string Sku, string? TenantId);

/// <summary>A request whose answer is one subtype of a polymorphic response contract.</summary>
internal sealed record ConformanceStockRequest(string Sku);

/// <summary>
/// A polymorphic response contract: the responder declares the abstract base, and the caller reads back the subtype
/// the responder returned through its <c>$type</c> discriminator.
/// </summary>
[JsonDerivedType(typeof(ConformanceInStock), "in-stock")]
[JsonDerivedType(typeof(ConformanceOutOfStock), "out-of-stock")]
internal abstract record ConformanceStock(string Sku);

internal sealed record ConformanceInStock(string Sku, int Quantity) : ConformanceStock(Sku);

internal sealed record ConformanceOutOfStock(string Sku, DateOnly RestockOn) : ConformanceStock(Sku);

/// <summary>Answers a stock request with a different subtype depending on the SKU.</summary>
internal sealed class ConformanceStockDesk(RequestReplyConformanceProbe probe)
    : IRespond<ConformanceStockRequest, ConformanceStock>
{
    /// <summary>The SKU prefix the desk answers as out of stock.</summary>
    public const string OutOfStockPrefix = "gone-";

    public static readonly DateOnly RestockOn = new(2027, 1, 15);

    public const int Quantity = 7;

    public ValueTask<Result<ConformanceStock>> RespondAsync(
        ConsumeContext<ConformanceStockRequest> context,
        CancellationToken cancellationToken
    )
    {
        var sku = context.Message.Sku;
        probe.Record("stock:" + sku, context);

        ConformanceStock answer = sku.StartsWith(OutOfStockPrefix, StringComparison.Ordinal)
            ? new ConformanceOutOfStock(sku, RestockOn)
            : new ConformanceInStock(sku, Quantity);
        return ValueTask.FromResult<Result<ConformanceStock>>(answer);
    }
}

internal sealed class ConformanceQuoteDesk(RequestReplyConformanceProbe probe)
    : IRespond<ConformanceQuoteRequest, ConformanceQuote>,
        IRespond<ConformanceFailingRequest, ConformanceQuote>,
        IRespond<ConformanceHeldRequest, ConformanceQuote>,
        IRespond<ConformanceRefusedRequest, ConformanceQuote>
{
    /// <summary>The reply header the quote responder sets, which the caller must read back unchanged.</summary>
    public const string SkuHeader = "x-conformance-sku";

    public ValueTask<Result<ConformanceQuote>> RespondAsync(
        ConsumeContext<ConformanceQuoteRequest> context,
        CancellationToken cancellationToken
    )
    {
        probe.Record("quote:" + context.Message.Sku, context);
        context.SetResponseHeader(ConformanceQuoteDesk.SkuHeader, context.Message.Sku);
        return ValueTask.FromResult<Result<ConformanceQuote>>(
            new ConformanceQuote(context.Message.Sku, context.TenantId)
        );
    }

    public ValueTask<Result<ConformanceQuote>> RespondAsync(
        ConsumeContext<ConformanceFailingRequest> context,
        CancellationToken cancellationToken
    )
    {
        probe.Record("failing:" + context.Message.Sku, context);
        throw new ArgumentException("The pricing table has no row for this SKU.", nameof(context));
    }

    public ValueTask<Result<ConformanceQuote>> RespondAsync(
        ConsumeContext<ConformanceRefusedRequest> context,
        CancellationToken cancellationToken
    )
    {
        probe.Record("refused:" + context.Message.Sku, context);
        return ValueTask.FromResult<Result<ConformanceQuote>>(
            new NotFoundError("conformance:sku_not_found", "The pricing table has no row for this SKU.")
            {
                Params = new Dictionary<string, object?>(StringComparer.Ordinal) { ["sku"] = context.Message.Sku },
            }
        );
    }

    public async ValueTask<Result<ConformanceQuote>> RespondAsync(
        ConsumeContext<ConformanceHeldRequest> context,
        CancellationToken cancellationToken
    )
    {
        probe.Record("held:" + context.Message.Sku, context);
        probe.HeldStarted.TrySetResult();

        // A scenario that fails before releasing disposes its container without stopping the host first. That drains the
        // consumers for the whole ShutdownTimeout before it cancels this token, so the failed test takes that much longer.
        await probe.HeldRelease.Task.WaitAsync(cancellationToken);
        return new ConformanceQuote(context.Message.Sku, context.TenantId);
    }
}

internal sealed class ConformancePlainConsumer(RequestReplyConformanceProbe probe) : IConsume<ConformancePlainRequest>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<ConformancePlainRequest> context,
        CancellationToken cancellationToken
    )
    {
        probe.Record("plain:" + context.Message.Sku, context);
        return ValueTask.FromResult(Result.Success);
    }
}

internal sealed class ConformanceAuditConsumer(RequestReplyConformanceProbe probe) : IConsume<ConformanceAuditMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<ConformanceAuditMessage> context,
        CancellationToken cancellationToken
    )
    {
        probe.Audits.Enqueue(context.Message.Marker);
        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>
/// What the source generator emits for the consumers above, written out because the harness assembly does not run the
/// generator.
/// </summary>
internal sealed class RequestReplyConformanceModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddQueueResponder<ConformanceQuoteDesk, ConformanceQuoteRequest, ConformanceQuote>(
            "conformance.request-reply.quote-desk",
            _Respond<ConformanceQuoteRequest>()
        );
        catalog.AddQueueResponder<ConformanceQuoteDesk, ConformanceFailingRequest, ConformanceQuote>(
            "conformance.request-reply.quote-desk",
            _Respond<ConformanceFailingRequest>()
        );
        catalog.AddQueueResponder<ConformanceQuoteDesk, ConformanceHeldRequest, ConformanceQuote>(
            "conformance.request-reply.quote-desk",
            _Respond<ConformanceHeldRequest>()
        );
        catalog.AddQueueResponder<ConformanceQuoteDesk, ConformanceRefusedRequest, ConformanceQuote>(
            "conformance.request-reply.quote-desk",
            _Respond<ConformanceRefusedRequest>()
        );
        catalog.AddQueueResponder<ConformanceStockDesk, ConformanceStockRequest, ConformanceStock>(
            "conformance.request-reply.stock-desk",
            static async (services, context, cancellationToken) =>
            {
                var typed = (ConsumeContext<ConformanceStockRequest>)context;
                return typed.RecordReply(
                    await ActivatorUtilities
                        .CreateInstance<ConformanceStockDesk>(services)
                        .RespondAsync(typed, cancellationToken)
                        .ConfigureAwait(false)
                );
            }
        );
        catalog.AddQueueConsumer<ConformancePlainConsumer, ConformancePlainRequest>(
            "conformance.request-reply.plain",
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<ConformancePlainConsumer>(services)
                    .ConsumeAsync((ConsumeContext<ConformancePlainRequest>)context, cancellationToken)
        );
        catalog.AddQueueConsumer<ConformanceAuditConsumer, ConformanceAuditMessage>(
            "conformance.request-reply.audit",
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<ConformanceAuditConsumer>(services)
                    .ConsumeAsync((ConsumeContext<ConformanceAuditMessage>)context, cancellationToken)
        );
    }

    private static MessageConsumerDispatch _Respond<TRequest>()
        where TRequest : class =>
        static async (services, context, cancellationToken) =>
        {
            var responder =
                (IRespond<TRequest, ConformanceQuote>)
                    (object)ActivatorUtilities.CreateInstance<ConformanceQuoteDesk>(services);
            var typed = (ConsumeContext<TRequest>)context;
            return typed.RecordReply(await responder.RespondAsync(typed, cancellationToken).ConfigureAwait(false));
        };
}
