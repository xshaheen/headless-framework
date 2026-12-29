// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract partial class JobsKeyedSchedulingConformanceTests<TFixture>
{
    [Fact]
    public virtual async Task ordinary_write_transactions_persist_their_changes()
    {
        await using var host = await _CreateRetryHostAsync(new JobsCommandInterceptor());
        var job = JobsKeyedSchedulingScenarios.Candidate();
        var definition = _OrdinaryRetryDefinition();
        await using (
            var context = await host.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(AbortToken)
        )
        {
            context.AddRange(job, definition);
            await context.SaveChangesAsync(AbortToken);
        }

        job.Request = [4, 5];
        (await host.Persistence.UpdateTimeJobsAsync([job], AbortToken)).Should().Be(1);
        (await host.Persistence.GetTimeJobByIdAsync(job.Id, AbortToken))!.Request.Should().Equal(4, 5);
        var occurrence = _OrdinaryRetryOccurrence(definition);
        (await host.Persistence.InsertCronJobOccurrencesAsync([occurrence], AbortToken)).Should().Be(1);
        (await host.Persistence.GetCronJobOccurrenceRequestAsync(occurrence.Id, AbortToken)).Should().Equal(6, 7);
        occurrence.Function.Should().Be(definition.Function);
        occurrence.Request.Should().Equal(6, 7);
        occurrence.CronJob.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task ordinary_write_replays_whole_after_a_transient_fault(bool cron)
    {
        var fault = new JobsTransientFaultAfterWrite();
        await using var host = await _CreateRetryHostAsync(fault);
        var (job, occurrence) = await _SeedOrdinaryRetryAsync(host);
        var newChild = _RetryCandidate();
        newChild.Id = Guid.Empty;
        newChild.Request = [4, 5];
        newChild.Description = "edited-value";
        newChild.TenantId = "original-tenant";
        newChild.CorrelationId = "original-correlation";
        newChild.CausationId = "original-cause";
        job.Children.Add(newChild);
        var store = _RetryStore(host);
        fault.Armed = true;

        var affected = cron
            ? await store.InsertCronJobOccurrencesAsync([occurrence], AbortToken)
            : await store.UpdateTimeJobsAsync([job], AbortToken);

        affected.Should().Be(cron ? 1 : 3);
        fault.Failures.Should().Be(1);
        fault.Attempts.Should().Be(2);
        await using var context = await _CreateRetryContextAsync(host);
        if (cron)
        {
            var stored = await context.Set<CronJobOccurrenceEntity>().SingleAsync(AbortToken);
            stored.Request.Should().Equal(6, 7);
            stored.ScheduledAt.Should().Be(occurrence.ScheduledAt);
            occurrence.Request.Should().Equal(6, 7);
        }
        else
        {
            var rows = await context.Set<TimeJobEntity>().ToListAsync(AbortToken);
            rows.Should().HaveCount(3);
            foreach (var row in rows)
            {
                row.Request.Should().Equal(4, 5);
                row.RetryDelays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
                row.Description.Should().Be("edited-value");
                row.TenantId.Should().Be("original-tenant");
                row.CorrelationId.Should().Be("original-correlation");
                row.CausationId.Should().Be("original-cause");
            }

            rows.Where(row => row.Id != job.Id).Should().OnlyContain(row => row.ParentId == job.Id);
            job.Children.Should().AllSatisfy(row => row.Request.Should().Equal(4, 5));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public virtual async Task ordinary_write_commit_fault_is_not_replayed(bool cron, bool afterCommit)
    {
        var fault = new JobsCommitFault(afterCommit);
        await using var host = await _CreateRetryHostAsync(fault);
        var (job, occurrence) = await _SeedOrdinaryRetryAsync(host);
        var store = _RetryStore(host);
        await Fixture.ArmCommitFaultAsync(fault, AbortToken);
        Func<Task<int>> execute = cron
            ? () => store.InsertCronJobOccurrencesAsync([occurrence], AbortToken)
            : () => store.UpdateTimeJobsAsync([job], AbortToken);

        await execute.Should().ThrowAsync<DbException>();
        (await Fixture.DisarmCommitFaultAsync(fault, AbortToken)).Should().Be(1);
        await using var context = await _CreateRetryContextAsync(host);
        if (cron)
        {
            (await context.Set<CronJobOccurrenceEntity>().CountAsync(AbortToken)).Should().Be(afterCommit ? 1 : 0);
            occurrence.Request.Should().BeNull();
            occurrence.CronJob.Should().NotBeNull();
        }
        else
        {
            var rows = await context.Set<TimeJobEntity>().ToListAsync(AbortToken);
            rows.Should().HaveCount(2);
            foreach (var row in rows)
            {
                row.Request.Should().Equal(afterCommit ? [4, 5] : [1, 2, 3]);
                row.Description.Should().Be(afterCommit ? "edited-value" : "consumer-value");
            }
        }
    }

    private static async Task<(TimeJobEntity Job, CronJobOccurrenceEntity Occurrence)> _SeedOrdinaryRetryAsync(
        StartedJobsHost host
    )
    {
        var job = _RetryCandidate();
        var child = _RetryCandidate();
        job.Children.Add(child);
        var definition = _OrdinaryRetryDefinition();
        foreach (var row in new[] { job, child })
        {
            row.TenantId = "original-tenant";
            row.CorrelationId = "original-correlation";
            row.CausationId = "original-cause";
        }

        await _SeedRetryRowsAsync(host, job, definition);
        foreach (var row in new[] { job, child })
        {
            row.Request = [4, 5];
            row.Description = "edited-value";
            row.TenantId = "replacement-tenant";
            row.CorrelationId = "replacement-correlation";
            row.CausationId = "replacement-cause";
        }

        return (job, _OrdinaryRetryOccurrence(definition));
    }

    private static CronJobEntity _OrdinaryRetryDefinition() =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "ordinary-cron",
            Expression = "0 * * * * *",
            Request = [6, 7],
        };

    private static CronJobOccurrenceEntity _OrdinaryRetryOccurrence(CronJobEntity definition) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = definition.Id,
            CronJob = definition,
            ScheduledAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
}
