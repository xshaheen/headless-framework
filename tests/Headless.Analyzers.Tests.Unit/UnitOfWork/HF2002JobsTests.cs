// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests.UnitOfWork;

/// <summary>HF2002: scheduling a job through an injected scheduler or manager while a unit of work is in scope.</summary>
public sealed class HF2002JobsTests : TestBase
{
    private const string _Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Headless.UnitOfWork;
        using Microsoft.EntityFrameworkCore;

        public sealed record ReindexOrder(int Id);

        """;

    [Fact]
    public async Task should_report_scheduler_calls_and_fix_them_onto_the_unit_jobs()
    {
        const string body = """
            public sealed class Handler(IJobScheduler scheduler, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        await scheduler.EnqueueAsync(new ReindexOrder(1), token);
                    }, cancellationToken: ct);
            }
            """;

        var diagnostics = await _AnalyzeAsync(body);

        _ShouldReport(diagnostics, "unit.Jobs");
        (await AnalyzerHarness.FixAsync(_Prelude + body, AbortToken))
            .Should()
            .Contain("await unit.Jobs.EnqueueAsync(new ReindexOrder(1), token);");
    }

    [Fact]
    public async Task should_report_a_recurring_workflow_schedule_and_fix_it_onto_the_unit_jobs()
    {
        const string body = """
            public sealed class Handler(IJobScheduler scheduler, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, JobWorkflow workflow, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        await scheduler.ScheduleRecurringAsync(workflow, "0 2 * * *", token);
                    }, cancellationToken: ct);
            }
            """;

        var diagnostics = await _AnalyzeAsync(body);

        _ShouldReport(diagnostics, "unit.Jobs");
        (await AnalyzerHarness.FixAsync(_Prelude + body, AbortToken))
            .Should()
            .Contain("await unit.Jobs.ScheduleRecurringAsync(workflow, \"0 2 * * *\", token);");
    }

    [Fact]
    public async Task should_report_signal_async_and_fix_it_onto_the_unit_jobs()
    {
        const string body = """
            public sealed class Handler(IJobScheduler scheduler, IUnitOfWorkFactory factory)
            {
                private static readonly JobSignalKey<ReindexOrder> _Key = new("orders.reindexed", "v1");

                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        await scheduler.SignalAsync(_Key, "order-1", new ReindexOrder(1), token);
                    }, cancellationToken: ct);
            }
            """;

        var diagnostics = await _AnalyzeAsync(body);

        _ShouldReport(diagnostics, "unit.Jobs");
        (await AnalyzerHarness.FixAsync(_Prelude + body, AbortToken))
            .Should()
            .Contain("await unit.Jobs.SignalAsync(_Key, \"order-1\", new ReindexOrder(1), token);");
    }

    [Fact]
    public async Task should_report_signal_async_options_overload_and_fix_it_onto_the_unit_jobs()
    {
        const string body = """
            public sealed class Handler(IJobScheduler scheduler, IUnitOfWorkFactory factory)
            {
                private static readonly JobSignalKey<ReindexOrder> _Key = new("orders.reindexed", "v1");

                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        await scheduler.SignalAsync(
                            _Key,
                            "order-1",
                            new ReindexOrder(1),
                            new JobSignalOptions { TenantId = "tenant-a" },
                            token
                        );
                    }, cancellationToken: ct);
            }
            """;

        var diagnostics = await _AnalyzeAsync(body);

        _ShouldReport(diagnostics, "unit.Jobs");
        (await AnalyzerHarness.FixAsync(_Prelude + body, AbortToken)).Should().Contain("await unit.Jobs.SignalAsync(");
    }

    [Fact]
    public async Task should_fix_a_scheduler_builder_overload()
    {
        const string body = """
            public sealed class Handler(IJobScheduler scheduler, IUnitOfWorkFactory factory)
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        await scheduler.ScheduleAfterAsync(new ReindexOrder(1), TimeSpan.FromMinutes(5), options => { }, token);
                    }, cancellationToken: ct);
            }
            """;

        (await AnalyzerHarness.FixAsync(_Prelude + body, AbortToken))
            .Should()
            .Contain(
                "await unit.Jobs.ScheduleAfterAsync(new ReindexOrder(1), TimeSpan.FromMinutes(5), options => { }, token);"
            );
    }

    [Fact]
    public async Task should_report_manager_calls_and_fix_them_onto_the_unit_managers()
    {
        const string body = """
            public sealed class Handler(
                ITimeJobManager timeJobs,
                ICronJobManager cronJobs,
                IUnitOfWorkFactory factory
            )
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        await timeJobs.AddAsync(new TimeJobEntity(), token);
                        await cronJobs.AddAsync(new CronJobEntity(), token);
                    }, cancellationToken: ct);
            }
            """;

        var diagnostics = await _AnalyzeAsync(body);

        diagnostics.Should().HaveCount(2);
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("'unit.TimeJobs'");
        diagnostics[1].GetMessage(CultureInfo.InvariantCulture).Should().Contain("'unit.CronJobs'");

        var fixedSource = await AnalyzerHarness.FixAllAsync(_Prelude + body, AbortToken);

        fixedSource.Should().Contain("await unit.TimeJobs.AddAsync(new TimeJobEntity(), token);");
        fixedSource.Should().Contain("await unit.CronJobs.AddAsync(new CronJobEntity(), token);");
    }

    [Fact]
    public async Task should_not_report_calls_through_the_unit_jobs_accessors()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IUnitOfWorkFactory factory)
            {
                private static readonly JobSignalKey<ReindexOrder> _Key = new("orders.reindexed", "v1");

                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        await unit.Jobs.EnqueueAsync(new ReindexOrder(1), token);
                        await unit.Jobs.SignalAsync(_Key, "order-1", new ReindexOrder(1), token);
                        await unit.Jobs.SignalAsync(
                            _Key,
                            "order-2",
                            new ReindexOrder(2),
                            new JobSignalOptions { TenantId = "tenant-a" },
                            token
                        );
                        await unit.TimeJobs.AddAsync(new TimeJobEntity(), token);
                        await unit.CronJobs.AddAsync(new CronJobEntity(), token);

                        var jobs = unit.Jobs;
                        await jobs.EnqueueAsync(new ReindexOrder(2), token);

                        await (unit.Jobs?.EnqueueAsync(new ReindexOrder(4), token) ?? Task.FromResult(Guid.Empty));
                    }, cancellationToken: ct);

                public async Task Guarded(DbContext db)
                {
                    var unit = db.UnitOfWork();
                    await (unit?.Jobs.EnqueueAsync(new ReindexOrder(3)) ?? Task.FromResult(Guid.Empty));
                }
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_a_unit_receiver_passed_to_a_method()
    {
        // The unit's receiver has its own type, so the analyzer needs no trace back to the accessor.
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler
            {
                public Task Handle(IUnitOfWork unit, UnitOfWorkJobs jobs, UnitOfWorkTimeJobs timeJobs) =>
                    Task.WhenAll(jobs.EnqueueAsync(new ReindexOrder(1)), timeJobs.AddAsync(new TimeJobEntity()));
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_without_a_unit_in_scope()
    {
        var diagnostics = await _AnalyzeAsync(
            """
            public sealed class Handler(IJobScheduler scheduler)
            {
                public Task Handle(CancellationToken ct) => scheduler.EnqueueAsync(new ReindexOrder(1), ct);
            }
            """
        );

        diagnostics.Should().BeEmpty();
    }

    private static Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string body) =>
        AnalyzerHarness.AnalyzeAsync(_Prelude + body, AbortToken);

    private static void _ShouldReport(ImmutableArray<Diagnostic> diagnostics, string receiver)
    {
        diagnostics.Should().ContainSingle();
        diagnostics[0].Id.Should().Be("HF2002");
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain($"'{receiver}'");
    }
}
