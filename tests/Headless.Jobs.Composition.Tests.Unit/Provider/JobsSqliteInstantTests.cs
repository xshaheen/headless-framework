// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using Headless.Coordination;
using Headless.Jobs;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Provider;

/// <summary>
/// Runs the shared instant scenarios on the portable EF store over SQLite, which keeps a job time as UTC text without
/// an offset and compares it as text, so every value it compares must have that one format. The host runs in New York,
/// because text without an offset is what a host outside UTC misreads.
/// </summary>
[Collection(HostZoneCollection.Name)]
public sealed class JobsSqliteInstantTests : TestBase
{
    private readonly HostZone _zone = new(HostZone.NewYork);

    protected override ValueTask DisposeAsyncCore()
    {
        _zone.Dispose();

        return base.DisposeAsyncCore();
    }

    [Fact]
    public Task every_stored_time_reads_back_as_the_same_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.KeepsEveryStoredTimeAsTheSameInstantAsync(store, ct));

    [Fact]
    public Task both_occurrences_of_a_repeated_hour_are_kept() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.KeepsBothOccurrencesOfARepeatedHourAsync(store, ct));

    [Fact]
    public Task a_job_is_claimed_at_its_instant() => _RunAsync(JobsInstantScenarios.ClaimsAJobAtItsInstantAsync);

    [Fact]
    public Task a_released_run_is_claimed_again() => _RunAsync(JobsInstantScenarios.ClaimsAReleasedRunAgainAsync);

    [Fact]
    public Task runs_filter_and_sort_by_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.FiltersAndSortsRunsByInstantAsync(store, ct));

    [Fact]
    public Task recurring_jobs_are_listed_newest_first() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.ListsRecurringJobsNewestFirstAsync(store, ct));

    [Fact]
    public Task runs_are_counted_by_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.CountsRunsByInstantAsync(store, ct));

    [Fact]
    public Task the_overview_counts_the_runs_before_an_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.CountsTheRunsBeforeAnInstantAsync(store, ct));

    [Fact]
    public Task changes_are_polled_by_their_marker() => _RunAsync(JobsInstantScenarios.PollsChangesByTheirMarkerAsync);

    [Fact]
    public Task a_cron_occurrence_is_queued_at_its_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.QueuesACronOccurrenceAtItsInstantAsync(store, ct));

    [Fact]
    public Task a_workflow_becomes_eligible_at_the_instant_it_starts() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.KeepsTheInstantAWorkflowStartsAtAsync(store, ct));

    [Theory]
    [InlineData("TimeJobs", "ScheduledAt")]
    [InlineData("TimeJobs", "ExecutedAt")]
    [InlineData("TimeJobs", "CreatedAt")]
    [InlineData("TimeJobs", "UpdatedAt")]
    [InlineData("CronJobOccurrences", "ScheduledAt")]
    [InlineData("CronJobOccurrences", "ExecutedAt")]
    [InlineData("CronJobOccurrences", "CreatedAt")]
    [InlineData("CronJobOccurrences", "UpdatedAt")]
    [InlineData("CronJobs", "ReconciledThrough")]
    [InlineData("CronJobs", "NextDueAt")]
    [InlineData("CronJobs", "CreatedAt")]
    [InlineData("CronJobs", "UpdatedAt")]
    public async Task a_job_time_is_stored_as_utc_text_without_an_offset(string table, string column)
    {
        // given: 09:00 at +02:00, once with a fraction and once without
        await using var host = await _StartAsync();
        var nineInCairo = new DateTimeOffset(2027, 1, 10, 9, 0, 0, TimeSpan.FromHours(2));
        DateTimeOffset[] times = [nineInCairo, nineInCairo.AddTicks(1_234_567)];
        CronJobEntity[] crons =
        [
            .. times.Select(at => new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "f",
                Expression = "0 0 9 * * *",
                ReconciledThrough = at,
                NextDueAt = at,
                CreatedAt = at,
                UpdatedAt = at,
            }),
        ];

        // when
        await host.Store.AddTimeJobsAsync(
            [
                .. times.Select(at => new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "f",
                    ScheduledAt = at,
                    ExecutedAt = at,
                    CreatedAt = at,
                    UpdatedAt = at,
                }),
            ],
            AbortToken
        );
        await host.Store.InsertCronJobsAsync(crons, AbortToken);
        await host.Store.InsertCronJobOccurrencesAsync(
            [
                .. crons.Select(cron => new CronJobOccurrenceEntity
                {
                    Id = Guid.NewGuid(),
                    CronJobId = cron.Id,
                    Function = "f",
                    ScheduledAt = cron.CreatedAt,
                    ExecutedAt = cron.CreatedAt,
                    CreatedAt = cron.CreatedAt,
                    UpdatedAt = cron.CreatedAt,
                }),
            ],
            AbortToken
        );

        // then
        await using var command = host.Connection.CreateCommand();
        command.CommandText = $"SELECT {column} FROM {table} ORDER BY {column}";
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        List<string> stored = [];

        while (await reader.ReadAsync(AbortToken))
        {
            stored.Add(reader.GetString(0));
        }

        stored.Should().Equal("2027-01-10 07:00:00", "2027-01-10 07:00:00.1234567");
    }

    [Fact]
    public async Task a_row_written_as_text_reads_as_the_same_instant_and_is_claimed_filtered_and_polled()
    {
        // given: the text an earlier release and SQLite's own CURRENT_TIMESTAMP write
        await using var host = await _StartAsync();
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "f",
            ScheduledAt = FixedInstants.FarFuture,
        };
        await host.Store.AddTimeJobsAsync([job], AbortToken);
        await using var command = host.Connection.CreateCommand();
        command.CommandText =
            "UPDATE TimeJobs SET ScheduledAt = '2024-01-10 07:00:00.1234567', ChangedAt = '2024-01-10 06:00:00'";
        await command.ExecuteNonQueryAsync(AbortToken);
        var instant = DateTimeOffset.Parse("2024-01-10T07:00:00.1234567Z", CultureInfo.InvariantCulture);

        // when
        var stored = await host.Store.GetTimeJobByIdAsync(job.Id, AbortToken);
        var listed = await host.Store.ListJobRunsAsync(
            new JobRunQuery { ScheduledFrom = instant, ScheduledBefore = instant.AddTicks(1) },
            after: null,
            pageSize: 10,
            AbortToken
        );
        var changes = await host.Store.ReadChangesAsync(
            JobChangeCursor.StartAt(null),
            pageSize: 10,
            TimeSpan.Zero,
            AbortToken
        );
        var claimed = await host.Store.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken);

        // then
        stored!.ScheduledAt.Should().Be(instant);
        stored.ScheduledAt!.Value.Offset.Should().Be(TimeSpan.Zero);
        listed.Runs.Should().ContainSingle().Which.Id.Should().Be(job.Id);
        changes
            .Changes.Should()
            .ContainSingle()
            .Which.ChangedAt.Should()
            .Be(new DateTimeOffset(2024, 1, 10, 6, 0, 0, TimeSpan.Zero));
        claimed.Should().ContainSingle().Which.Id.Should().Be(job.Id);
    }

    [Fact]
    public async Task an_edited_job_is_claimed_at_its_new_instant()
    {
        // given
        await using var host = await _StartAsync();
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "f",
            ScheduledAt = FixedInstants.FarFuture,
        };
        await host.Store.AddTimeJobsAsync([job], AbortToken);
        var copy = await host.Store.GetTimeJobByIdAsync(job.Id, AbortToken);
        copy!.ScheduledAt = FixedInstants.LongPast;

        // when
        var edited = await host.Store.UpdateTimeJobsAsync([copy], AbortToken);

        // then
        edited.Should().Be(1);
        var claimed = await host.Store.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken);
        claimed.Should().ContainSingle().Which.Id.Should().Be(job.Id);
        claimed[0].ScheduledAt.Should().Be(FixedInstants.LongPast);
    }

    [Fact]
    public async Task the_sweep_claims_a_run_again_after_the_node_that_claimed_it_died()
    {
        // given
        await using var host = await _StartAsync();
        var (job, _, occurrence) = await _AddRunsOfADeadNodeAsync(host);

        // when
        var jobs = await host.Store.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken);
        var occurrences = await host.Store.QueueTimedOutCronJobOccurrencesAsync(AbortToken).ToListAsync(AbortToken);

        // then
        jobs.Should().ContainSingle().Which.Id.Should().Be(job.Id);
        occurrences.Should().ContainSingle().Which.Id.Should().Be(occurrence.Id);
    }

    [Fact]
    public async Task the_scheduler_claims_a_due_run_again_after_the_node_that_claimed_it_died()
    {
        // given
        await using var host = await _StartAsync();
        var (job, cron, occurrence) = await _AddRunsOfADeadNodeAsync(host);
        var candidate = await host.Store.GetTimeJobByIdAsync(job.Id, AbortToken);
        var dispatch = new JobManagerDispatchContext(cron.Id)
        {
            FunctionName = cron.Function,
            Expression = cron.Expression,
            NextCronOccurrence = new NextCronOccurrence(occurrence.Id, occurrence.CreatedAt),
        };

        // when
        var jobs = await host.Store.QueueTimeJobsAsync([candidate!], AbortToken).ToListAsync(AbortToken);
        var occurrences = await host
            .Store.QueueCronJobOccurrencesAsync((occurrence.ScheduledAt, [dispatch]), AbortToken)
            .ToListAsync(AbortToken);

        // then
        jobs.Should().ContainSingle().Which.Id.Should().Be(job.Id);
        occurrences.Should().ContainSingle().Which.Id.Should().Be(occurrence.Id);
    }

    [Fact]
    public async Task the_sweep_deletes_only_expired_reservations_from_an_application_context()
    {
        // given: SQLite takes no idempotent enqueue, but its hosts run the sweep over the mapped table
        await using var host = await _StartAsync<ReservationDbContext>();
        await using (var db = await host.CreateContextAsync<ReservationDbContext>(AbortToken))
        {
            db.AddRange(
                _Reservation("expired", FixedInstants.LongPast.ToOffset(TimeSpan.FromHours(2))),
                _Reservation("kept", FixedInstants.FarFuture.ToOffset(TimeSpan.FromHours(2)))
            );
            await db.SaveChangesAsync(AbortToken);
        }

        // when
        var deleted = await host.Store.DeleteExpiredIdempotencyReservationsAsync(AbortToken);

        // then
        deleted.Should().Be(1);
        await using var after = await host.CreateContextAsync<ReservationDbContext>(AbortToken);
        var kept = await after.Set<JobIdempotencyReservationEntity>().SingleAsync(AbortToken);
        kept.IdempotencyKey.Should().Be("kept");
        kept.ExpiresAt.Should().Be(FixedInstants.FarFuture);
        kept.ExpiresAt.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task daily_and_graph_status_counts_handle_date_time_max_and_min_boundaries()
    {
        await using var host = await _StartAsync();
        var lastUtcDay = new DateTimeOffset(9999, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var maxDate = DateTime.SpecifyKind(DateTime.MaxValue.Date, DateTimeKind.Utc);
        var minDate = DateTime.SpecifyKind(DateTime.MinValue.Date, DateTimeKind.Utc);

        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "f",
            ScheduledAt = lastUtcDay,
            Status = JobStatus.Idle,
        };
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "f",
            Expression = "0 0 12 * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = lastUtcDay,
        };
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = "f",
            ScheduledAt = lastUtcDay,
            Status = JobStatus.Idle,
        };

        await host.Store.AddTimeJobsAsync([job], AbortToken);
        await host.Store.InsertCronJobsAsync([cron], AbortToken);
        await host.Store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        var timeDaysAtMaxDate = await host.Store.GetTimeJobDailyStatusCountsAsync(maxDate, maxDate, AbortToken);
        var timeDaysAtMaxValue = await host.Store.GetTimeJobDailyStatusCountsAsync(
            maxDate,
            DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
            AbortToken
        );
        var cronDaysForDef = await host.Store.GetCronOccurrenceDailyStatusCountsAsync(
            cron.Id,
            maxDate,
            maxDate,
            AbortToken
        );
        var cronDaysAll = await host.Store.GetCronOccurrenceDailyStatusCountsAsync(
            maxDate,
            DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
            AbortToken
        );
        var graphAtMax = await host.Store.GetCronOccurrenceGraphStatusCountsAsync(cron.Id, maxDate, AbortToken);
        var graphAtMin = await host.Store.GetCronOccurrenceGraphStatusCountsAsync(cron.Id, minDate, AbortToken);

        timeDaysAtMaxDate.Should().Equal((maxDate, JobStatus.Idle, 1));
        timeDaysAtMaxValue.Should().Equal((maxDate, JobStatus.Idle, 1));
        cronDaysForDef.Should().Equal((maxDate, JobStatus.Idle, 1));
        cronDaysAll.Should().Equal((maxDate, JobStatus.Idle, 1));
        graphAtMax
            .Where(x => !x.IsRangeBoundary)
            .Select(x => (x.Date, x.Status, x.Count))
            .Should()
            .Equal((maxDate, JobStatus.Idle, 1));
        graphAtMax.Where(x => x.IsRangeBoundary).Select(x => x.Date).Max().Should().Be(maxDate);
        graphAtMin.Where(x => x.IsRangeBoundary).Select(x => x.Date).Min().Should().Be(minDate);
    }

    // A real claim stamps both runs from SQLite's clock. Its node then dies before it starts them, so they stay queued
    // under a lease that has ended.
    private static async Task<(
        TimeJobEntity Job,
        CronJobEntity Cron,
        CronJobOccurrenceEntity Occurrence
    )> _AddRunsOfADeadNodeAsync(SqliteStore host)
    {
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "f",
            ScheduledAt = FixedInstants.LongPast,
        };
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "f",
            Expression = "0 0 9 * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = "f",
            ScheduledAt = FixedInstants.LongPast,
        };
        await host.Store.AddTimeJobsAsync([job], AbortToken);
        await host.Store.InsertCronJobsAsync([cron], AbortToken);
        await host.Store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);
        await host.Store.QueueTimedOutTimeJobsAsync(AbortToken).SingleAsync(AbortToken);
        await host.Store.QueueTimedOutCronJobOccurrencesAsync(AbortToken).SingleAsync(AbortToken);
        await using var command = host.Connection.CreateCommand();
        command.CommandText = """
            UPDATE TimeJobs SET LeaseHolder = 'node-b', LeaseExpiresAt = '2000-01-01 00:00:00+00:00';
            UPDATE CronJobOccurrences SET LeaseHolder = 'node-b', LeaseExpiresAt = '2000-01-01 00:00:00+00:00';
            """;
        (await command.ExecuteNonQueryAsync(AbortToken)).Should().Be(2);

        return (job, cron, occurrence);
    }

    private static JobIdempotencyReservationEntity _Reservation(string key, DateTimeOffset expiresAt) =>
        new()
        {
            ScopeKey = "s",
            Function = "f",
            ContractVersion = "1",
            IdempotencyKey = key,
            JobId = Guid.NewGuid(),
            ExpiresAt = expiresAt,
            CreatedAt = expiresAt,
            UpdatedAt = expiresAt,
        };

    private static async Task _RunAsync(Func<IJobPersistenceProvider, DateTimeOffset, CancellationToken, Task> scenario)
    {
        await using var host = await _StartAsync();
        // wall-clock: SQLite's own clock decides what is due, and every due time is minutes away from it.
        await scenario(host.Store, DateTimeOffset.UtcNow, AbortToken);
    }

    private static Task<SqliteStore> _StartAsync() => _StartAsync<JobsDbContext>();

    private static async Task<SqliteStore> _StartAsync<TDbContext>()
        where TDbContext : JobsDbContext
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<INodeMembership>());
        services.AddHeadlessJobs(jobs =>
            jobs.UseEntityFramework(ef =>
                ef.UsePortableClaims(SqliteDialect.Instance)
                    .UseJobsDbContext<TDbContext>(db => db.UseSqlite(connection))
            )
        );
        var owner = Substitute.For<IJobsOwnerIdentity>();
        owner.DisplayOwner.Returns("node-a");
        owner
            .TryGetStampOwner(out Arg.Any<string?>())
            .Returns(call =>
            {
                call[0] = "node-a";

                return true;
            });
        // Replaces the coordination-backed identity, so claims do not need a joined cluster.
        services.AddSingleton(owner);
        var provider = services.BuildServiceProvider();
        await using var db = await provider
            .GetRequiredService<IDbContextFactory<TDbContext>>()
            .CreateDbContextAsync(AbortToken);
        await db.Database.EnsureCreatedAsync(AbortToken);

        return new SqliteStore(connection, provider);
    }

    private sealed class SqliteStore(SqliteConnection connection, ServiceProvider provider) : IAsyncDisposable
    {
        public SqliteConnection Connection => connection;

        public IJobPersistenceProvider Store { get; } = provider.GetRequiredService<IJobPersistenceProvider>();

        public Task<TDbContext> CreateContextAsync<TDbContext>(CancellationToken cancellationToken)
            where TDbContext : DbContext =>
            provider.GetRequiredService<IDbContextFactory<TDbContext>>().CreateDbContextAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    // Maps the reservation table as an application context does.
    private sealed class ReservationDbContext(DbContextOptions<ReservationDbContext> options) : JobsDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.FinalizeJobsModel(this);
        }
    }

    [Fact]
    public async Task default_daily_status_count_methods_emit_ef_translatable_utc_range_predicates()
    {
        await using var host = await _StartAsync();
        var day = new DateTime(2026, 11, 5, 0, 0, 0, DateTimeKind.Utc);
        var dayStart = new DateTimeOffset(day, TimeSpan.Zero);
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "daily.default",
            Expression = "0 0 * * * *",
        };
        await host.Store.InsertCronJobsAsync([cron], AbortToken);

        await host.Store.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "daily.default",
                    Status = JobStatus.Succeeded,
                    ScheduledAt = dayStart.AddTicks(-1),
                },
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "daily.default",
                    Status = JobStatus.Succeeded,
                    ScheduledAt = dayStart,
                },
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "daily.default",
                    Status = JobStatus.Failed,
                    ScheduledAt = dayStart.AddDays(1).AddTicks(-1),
                },
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "daily.default",
                    Status = JobStatus.Failed,
                    ScheduledAt = dayStart.AddDays(1),
                },
            ],
            AbortToken
        );

        await host.Store.InsertCronJobOccurrencesAsync(
            [
                new CronJobOccurrenceEntity
                {
                    Id = Guid.NewGuid(),
                    CronJobId = cron.Id,
                    Status = JobStatus.Succeeded,
                    ScheduledAt = dayStart.AddTicks(-1),
                },
                new CronJobOccurrenceEntity
                {
                    Id = Guid.NewGuid(),
                    CronJobId = cron.Id,
                    Status = JobStatus.Succeeded,
                    ScheduledAt = dayStart.AddHours(6),
                },
                new CronJobOccurrenceEntity
                {
                    Id = Guid.NewGuid(),
                    CronJobId = cron.Id,
                    Status = JobStatus.Failed,
                    ScheduledAt = dayStart.AddDays(1),
                },
            ],
            AbortToken
        );

        await using var db = await host.CreateContextAsync<JobsDbContext>(AbortToken);
        var defaultProvider = _CreateDefaultInterfaceProvider(db);

        var timeCounts = await defaultProvider.GetTimeJobDailyStatusCountsAsync(day, day, AbortToken);
        var allCronCounts = await defaultProvider.GetCronOccurrenceDailyStatusCountsAsync(day, day, AbortToken);
        var singleCronCounts = await defaultProvider.GetCronOccurrenceDailyStatusCountsAsync(
            cron.Id,
            day,
            day,
            AbortToken
        );
        var maxDayTimeCounts = await defaultProvider.GetTimeJobDailyStatusCountsAsync(
            DateTime.MaxValue.Date,
            DateTime.MaxValue.Date,
            AbortToken
        );

        timeCounts.Should().BeEquivalentTo([(day, JobStatus.Succeeded, 1), (day, JobStatus.Failed, 1)]);
        allCronCounts.Should().ContainSingle().Which.Should().Be((day, JobStatus.Succeeded, 1));
        singleCronCounts.Should().ContainSingle().Which.Should().Be((day, JobStatus.Succeeded, 1));
        maxDayTimeCounts.Should().BeEmpty();
    }

    public abstract class EfQueryableDailyCountProviderBase(JobsDbContext db)
    {
        public virtual Task<TimeJobEntity[]> GetTimeJobsAsync(
            Expression<Func<TimeJobEntity, bool>>? predicate,
            CancellationToken cancellationToken = default
        )
        {
            IQueryable<TimeJobEntity> query = db.Set<TimeJobEntity>().AsNoTracking().Where(x => x.ParentId == null);
            if (predicate is not null)
            {
                query = query.Where(predicate);
            }

            return query.ToArrayAsync(cancellationToken);
        }

        public virtual Task<CronJobOccurrenceEntity[]> GetAllCronJobOccurrencesAsync(
            Expression<Func<CronJobOccurrenceEntity, bool>>? predicate,
            CancellationToken cancellationToken = default
        )
        {
            IQueryable<CronJobOccurrenceEntity> query = db.Set<CronJobOccurrenceEntity>().AsNoTracking();
            if (predicate is not null)
            {
                query = query.Where(predicate);
            }

            return query.ToArrayAsync(cancellationToken);
        }
    }

    private static readonly Type _DefaultInterfaceProviderType = _BuildDefaultInterfaceProviderType();

    private static IJobPersistenceProvider _CreateDefaultInterfaceProvider(JobsDbContext db) =>
        (IJobPersistenceProvider)Activator.CreateInstance(_DefaultInterfaceProviderType, db)!;

    private static Type _BuildDefaultInterfaceProviderType()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Headless.Jobs.DefaultInterfaceProviderStub"),
            AssemblyBuilderAccess.Run
        );
        var module = assembly.DefineDynamicModule("Main");
        var type = module.DefineType(
            "EfQueryableDefaultDailyCountProvider",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            typeof(EfQueryableDailyCountProviderBase),
            [typeof(IJobPersistenceProvider)]
        );

        var baseCtor = typeof(EfQueryableDailyCountProviderBase).GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            [typeof(JobsDbContext)]
        )!;
        var ctor = type.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [typeof(JobsDbContext)]
        );
        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_1);
        ctorIl.Emit(OpCodes.Call, baseCtor);
        ctorIl.Emit(OpCodes.Ret);

        var notImplementedCtor = typeof(NotImplementedException).GetConstructor(Type.EmptyTypes)!;
        foreach (var method in typeof(IJobPersistenceProvider).GetMethods())
        {
            if (!method.IsAbstract)
            {
                continue;
            }

            var parameters = method.GetParameters().Select(static p => p.ParameterType).ToArray();
            if (typeof(EfQueryableDailyCountProviderBase).GetMethod(method.Name, parameters) is not null)
            {
                continue;
            }

            var stub = type.DefineMethod(
                method.Name,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
                method.ReturnType,
                parameters
            );
            var il = stub.GetILGenerator();
            il.Emit(OpCodes.Newobj, notImplementedCtor);
            il.Emit(OpCodes.Throw);
        }

        return type.CreateType();
    }
}
