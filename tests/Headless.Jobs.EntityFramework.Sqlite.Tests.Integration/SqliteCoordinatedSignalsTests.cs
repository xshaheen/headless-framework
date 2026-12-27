// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCoordinatedSignalsTests(SqliteJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task unit_of_work_workflow_wait_enqueue_and_signal_work_on_sqlite()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sqlite-uow-signals",
            configureServices: static services => services.AddEntityFrameworkUnitOfWork(),
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var corr = Guid.NewGuid().ToString("N");
        var occ = $"sqlite-uow-{corr}";
        var receipt = new PaymentReceipt("sqlite-tx", 77m);

        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        var uowFactory = host.Services.GetRequiredService<IUnitOfWorkFactory>();

        // 1. Enqueue a workflow with a wait inside a SQLite unit of work and commit.
        var workflowId = Guid.Empty;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await uowFactory.RunAsync(
                db,
                async (unit, innerCt) =>
                {
                    var builder = JobWorkflow.Named("sqlite-uow-wait").Start(new SignalStepArgs(corr, "start"));
                    builder
                        .Root.Named("start")
                        .WaitFor(JobsSignalScenarios.PaymentKeyV1, occ, TimeSpan.FromMinutes(10))
                        .Named("wait")
                        .Then(new SignalStepArgs(corr, "after"))
                        .Named("after");
                    workflowId = await unit.Jobs.EnqueueAsync(builder.Build(), innerCt);
                },
                cancellationToken: ct
            );
        }

        workflowId.Should().NotBe(Guid.Empty);

        // Settle the root so the wait is armed.
        var claimedRoot = (await host.Persistence.AcquireImmediateTimeJobsAsync([workflowId], ct)).Single();
        await JobsSignalScenarios.SettleSucceededAsync(
            host.Persistence,
            claimedRoot,
            host.Services.GetRequiredService<TimeProvider>(),
            ct
        );

        var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, workflowId, ct);
        var waitId = steps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal)).Id;
        var afterId = steps.Single(s => string.Equals(s.StepName, "after", StringComparison.Ordinal)).Id;

        // 2. Rollback: unit.Jobs.SignalAsync rolls back when the outer unit aborts; wait stays Idle.
        var sentinel = new InvalidOperationException("sqlite-signal-rollback");
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var rollbackAct = async () =>
                await uowFactory.RunAsync(
                    db,
                    async (unit, innerCt) =>
                    {
                        var outcome = await unit.Jobs.SignalAsync(
                            JobsSignalScenarios.PaymentKeyV1,
                            occ,
                            receipt,
                            innerCt
                        );
                        outcome.Should().Be(JobSignalOutcome.Delivered);
                        throw sentinel;
                    },
                    cancellationToken: ct
                );
            (await rollbackAct.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(sentinel);
        }

        (await host.Persistence.GetTimeJobByIdAsync(waitId, ct))!.Status.Should().Be(JobStatus.Idle);

        // 3. Commit: unit.Jobs.SignalAsync delivers atomically on SQLite.
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await uowFactory.RunAsync(
                db,
                async (unit, innerCt) =>
                {
                    var outcome = await unit.Jobs.SignalAsync(JobsSignalScenarios.PaymentKeyV1, occ, receipt, innerCt);
                    outcome.Should().Be(JobSignalOutcome.Delivered);
                },
                cancellationToken: ct
            );
        }

        (await host.Persistence.GetTimeJobByIdAsync(waitId, ct))!.Status.Should().Be(JobStatus.Succeeded);
        (await host.Persistence.GetTimeJobByIdAsync(afterId, ct))!.ScheduledAt.Should().NotBeNull();
    }
}
