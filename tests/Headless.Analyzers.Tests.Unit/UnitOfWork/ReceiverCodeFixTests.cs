// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Analyzers.CodeFixes;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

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
    [InlineData("if (context.UnitOfWork is null) { return Result.Success; }", "context.UnitOfWork")]
    public async Task should_write_through_the_consumer_context_that_proves_the_unit(string proof, string unit)
    {
        var fixedSource = await AnalyzerHarness.FixAsync(
            $$"""
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Messaging;
            using Headless.UnitOfWork;

            public sealed record OrderPlaced(int Id);

            public sealed class Consumer(IJobScheduler jobs) : IConsume<OrderPlaced>
            {
                public async ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken ct)
                {
                    {{proof}}
                    await jobs.EnqueueAsync(new OrderPlaced(1), ct);

                    return Result.Success;
                }
            }
            """,
            AbortToken
        );

        fixedSource.Should().Contain($"await {unit}.Jobs.EnqueueAsync(new OrderPlaced(1), ct);");
    }

    [Fact]
    public async Task should_offer_no_fix_in_a_block_that_takes_no_unit()
    {
        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.UnitOfWork;
            using Microsoft.EntityFrameworkCore;

            public sealed record OrderPlaced(int Id);

            public sealed class Handler(IJobScheduler jobs, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async token => { await jobs.EnqueueAsync(new OrderPlaced(1), token); }, ct);
            }
            """;

        (await AnalyzerHarness.AnalyzeAsync(source, AbortToken)).Should().ContainSingle(x => x.Id == "HF2002");
        (await AnalyzerHarness.GetFixesAsync(source, AbortToken)).Should().BeEmpty();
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

    [Fact]
    public async Task should_preserve_verbatim_keyword_unit_identifier_when_rewriting()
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
                    factory.RunAsync(db, async (@lock, token) =>
                    {
                        await jobs.EnqueueAsync(new OrderPlaced(1), token);
                    }, cancellationToken: ct);
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);
        diagnostics.Should().ContainSingle(d => d.Id == "HF2002").Which.GetMessage().Should().Contain("@lock.Jobs");

        var fixedSource = await AnalyzerHarness.FixAsync(source, AbortToken);

        fixedSource.Should().Contain("await @lock.Jobs.EnqueueAsync(new OrderPlaced(1), token);");
        fixedSource.Split("using Headless.UnitOfWork;").Should().HaveCount(2, "the import already exists");
    }

    [Fact]
    public async Task should_respect_nullable_flow_state_for_verbatim_keyword_unit_identifier()
    {
        const string source = """
            #nullable enable
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.UnitOfWork;

            public sealed record OrderPlaced(int Id);

            public sealed class Handler(IJobScheduler jobs)
            {
                public async Task Handle(IUnitOfWork? @lock, CancellationToken ct)
                {
                    await jobs.EnqueueAsync(new OrderPlaced(1), ct);

                    if (@lock is not null)
                    {
                        await jobs.EnqueueAsync(new OrderPlaced(2), ct);
                    }
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        // Only the second call inside `if (@lock is not null)` is eligible; the nullable call must not report HF2002.
        diagnostics.Should().ContainSingle(d => d.Id == "HF2002").Which.GetMessage().Should().Contain("@lock.Jobs");
    }

    [Fact]
    public async Task should_preserve_verbatim_keyword_consumer_context_identifier_when_rewriting()
    {
        const string source = """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Messaging;
            using Headless.UnitOfWork;

            public sealed record OrderPlaced(int Id);

            public sealed class Consumer(IJobScheduler jobs) : IConsume<OrderPlaced>
            {
                public async ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> @event, CancellationToken ct)
                {
                    if (@event.UnitOfWork is null)
                    {
                        return Result.Success;
                    }

                    await jobs.EnqueueAsync(new OrderPlaced(1), ct);

                    return Result.Success;
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);
        diagnostics
            .Should()
            .ContainSingle(d => d.Id == "HF2002")
            .Which.GetMessage()
            .Should()
            .Contain("@event.UnitOfWork.Jobs");

        var fixedSource = await AnalyzerHarness.FixAsync(source, AbortToken);

        fixedSource.Should().Contain("await @event.UnitOfWork.Jobs.EnqueueAsync(new OrderPlaced(1), ct);");
    }

    [Fact]
    public async Task should_preserve_verbatim_contextual_await_unit_identifier_when_rewriting()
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
                    factory.RunAsync(db, async (@await, token) =>
                    {
                        await jobs.EnqueueAsync(new OrderPlaced(1), token);
                    }, cancellationToken: ct);
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);
        diagnostics.Should().ContainSingle(d => d.Id == "HF2002").Which.GetMessage().Should().Contain("@await.Jobs");

        var fixedSource = await AnalyzerHarness.FixAsync(source, AbortToken);

        fixedSource.Should().Contain("await @await.Jobs.EnqueueAsync(new OrderPlaced(1), token);");
        fixedSource.Split("using Headless.UnitOfWork;").Should().HaveCount(2, "the import already exists");
    }

    [Fact]
    public async Task should_respect_nullable_flow_state_for_verbatim_contextual_await_unit_identifier()
    {
        const string source = """
            #nullable enable
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.UnitOfWork;

            public sealed record OrderPlaced(int Id);

            public sealed class Handler(IJobScheduler jobs)
            {
                public async Task Handle(IUnitOfWork? @await, CancellationToken ct)
                {
                    await jobs.EnqueueAsync(new OrderPlaced(1), ct);

                    if (@await is not null)
                    {
                        await jobs.EnqueueAsync(new OrderPlaced(2), ct);
                    }
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().ContainSingle(d => d.Id == "HF2002").Which.GetMessage().Should().Contain("@await.Jobs");
    }

    [Fact]
    public async Task should_preserve_verbatim_contextual_await_consumer_context_identifier_when_rewriting()
    {
        const string source = """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.Messaging;
            using Headless.UnitOfWork;

            public sealed record OrderPlaced(int Id);

            public sealed class Consumer(IJobScheduler jobs) : IConsume<OrderPlaced>
            {
                public async ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> @await, CancellationToken ct)
                {
                    if (@await.UnitOfWork is null)
                    {
                        return Result.Success;
                    }

                    await jobs.EnqueueAsync(new OrderPlaced(1), ct);

                    return Result.Success;
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);
        diagnostics
            .Should()
            .ContainSingle(d => d.Id == "HF2002")
            .Which.GetMessage()
            .Should()
            .Contain("@await.UnitOfWork.Jobs");

        var fixedSource = await AnalyzerHarness.FixAsync(source, AbortToken);

        fixedSource.Should().Contain("await @await.UnitOfWork.Jobs.EnqueueAsync(new OrderPlaced(1), ct);");
    }

    [Fact]
    public async Task should_escape_unescaped_contextual_await_unit_property_in_code_fix_provider()
    {
        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Headless.UnitOfWork;
            using Microsoft.EntityFrameworkCore;

            public sealed record OrderPlaced(int Id);

            public sealed class Handler(IJobScheduler jobs, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (@await, token) =>
                    {
                        await jobs.EnqueueAsync(new OrderPlaced(1), token);
                    }, cancellationToken: ct);
            }
            """;

        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("Tests.Sources", LanguageNames.CSharp);
        var document = workspace.AddDocument(project.Id, "Source.cs", SourceText.From(source));
        var root = (await document.GetSyntaxRootAsync(AbortToken))!;
        var call = root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single(inv => inv.ToString().StartsWith("jobs.EnqueueAsync", StringComparison.Ordinal));

        var descriptor = new DiagnosticDescriptor(
            "HF2002",
            "title",
            "message",
            "Usage",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true
        );
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Unit", "await").Add("Receiver", "Jobs");
        var diagnostic = Diagnostic.Create(descriptor, call.GetLocation(), properties);

        var actions = new List<CodeAction>();
        var provider = new EnlistedReceiverCodeFixProvider();
        await provider.RegisterCodeFixesAsync(
            new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), AbortToken)
        );

        var action = actions.Should().ContainSingle().Which;
        action.Title.Should().Be("Call through '@await.Jobs'");

        var operations = await action.GetOperationsAsync(AbortToken);
        var changedDoc = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var fixedText = (await changedDoc.GetTextAsync(AbortToken)).ToString();

        fixedText.Should().Contain("await @await.Jobs.EnqueueAsync(new OrderPlaced(1), token);");
    }
}
