// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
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
            using Headless.Primitives;

            namespace Orders.Features;

            public sealed record GetOrder(int Id) : IRequest<Result<string>>;

            public sealed record CancelOrder(int Id) : IRequest;

            public sealed class OrderHandler : IRequestHandler<GetOrder, Result<string>>, IRequestHandler<CancelOrder>
            {
                public ValueTask<Result<string>> HandleAsync(GetOrder request, CancellationToken cancellationToken) => default;

                public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) => default;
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

    [Fact]
    public Task should_emit_validators_and_definition_providers()
    {
        var driver = GeneratorTestHelper.Run(
            """
            using FluentValidation;
            using Headless.Features;
            using Headless.Permissions;
            using Headless.Settings;

            namespace Orders.Features;

            public sealed record OrderLine(int Quantity);

            public sealed class OrderLineRules : AbstractValidator<OrderLine>;

            public sealed class StockRules(Stock stock) : AbstractValidator<OrderLine>;

            public sealed class Stock;

            public sealed class OrderPermissions : IPermissionDefinitionProvider
            {
                public void Define(IPermissionDefinitionContext context) { }
            }

            public sealed class OrderSettings : ISettingDefinitionProvider
            {
                public void Define(ISettingDefinitionContext context) { }
            }

            public sealed class OrderFeatures : IFeatureDefinitionProvider
            {
                public void Define(IFeatureDefinitionContext context) { }
            }
            """,
            out var diagnostics
        );

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return Verify(driver).UseDirectory("Snapshots");
    }

    /// <summary>The order in which the module registers its sections, in a project that has a class for each one.</summary>
    [Fact]
    public Task should_register_every_section_in_its_order()
    {
        var driver = GeneratorTestHelper.Run(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using FluentValidation;
            using Headless.Api;
            using Headless.Domain;
            using Headless.Jobs;
            using Headless.Mediator;
            using Headless.Primitives;
            using Headless.Messaging;
            using Headless.Permissions;
            using Microsoft.AspNetCore.Routing;

            namespace Orders.Features;

            public sealed record OrderPlaced(int Id);

            public sealed class Projection : IDomainEventHandler<OrderPlaced>
            {
                public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken) => default;
            }

            public sealed record CancelOrder(int Id) : IRequest;

            public sealed class Orders;

            public sealed class CancelOrderRules : AbstractValidator<CancelOrder>;

            public sealed class OrderPermissions : IPermissionDefinitionProvider
            {
                public void Define(IPermissionDefinitionContext context) { }
            }

            public static class OrderKeys
            {
                public static readonly Permission Place = new("Orders.Place");
            }

            public sealed class CancelOrderHandler(Orders orders) : IRequestHandler<CancelOrder>
            {
                public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) => default;
            }

            public sealed record OrderPaid(int Id);

            [BusConsumer("orders.payment")]
            public sealed class PaymentConsumer : IConsume<OrderPaid>
            {
                public ValueTask<Result> HandleAsync(ConsumeContext<OrderPaid> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            [Job("orders.close")]
            public sealed class CloseOrders : IJob
            {
                public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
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
