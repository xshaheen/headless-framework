// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Retry delays keep their exact value in every table that stores them, a run waits them, and the statement an
/// upgrading application runs carries over the whole seconds the previous release stored.
/// </summary>
public abstract class JobsRetryDelayConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    /// <summary>
    /// The statement the release notes give for this database: it fills one table's <c>RetryDelays</c> from the
    /// <c>RetryIntervals</c> the previous release stored.
    /// </summary>
    protected abstract string CopyStatement(string schema, string table);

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
    public virtual async Task copy_statement_keeps_the_delays_of_the_previous_release_in_every_table()
    {
        int[]?[] cases = [null, [], [0, 5, 30, 3_600], [-5, 10], [129_600, 2_592_000, int.MaxValue]];

        await using var host = await fixture.StartHostAsync("node-a", start: false, cancellationToken: AbortToken);
        await using var previous = new PreviousReleaseContext(fixture);
        var rows = new List<(RowIds Ids, int[]? Seconds)>();

        foreach (var entity in previous.Model.GetEntityTypes())
        {
            // The column type EF gives an int array on this database, which is what the previous release created.
            var type = entity.FindProperty(nameof(PreviousRow.RetryIntervals))!.GetColumnType();
            await fixture.ExecuteSqlAsync(
                $"ALTER TABLE {fixture.QualifyTable(entity.GetSchema()!, entity.GetTableName()!)} ADD \"RetryIntervals\" {type} NULL;",
                AbortToken
            );
        }

        foreach (var seconds in cases)
        {
            var ids = await _AddRowsAsync(host.Services, delays: null);
            rows.Add((ids, seconds));
            previous.Attach(new PreviousTimeJob { Id = ids.TimeJob }).Entity.RetryIntervals = seconds;
            previous.Attach(new PreviousCronJob { Id = ids.CronJob }).Entity.RetryIntervals = seconds;
            previous.Attach(new PreviousDescriptor { Id = ids.Descriptor }).Entity.RetryIntervals = seconds;
        }

        await previous.SaveChangesAsync(AbortToken);

        foreach (var entity in previous.Model.GetEntityTypes())
        {
            await fixture.ExecuteSqlAsync(CopyStatement(entity.GetSchema()!, entity.GetTableName()!), AbortToken);
        }

        foreach (var (ids, seconds) in rows)
        {
            // The previous release ran a negative delay as no wait.
            var expected = seconds?.Select(x => TimeSpan.FromSeconds(Math.Max(x, 0)));

            foreach (var stored in await _ReadDelaysAsync(host.Services, ids))
            {
                stored.Should().Equal(expected);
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

    private abstract class PreviousRow
    {
        public Guid Id { get; init; }

        public int[]? RetryIntervals { get; set; }
    }

    private sealed class PreviousTimeJob : PreviousRow;

    private sealed class PreviousCronJob : PreviousRow;

    private sealed class PreviousDescriptor : PreviousRow;

    /// <summary>
    /// Writes the retry column as the previous release's model mapped it, so the copy statement is tested against what
    /// EF stored rather than against a hand-written guess at its format.
    /// </summary>
    private sealed class PreviousReleaseContext(IJobsCoordinationFixture fixture) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            fixture.ConfigureStore(optionsBuilder);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _Map<PreviousTimeJob>(modelBuilder, "TimeJobs");
            _Map<PreviousCronJob>(modelBuilder, "CronJobs");
            _Map<PreviousDescriptor>(modelBuilder, "JobCompensationDescriptors");
        }

        private void _Map<TRow>(ModelBuilder modelBuilder, string table)
            where TRow : PreviousRow
        {
            modelBuilder.Entity<TRow>(entity =>
            {
                entity.ToTable(fixture.JobsTable(table), HeadlessStorageDefaults.Schema);
                entity.Property(x => x.Id).HasColumnName(_Column(nameof(PreviousRow.Id))).ValueGeneratedNever();
                entity.Property(x => x.RetryIntervals).HasColumnName(_Column(nameof(PreviousRow.RetryIntervals)));
            });
        }

        private string _Column(string name) => HeadlessStorageNaming.Apply(fixture.NamingStyle, name);
    }
}
