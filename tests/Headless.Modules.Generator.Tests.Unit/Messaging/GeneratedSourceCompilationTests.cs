// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests.Messaging;

/// <summary>
/// Declarations the generator must turn into code that compiles, and declarations the language itself must reject
/// before the generator is involved.
/// </summary>
public sealed class GeneratedSourceCompilationTests : TestBase
{
    [Fact]
    public void should_not_compile_every_instance_delivery_on_the_queue_lane()
    {
        // given
        const string source = """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Messaging;

            namespace Billing;

            public sealed record IssueInvoiceCommand(string OrderId);

            [QueueConsumer("billing.issue-invoice", EveryInstance = true)]
            public sealed class IssueInvoice : IConsume<IssueInvoiceCommand>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<IssueInvoiceCommand> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """;

        // when
        GeneratorTestHelper.Run(source, out var diagnostics);

        // then
        // The compiler reports a named argument that names no member of the attribute as CS0246 on that name.
        var error = diagnostics
            .Should()
            .ContainSingle(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Which;
        error.Id.Should().Be("CS0246");
        error.GetMessage(CultureInfo.InvariantCulture).Should().Contain("EveryInstance");
    }

    [Fact]
    public void should_compile_when_a_namespace_segment_matches_the_assembly_name_suffix()
    {
        // Generated code lives in `namespace Messaging.SourceGenerator.Tests`, where an unqualified `Tests.X` would bind
        // to that namespace instead of the top-level `Tests`.
        const string source = """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Messaging;

            namespace Tests;

            public sealed record Payload(int Id);

            [QueueConsumer("tests.payload")]
            public sealed class PayloadConsumer : IConsume<Payload>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<Payload> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """;

        GeneratorTestHelper.Run(source, out var diagnostics);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("Orders-Api", "Orders_Api.AppModule")]
    [InlineData("2024.Billing", "_2024.Billing.AppModule")]
    [InlineData("Orders.class", "Orders.class.AppModule")]
    public void should_compile_when_the_assembly_name_is_not_a_valid_namespace(string assemblyName, string moduleName)
    {
        // given
        const string source = """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Messaging;

            namespace Orders;

            public sealed record Payload(int Id);

            [QueueConsumer("orders.payload")]
            public sealed class PayloadConsumer : IConsume<Payload>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<Payload> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """;

        // when
        GeneratorTestHelper.Run(assemblyName, source, [], out var diagnostics, out var compilation);

        // then
        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        compilation.GetTypeByMetadataName(moduleName).Should().NotBeNull();
    }

    [Fact]
    public void should_compile_the_failure_policy_factory_of_every_competing_consumer()
    {
        const string source = """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Messaging;
            using Headless.Reliability;

            namespace Billing;

            public sealed record ChargeCard(string OrderId);
            public sealed record CardCharged(string OrderId);

            internal sealed class PaymentsPolicy : FailurePolicy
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
            """;

        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);
        GeneratorTestHelper
            .Source(driver)
            .Should()
            .Contain("failurePolicy: static () => new global::Billing.PaymentsPolicy()");
    }

    [Fact]
    public void should_emit_a_module_the_host_adds_and_no_module_initializer()
    {
        const string source = """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Hosting;
            using Headless.Messaging;
            using Microsoft.Extensions.DependencyInjection;

            namespace Demo;

            public sealed record Payload(int Id);

            [BusConsumer("demo.payload")]
            public sealed class PayloadConsumer : IConsume<Payload>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<Payload> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            public static class Module
            {
                public static void Configure(IServiceCollection services) =>
                    services.AddModule<global::Messaging.SourceGenerator.Tests.AppModule>();

                public static void Contribute(MessagingContributionBuilder messaging) =>
                    messaging.AddModule<global::Messaging.SourceGenerator.Tests.AppModule>();
            }
            """;

        var driver = GeneratorTestHelper.Run(source, out var diagnostics);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var generated = GeneratorTestHelper.Source(driver);
        generated
            .Should()
            .Contain("partial class AppModule : global::Headless.Messaging.IMessagingModule")
            .And.NotContain("ModuleInitializer");
    }

    /// <summary>
    /// A library that declares consumers references only the contracts package, so every type the generated code calls,
    /// and every type the generator finds by name, must be there.
    /// </summary>
    [Fact]
    public void should_compile_every_consumer_shape_against_only_the_contracts_package()
    {
        // given
        const string source = """
            using Headless.Primitives;
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Hosting;
            using Headless.Messaging;
            using Headless.Reliability;
            using Microsoft.Extensions.DependencyInjection;

            namespace Billing;

            public sealed record InvoiceIssued(string Number);
            public sealed record InvoicePaid(string Number);
            public sealed record IssueInvoiceCommand(string OrderId);
            public sealed record GetTotal(string Number);
            public sealed record Total(decimal Amount);
            public sealed record LineAdded(string Sku);

            public sealed class BillingPolicy : FailurePolicy
            {
                protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(retries: 2);
            }

            [BusConsumer("billing.cache", EveryInstance = true)]
            public sealed class CacheEviction : IConsume<InvoiceIssued>, IOnSubscriptionEstablished
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);

                public ValueTask OnSubscriptionEstablishedAsync(SubscriptionEstablishedContext context, CancellationToken cancellationToken) => default;
            }

            [BusConsumer("billing.ledger", FailurePolicy = typeof(BillingPolicy))]
            public sealed class Ledger : IConsume<InvoiceIssued>, IConsume<InvoicePaid>, IConsumerLifecycle, IAsyncDisposable
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);

                public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoicePaid> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);

                public ValueTask OnStartingAsync(CancellationToken cancellationToken) => default;

                public ValueTask OnStoppingAsync(CancellationToken cancellationToken) => default;

                public ValueTask DisposeAsync() => default;
            }

            [QueueConsumer("billing.issue-invoice")]
            public sealed class IssueInvoice(TimeProvider clock) : IConsume<IssueInvoiceCommand>, IDisposable
            {
                public ValueTask<Result> ConsumeAsync(ConsumeContext<IssueInvoiceCommand> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);

                public void Dispose() => _ = clock;
            }

            [QueueConsumer("billing.total")]
            public sealed class TotalResponder : IRespond<GetTotal, Total>
            {
                public ValueTask<Result<Total>> RespondAsync(ConsumeContext<GetTotal> context, CancellationToken cancellationToken) => new(new Total(1m));
            }

            [QueueConsumer("billing.lines")]
            public sealed class Lines : IConsumeBatch<LineAdded>
            {
                public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<LineAdded> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            public static class Host
            {
                public static void Configure(IServiceCollection services) => services.AddModule<global::Billing.Module.AppModule>();
            }
            """;
        var compilation = Tests.GeneratorTestHelper.DeclareModule(
            GeneratorCompilation.Create(
                "Billing.Module",
                [("Billing.cs", source)],
                GeneratorTestHelper.ContractsOnlyReferences()
            )
        );

        // when
        var driver = Tests.GeneratorTestHelper.Run(compilation, out var output);

        // then
        output
            .GetDiagnostics(AbortToken)
            .Should()
            .NotContain(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning);
        GeneratorTestHelper.GeneratorDiagnostics(driver).Should().BeEmpty();
        GeneratorTestHelper
            .RegistrationLines(GeneratorTestHelper.Source(driver))
            .Select(line => line[..line.IndexOf('<', StringComparison.Ordinal)])
            .Should()
            .BeEquivalentTo(
                "catalog.AddBusConsumer",
                "catalog.AddBusConsumer",
                "catalog.AddBusConsumer",
                "catalog.AddQueueConsumer",
                "catalog.AddQueueResponder",
                "catalog.AddQueueBatchConsumer"
            );
    }
}
