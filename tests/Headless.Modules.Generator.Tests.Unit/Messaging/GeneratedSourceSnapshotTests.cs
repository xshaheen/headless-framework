// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Tests.Messaging;

/// <summary>
/// Golden snapshots of the generated messaging part and its facts, one per emit branch. They exist so a change to how
/// the generator builds its output cannot silently change what it emits: any difference shows up as a snapshot diff.
/// </summary>
public sealed class GeneratedSourceSnapshotTests
{
    [Fact]
    public Task should_emit_a_typed_dispatcher_for_every_consumer_shape()
    {
        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Messaging;

            namespace Billing.Shapes;

            public interface IClock;

            public sealed record InvoiceIssued(string Number);
            public sealed record InvoicePaid(string Number);
            public sealed record PriceChanged(string Sku);
            public sealed record IssueInvoiceCommand(string OrderId);
            public sealed record CloseDay(int Day);
            public sealed record Rebuild(int Version);

            [BusConsumer("billing.invoice-projection")]
            public sealed class InvoiceProjection(IClock clock) : IConsume<InvoiceIssued>, IConsume<InvoicePaid>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoicePaid> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            [BusConsumer("billing.price-cache", EveryInstance = true)]
            public sealed class PriceCache : IConsume<PriceChanged>, IOnSubscriptionEstablished, IDisposable
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                public ValueTask OnSubscriptionEstablishedAsync(SubscriptionEstablishedContext context, CancellationToken cancellationToken) => default;
                public void Dispose() { }
            }

            [QueueConsumer("billing.issue-invoice")]
            internal sealed class IssueInvoice : IConsume<IssueInvoiceCommand>, IAsyncDisposable
            {
                ValueTask<Result> IConsume<IssueInvoiceCommand>.ConsumeAsync(ConsumeContext<IssueInvoiceCommand> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                public ValueTask DisposeAsync() => default;
            }

            [QueueConsumer("billing.close-day")]
            public sealed class CloseDayConsumer : IConsume<CloseDay>, IConsumerLifecycle
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<CloseDay> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                public ValueTask OnStartingAsync(CancellationToken cancellationToken) => default;
                public ValueTask OnStoppingAsync(CancellationToken cancellationToken) => default;
            }

            [QueueConsumer("billing.rebuild")]
            public sealed class RebuildConsumer : IConsume<Rebuild>, IConsumerLifecycle, IAsyncDisposable
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<Rebuild> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                public ValueTask OnStartingAsync(CancellationToken cancellationToken) => default;
                public ValueTask OnStoppingAsync(CancellationToken cancellationToken) => default;
                public ValueTask DisposeAsync() => default;
            }
            """
        );
    }

    [Fact]
    public Task should_emit_fully_qualified_names_for_nested_and_global_namespace_types()
    {
        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Messaging;

            public sealed record GlobalMessage(int Id);

            [BusConsumer("root.global")]
            public sealed class GlobalConsumer : IConsume<GlobalMessage>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<GlobalMessage> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            namespace Billing
            {
                public sealed record Payload(int Id);

                public static class Handlers
                {
                    [BusConsumer("billing.nested")]
                    public sealed class Nested : IConsume<Payload>, IConsume<GlobalMessage>
                    {
                        public ValueTask<Result> ConsumeAsync(ConsumeContext<Payload> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                        public ValueTask<Result> ConsumeAsync(ConsumeContext<GlobalMessage> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                    }
                }
            }

            namespace Billing_Handlers
            {
                [BusConsumer("billing.flattened")]
                public sealed class Nested : IConsume<Billing.Payload>
                {
                    public ValueTask<Result> ConsumeAsync(ConsumeContext<Billing.Payload> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
            }
            """
        );
    }

    [Fact]
    public Task should_emit_a_responder_registration_carrying_the_response_type_and_a_dispatcher_that_records_the_reply()
    {
        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Messaging;

            namespace Pricing;

            public sealed record GetQuote(string Sku);
            public sealed record Quote(decimal Price);
            public sealed record RefreshPrices(int Version);
            public sealed record GetPriceList(string Region);
            public sealed record PriceList(int Count);

            [QueueConsumer("pricing.get-quote")]
            public sealed class GetQuoteResponder : IRespond<GetQuote, Quote>
            {
                public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken) =>
                    new(new Quote(1m));
            }

            [QueueConsumer("pricing.desk")]
            public sealed class PricingDesk : IRespond<GetPriceList, PriceList>, IConsume<RefreshPrices>, IConsumerLifecycle, IAsyncDisposable
            {
                ValueTask<Result<PriceList>> IRespond<GetPriceList, PriceList>.RespondAsync(ConsumeContext<GetPriceList> context, CancellationToken cancellationToken) =>
                    new(new PriceList(2));
                public ValueTask<Result> ConsumeAsync(ConsumeContext<RefreshPrices> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                public ValueTask OnStartingAsync(CancellationToken cancellationToken) => default;
                public ValueTask OnStoppingAsync(CancellationToken cancellationToken) => default;
                public ValueTask DisposeAsync() => default;
            }
            """
        );
    }

    [Fact]
    public Task should_emit_a_failure_policy_factory_only_for_a_consumer_that_declares_one()
    {
        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Messaging;
            using Headless.Reliability;

            namespace Billing.Policies;

            public sealed record ChargeCard(string OrderId);
            public sealed record CardCharged(string OrderId);
            public sealed record ReceiptPrinted(string OrderId);

            public sealed class PaymentsPolicy : FailurePolicy
            {
                protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(retries: 2);
            }

            [QueueConsumer("billing.charge", FailurePolicy = typeof(PaymentsPolicy))]
            public sealed class Charge : IConsume<ChargeCard>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<ChargeCard> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            [BusConsumer("billing.ledger", FailurePolicy = typeof(PaymentsPolicy))]
            public sealed class Ledger : IConsume<CardCharged>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<CardCharged> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            [BusConsumer("billing.receipts")]
            public sealed class Receipts : IConsume<ReceiptPrinted>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<ReceiptPrinted> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """
        );
    }

    [Fact]
    public Task should_emit_a_batch_registration_and_a_batch_dispatcher_for_a_batch_consumer()
    {
        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Messaging;
            using Headless.Reliability;

            namespace Sales.Batches;

            public sealed record Order(string Id);
            public sealed record OrderLine(string Sku);
            public sealed record OrderNote(string Text);

            public sealed class ProjectionPolicy : FailurePolicy
            {
                protected override void Configure(FailurePolicyBuilder policy) =>
                    policy.Delayed(retries: 3, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1));
            }

            [BusConsumer("sales.order-projection")]
            public sealed class OrderProjection : IConsumeBatch<Order>, IConsumerLifecycle, IAsyncDisposable
            {
                public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<Order> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                public ValueTask OnStartingAsync(CancellationToken cancellationToken) => default;
                public ValueTask OnStoppingAsync(CancellationToken cancellationToken) => default;
                public ValueTask DisposeAsync() => default;
            }

            [QueueConsumer("sales.line-import", FailurePolicy = typeof(ProjectionPolicy))]
            public sealed class LineImport : IConsumeBatch<OrderLine>, IConsumeBatch<OrderNote>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<OrderLine> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                ValueTask<Result> IConsumeBatch<OrderNote>.ConsumeAsync(ConsumeBatchContext<OrderNote> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """
        );
    }

    private static Task _VerifyGenerated(string source)
    {
        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        // The part that calls each section is the same for every project, and has a snapshot of its own.
        return Verify(driver)
            .IgnoreGeneratedResult(result => string.Equals(result.HintName, "AppModule.g.cs", StringComparison.Ordinal))
            .UseDirectory("Snapshots");
    }
}
