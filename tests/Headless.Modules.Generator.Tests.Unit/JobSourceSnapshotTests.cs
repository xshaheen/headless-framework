// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>
/// Golden snapshots of the complete generated registration source, one per emit branch. They exist so a change to how
/// the generator builds its output cannot silently change what it emits: any difference shows up as a snapshot diff.
/// </summary>
public sealed class JobSourceSnapshotTests
{
    [Fact]
    public Task should_emit_a_typed_invoker_for_every_job_shape()
    {
        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;
            using Microsoft.Extensions.DependencyInjection;

            namespace Demo.Shapes;

            public interface IClock;

            public sealed record InvoiceArgs(int Id);

            [Job("shapes.plain")]
            public sealed class CloseDay(IClock clock) : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            [Job("shapes.typed")]
            public sealed class SendInvoice : IJob<InvoiceArgs>
            {
                public ValueTask<Result> ExecuteAsync(JobContext<InvoiceArgs> context, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(Result.Success);
            }

            [Job("shapes.explicit")]
            internal sealed class ExplicitJob : IJob
            {
                ValueTask<Result> IJob.ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            [Job("shapes.disposable")]
            public sealed class DisposableJob : IJob, IDisposable
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);

                public void Dispose() { }
            }

            [Job("shapes.async-disposable")]
            public sealed class AsyncDisposableJob : IJob, IAsyncDisposable
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);

                public ValueTask DisposeAsync() => default;
            }
            """
        );
    }

    [Fact]
    public Task should_emit_fully_qualified_argument_type_names()
    {
        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            namespace Jobs.SourceGenerator.Tests
            {
                public sealed record Payload(int Id);

                [Job("root.payload")]
                public sealed class RootJob : IJob<Payload>
                {
                    public ValueTask<Result> ExecuteAsync(JobContext<Payload> context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(Result.Success);
                }
            }

            namespace Billing
            {
                public sealed record Payload(string Id);

                [Job("billing.run", Cron = "%Jobs:Billing:Cron")]
                public sealed class BillingJob : IJob<Payload>
                {
                    public ValueTask<Result> ExecuteAsync(JobContext<Payload> context, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(Result.Success);
                }
            }
            """
        );
    }

    [Fact]
    public Task should_emit_descriptor_metadata_and_every_attribute_knob()
    {
        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            namespace Demo.Knobs;

            [Job(
                "knobs.all",
                Cron = "*/5 * * * * *",
                TimeZone = "Africa/Cairo",
                Priority = JobPriority.LongRunning,
                MaxConcurrency = 4,
                ClusterMaxConcurrency = 6,
                ContractVersion = "v7",
                OnMissedRun = MissedRunPolicy.Skip,
                MissedRunGraceSeconds = 90,
                OnOverlap = CronOverlapPolicy.Skip
            )]
            public sealed class AllKnobs : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            [Job("knobs.defaults")]
            public sealed class Defaults : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """
        );
    }

    [Fact]
    public Task should_emit_assembly_and_class_middleware_registrations()
    {
        var reference = JobGeneratorTestHelper.EmitReference(
            "Snapshot.Producer",
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            namespace Snapshot.Producer;

            [Job("producer.run")]
            public sealed class ProducerJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """,
            out var referenceDiagnostics
        );
        referenceDiagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [assembly: JobScheduleMiddleware<Demo.Middleware.GlobalSchedule>(Priority = 5)]
            [assembly: JobExecuteMiddleware<Demo.Middleware.GlobalExecute>]
            [assembly: JobExecuteMiddleware<Demo.Middleware.GlobalExecute>(Function = "producer.run", Priority = -5)]

            namespace Demo.Middleware;

            public sealed class GlobalSchedule : IJobScheduleMiddleware
            {
                public ValueTask InvokeAsync(JobScheduleContext c, JobScheduleNext n, CancellationToken t) => n(t);
            }

            public sealed class GlobalExecute : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t);
            }

            public sealed class LocalExecute : IJobExecuteMiddleware
            {
                public ValueTask<Result> InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t);
            }

            [Job("middleware.local")]
            [JobExecuteMiddleware<LocalExecute>(Priority = 1)]
            public sealed class MiddlewareJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """,
            reference
        );
    }

    [Fact]
    public Task should_emit_global_namespace_jobs()
    {
        return _VerifyGenerated(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            [Job("global.run")]
            public sealed class GlobalJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }
            """
        );
    }

    [Fact]
    public void should_emit_no_module_when_no_job_or_middleware_is_declared()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            namespace Demo.Empty;

            public sealed class NotAJob
            {
                public void Run() { }
            }
            """,
            out var diagnostics
        );

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
    }

    [Fact]
    public void should_emit_a_module_the_host_adds_and_no_module_initializer()
    {
        var driver = JobGeneratorTestHelper.Run(
            """
            using Headless.Primitives;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            namespace Demo;

            [Job("module.run")]
            public sealed class ModuleJob : IJob
            {
                public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            public static class Host
            {
                public static void Configure(Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
                    Headless.Hosting.SetupModules.AddModule<global::Jobs.SourceGenerator.Tests.AppModule>(services);
            }
            """,
            out var diagnostics
        );

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var generated = JobGeneratorTestHelper.JobsSource(driver);
        generated.Should().Contain("partial class AppModule : global::Headless.Jobs.IJobsModule");
        generated
            .Should()
            .Contain(
                "static void global::Headless.Jobs.IJobsModule.Register(global::Headless.Jobs.JobsCatalogBuilder catalog)"
            );
        generated.Should().NotContain("ModuleInitializer");
    }

    private static Task _VerifyGenerated(string source, params MetadataReference[] references)
    {
        var driver = JobGeneratorTestHelper.Run(source, out var diagnostics, references);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return Verify(driver).UseDirectory("Snapshots");
    }
}
