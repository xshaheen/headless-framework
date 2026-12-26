// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>Pins the emitted module, which every consuming project compiles.</summary>
public sealed class GeneratedSourceSnapshotTests : TestBase
{
    [Fact]
    public Task should_emit_one_module_that_records_every_group_in_name_order()
    {
        var driver = GeneratorTestHelper.Run(
            """
            using Headless.Api;
            using Microsoft.AspNetCore.Routing;

            namespace Orders.Features;

            public sealed class ReturnEndpoints : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }

            public sealed class CheckoutEndpoints : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }
            """,
            out var diagnostics
        );

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return Verify(driver).UseDirectory("Snapshots");
    }

    [Fact]
    public Task should_emit_one_registration_for_each_request_a_class_handles()
    {
        var driver = GeneratorTestHelper.Run(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Mediator;

            namespace Orders.Features;

            public sealed record GetOrder(int Id) : IRequest<string>;

            public sealed record CancelOrder(int Id) : IRequest;

            public sealed class OrderHandler : IRequestHandler<GetOrder, string>, IRequestHandler<CancelOrder>
            {
                public ValueTask<string> Handle(GetOrder request, CancellationToken cancellationToken) => new("");

                public ValueTask Handle(CancelOrder request, CancellationToken cancellationToken) => default;
            }
            """,
            out var diagnostics
        );

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return Verify(driver).UseDirectory("Snapshots");
    }

    [Fact]
    public Task should_emit_one_registration_for_each_domain_event_a_class_handles()
    {
        var driver = GeneratorTestHelper.Run(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Domain;

            namespace Orders.Features;

            public sealed record OrderPlaced(int Id);

            public sealed class Order;

            public sealed class Projection : IDomainEventHandler<OrderPlaced>, IDomainEventHandler<EntityDeletedEventData<Order>>
            {
                public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken) => default;

                public ValueTask HandleAsync(EventContext<EntityDeletedEventData<Order>> context, CancellationToken cancellationToken) => default;
            }

            public sealed class EventLog<T> : IDomainEventHandler<T> where T : class
            {
                public ValueTask HandleAsync(EventContext<T> context, CancellationToken cancellationToken) => default;
            }
            """,
            out var diagnostics
        );

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return Verify(driver).UseDirectory("Snapshots");
    }

    /// <summary>The order in which the module registers its sections, in a project that has a class for each one.</summary>
    [Fact]
    public Task should_register_endpoints_then_jobs_then_consumers_then_request_handlers_then_domain_event_handlers()
    {
        var driver = GeneratorTestHelper.Run(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Api;
            using Headless.Domain;
            using Headless.Jobs;
            using Headless.Mediator;
            using Headless.Messaging;
            using Microsoft.AspNetCore.Routing;

            namespace Orders.Features;

            public sealed record OrderPlaced(int Id);

            public sealed class Projection : IDomainEventHandler<OrderPlaced>
            {
                public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken) => default;
            }

            public sealed record CancelOrder(int Id) : IRequest;

            public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
            {
                public ValueTask Handle(CancelOrder request, CancellationToken cancellationToken) => default;
            }

            public sealed record OrderPaid(int Id);

            [BusConsumer("orders.payment")]
            public sealed class PaymentConsumer : IConsume<OrderPaid>
            {
                public ValueTask ConsumeAsync(ConsumeContext<OrderPaid> context, CancellationToken cancellationToken) => default;
            }

            [Job("orders.close")]
            public sealed class CloseOrders : IJob
            {
                public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken) => default;
            }

            public sealed class OrderEndpoints : IEndpointGroup
            {
                public static void Map(IEndpointRouteBuilder endpoints) { }
            }
            """,
            out var diagnostics
        );

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return Verify(GeneratorTestHelper.Source(driver, "AppModule.g.cs"), extension: "cs").UseDirectory("Snapshots");
    }
}
