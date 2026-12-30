// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests.UnitOfWork;

/// <summary>HF2008: a job operation that always commits on its own, called while a unit of work is in scope.</summary>
public sealed class HF2008JobsWithoutTwinTests : TestBase
{
    private const string _Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Jobs;
        using Headless.UnitOfWork;
        using Microsoft.EntityFrameworkCore;

        """;

    [Theory]
    [InlineData("scheduler", "CancelAsync", "id")]
    [InlineData("scheduler", "CancelWorkflowAsync", "id")]
    [InlineData("scheduler", "ResumeCompensationAsync", "id, repair")]
    [InlineData("scheduler", "SkipCompensationAsync", "id, id, repair")]
    [InlineData("scheduler", "ResolveWorkflowAsync", "id, repair")]
    [InlineData("scheduler", "RetryWorkflowAsync", "id, repair")]
    [InlineData("scheduler", "UpsertSchedulePolicyAsync", "\"office-hours\", policy => { }")]
    [InlineData("scheduler", "DeleteSchedulePolicyAsync", "\"office-hours\"")]
    [InlineData("scheduler", "PauseCronAsync", "id")]
    [InlineData("scheduler", "ResumeCronAsync", "id")]
    [InlineData("scheduler", "RequeueAsync", "id")]
    [InlineData("scheduler", "RequeueOccurrenceAsync", "id")]
    [InlineData("timeJobs", "UpdateAsync", "new TimeJobEntity()")]
    [InlineData("timeJobs", "DeleteAsync", "id")]
    [InlineData("timeJobs", "UpdateBatchAsync", "[]")]
    [InlineData("timeJobs", "DeleteBatchAsync", "[]")]
    [InlineData("cronJobs", "UpdateAsync", "new CronJobEntity()")]
    [InlineData("cronJobs", "DeleteAsync", "id")]
    [InlineData("cronJobs", "UpdateBatchAsync", "[]")]
    [InlineData("cronJobs", "DeleteBatchAsync", "[]")]
    public async Task should_report_a_job_operation_and_ask_to_move_it_without_a_fix(
        string receiver,
        string member,
        string arguments
    )
    {
        var source = _Handler($"await {receiver}.{member}({arguments}, token);");

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().ContainSingle();
        diagnostics[0].Id.Should().Be("HF2008");
        diagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Be(
                $"'{member}' has no transactional form and commits on its own while unit of work 'unit' is in scope; "
                    + "move the call after the unit's block"
            );
        (await AnalyzerHarness.GetFixesAsync(source, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_after_the_block_in_a_commit_callback_or_for_a_read()
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(
            _Prelude
                + """
                public sealed class Handler(IJobScheduler scheduler, IUnitOfWorkFactory factory)
                {
                    public async Task Handle(DbContext db, Guid id, CancellationToken ct)
                    {
                        await factory.RunAsync(db, async (unit, token) =>
                        {
                            unit.OnCompleted(async () => await scheduler.CancelAsync(id, CancellationToken.None));
                            _ = await scheduler.GetWorkflowAsync(id, token);
                        }, cancellationToken: ct);

                        await scheduler.CancelAsync(id, ct);
                    }
                }
                """,
            AbortToken
        );

        diagnostics.Should().BeEmpty();
    }

    private static string _Handler(string statement) =>
        _Prelude
        + $$"""
            public sealed class Handler(
                IJobScheduler scheduler,
                ITimeJobManager timeJobs,
                ICronJobManager cronJobs,
                IUnitOfWorkFactory factory
            )
            {
                public Task Handle(DbContext db, Guid id, JobWorkflowRepair repair, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        {{statement}}
                    }, cancellationToken: ct);
            }
            """;
}
