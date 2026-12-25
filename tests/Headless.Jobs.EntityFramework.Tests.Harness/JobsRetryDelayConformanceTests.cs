// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Retry delays keep their exact value in every table that stores them, and a run waits them.</summary>
public abstract class JobsRetryDelayConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual async Task retry_delays_read_back_as_stored_in_every_table()
    {
        TimeSpan[]?[] cases =
        [
            null,
            [],
            [TimeSpan.Zero, TimeSpan.FromMilliseconds(250), TimeSpan.FromMicroseconds(1), TimeSpan.FromHours(36)],
        ];

        await using var host = await fixture.StartHostAsync("node-a", start: false, cancellationToken: AbortToken);

        foreach (var delays in cases)
        {
            var ids = await _AddRowsAsync(host.Services, delays);

            foreach (var stored in await _ReadDelaysAsync(host.Services, ids))
            {
                stored.Should().Equal(delays);
            }
        }
    }

    [Fact]
    public virtual async Task a_run_waits_a_sub_second_delay_in_process_and_a_longer_one_in_the_store()
    {
        await using var host = await fixture.StartHostAsync(
            "node-a",
            configureJobs: jobs => jobs.AddModule<AlwaysFailingJobsModule>(),
            runBackgroundServices: true,
            cancellationToken: AbortToken
        );

        await JobsRetryDelayScenarios.RunWaitsItsDelaysAsync(host.Services, AbortToken);
    }

    private async Task<RowIds> _AddRowsAsync(IServiceProvider services, TimeSpan[]? delays)
    {
        var ids = new RowIds(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var now = new DateTimeOffset(FixedInstants.LongPastUtc, TimeSpan.Zero);

        await using var db = await _CreateContextAsync(services);
        db.Add(
            new TimeJobEntity
            {
                Id = ids.TimeJob,
                Function = AlwaysFailingJobsModule.FunctionName,
                ExecutionTime = FixedInstants.LongPastUtc,
                RetryDelays = delays,
                CreatedAt = now,
                UpdatedAt = now,
            }
        );
        db.Add(
            new CronJobEntity
            {
                Id = ids.CronJob,
                Function = AlwaysFailingJobsModule.FunctionName,
                Expression = "0 0 0 * * *",
                RetryDelays = delays,
                CreatedAt = now,
                UpdatedAt = now,
            }
        );
        db.Add(
            new JobCompensationDescriptorEntity
            {
                Id = ids.Descriptor,
                WorkflowId = ids.TimeJob,
                StepId = ids.TimeJob,
                Ordinal = 1,
                OperationKey = "static:1",
                RequestDigest = new string('0', 64),
                IsStatic = true,
                Function = AlwaysFailingJobsModule.FunctionName,
                RetryDelays = delays,
                State = JobCompensationDescriptorState.Pending,
                CreatedAt = now,
            }
        );
        await db.SaveChangesAsync(AbortToken);

        return ids;
    }

    private async Task<TimeSpan[]?[]> _ReadDelaysAsync(IServiceProvider services, RowIds ids)
    {
        await using var db = await _CreateContextAsync(services);

        return
        [
            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == ids.TimeJob)
                .Select(x => x.RetryDelays)
                .SingleAsync(AbortToken),
            await db.Set<CronJobEntity>()
                .Where(x => x.Id == ids.CronJob)
                .Select(x => x.RetryDelays)
                .SingleAsync(AbortToken),
            await db.Set<JobCompensationDescriptorEntity>()
                .Where(x => x.Id == ids.Descriptor)
                .Select(x => x.RetryDelays)
                .SingleAsync(AbortToken),
        ];
    }

    private Task<JobsDbContext> _CreateContextAsync(IServiceProvider services) =>
        services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(AbortToken);

    private sealed record RowIds(Guid TimeJob, Guid CronJob, Guid Descriptor);
}
