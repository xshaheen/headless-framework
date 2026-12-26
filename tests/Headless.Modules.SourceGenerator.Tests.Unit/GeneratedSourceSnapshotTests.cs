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
}
