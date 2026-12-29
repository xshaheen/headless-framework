// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests.UnitOfWork;

/// <summary>How the fix rewrites a one-to-one call onto the unit, whatever the receiver.</summary>
public sealed class ReceiverCodeFixTests : TestBase
{
    [Fact]
    public async Task should_rewrite_the_call_onto_the_unit_and_add_the_namespace_import()
    {
        var fixedSource = await AnalyzerHarness.FixAsync(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Messaging;
            using Microsoft.EntityFrameworkCore;

            public sealed record OrderPlaced(int Id);

            public sealed class Handler(IJobScheduler jobs, Headless.UnitOfWork.IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    Headless.UnitOfWork.UnitOfWorkFactoryEntityFrameworkExtensions.RunAsync(factory, db, async (unit, token) =>
                    {
                        await jobs.EnqueueAsync(new OrderPlaced(1), token);
                    }, cancellationToken: ct);
            }
            """,
            AbortToken
        );

        fixedSource.Should().Contain("await unit.Jobs.EnqueueAsync(new OrderPlaced(1), token);");
        fixedSource.Should().Contain("using Headless.UnitOfWork;");
    }

    [Fact]
    public async Task should_not_add_an_import_the_file_already_has()
    {
        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Messaging;
            using Headless.UnitOfWork;
            using Microsoft.EntityFrameworkCore;

            public sealed record OrderPlaced(int Id);

            public sealed class Handler(IJobScheduler jobs, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        // Enqueue after the order row is written.
                        await jobs.EnqueueAsync(request: new OrderPlaced(1), cancellationToken: token);
                    }, cancellationToken: ct);
            }
            """;

        var fixedSource = await AnalyzerHarness.FixAsync(source, AbortToken);

        fixedSource
            .Should()
            .Be(source.Replace("await jobs.EnqueueAsync(", "await unit.Jobs.EnqueueAsync(", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(
        "await context.GetRequiredUnitOfWork().Jobs.EnqueueAsync(new OrderPlaced(2), ct);",
        "context.GetRequiredUnitOfWork()"
    )]
    [InlineData("if (context.UnitOfWork is null) { return; }", "context.UnitOfWork")]
    public async Task should_write_through_the_consumer_context_that_proves_the_unit(string proof, string unit)
    {
        var fixedSource = await AnalyzerHarness.FixAsync(
            $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Messaging;
            using Headless.UnitOfWork;

            public sealed record OrderPlaced(int Id);

            public sealed class Consumer(IJobScheduler jobs) : IConsume<OrderPlaced>
            {
                public async ValueTask ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken ct)
                {
                    {{proof}}
                    await jobs.EnqueueAsync(new OrderPlaced(1), ct);
                }
            }
            """,
            AbortToken
        );

        fixedSource.Should().Contain($"await {unit}.Jobs.EnqueueAsync(new OrderPlaced(1), ct);");
    }

    [Fact]
    public async Task should_offer_no_fix_for_a_conditional_call()
    {
        var fixes = await AnalyzerHarness.GetFixesAsync(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.UnitOfWork;
            using Microsoft.EntityFrameworkCore;

            public sealed record OrderPlaced(int Id);

            public sealed class Handler(IJobScheduler jobs, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) => { _ = jobs?.EnqueueAsync(new OrderPlaced(1), token); }, cancellationToken: ct);
            }
            """,
            AbortToken
        );

        fixes.Should().BeEmpty();
    }

    [Fact]
    public async Task should_fix_all_calls_in_a_document_and_import_the_namespace_once()
    {
        var fixedSource = await AnalyzerHarness.FixAllAsync(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Messaging;
            using Microsoft.EntityFrameworkCore;

            public sealed record OrderPlaced(int Id);

            public sealed class Handler(IJobScheduler jobs, Headless.UnitOfWork.IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    Headless.UnitOfWork.UnitOfWorkFactoryEntityFrameworkExtensions.RunAsync(factory, db, async (unit, token) =>
                    {
                        await jobs.EnqueueAsync(new OrderPlaced(1), token);
                        await jobs.EnqueueAsync(await jobs.EnqueueAsync(new OrderPlaced(2), token), token);
                    }, cancellationToken: ct);
            }
            """,
            AbortToken
        );

        fixedSource.Should().Contain("await unit.Jobs.EnqueueAsync(new OrderPlaced(1), token);");
        fixedSource
            .Should()
            .Contain("await unit.Jobs.EnqueueAsync(await unit.Jobs.EnqueueAsync(new OrderPlaced(2), token), token);");
        fixedSource.Split("using Headless.UnitOfWork;").Should().HaveCount(2, "the import is added exactly once");
    }
}
