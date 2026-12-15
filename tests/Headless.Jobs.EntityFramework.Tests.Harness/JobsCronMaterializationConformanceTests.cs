// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

#pragma warning disable RCS1196 // False positive: on an array, the instance form binds to the in-place MemoryExtensions.Reverse(Span<T>), which returns void.
namespace Tests;

public abstract class JobsCronMaterializationConformanceTests(Action<DbContextOptionsBuilder> configureStore) : TestBase
{
    private static readonly DateTime _BaseTime = new(2035, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public virtual async Task bulk_reads_definitions_once_after_ordered_locks()
    {
        var log = new CommandLog();
        var definitions = _Definitions();
        var factory = await _SetupAsync(log, definitions: definitions);
        var candidates = definitions
            .AsEnumerable()
            .Reverse()
            .SelectMany(definition => new[] { _Occurrence(definition.Id), _Occurrence(definition.Id, 1) })
            .ToArray();
        log.Armed = true;

        (await factory.Store.InsertCronJobOccurrencesAsync(candidates, AbortToken)).Should().Be(6);

        log.Armed = false;
        Logger.LogInformation(
            "Definition phase: {Locks} locking updates + {Reads} definition reads",
            log.LockIds.Count,
            log.Reads
        );
        log.LockIds.Should().Equal(definitions.Select(x => x.Id).Order());
        log.Reads.Should().Be(1);
        log.Phases.Should().Equal("lock", "lock", "lock", "read");

        var stored = await _LoadOccurrencesAsync(factory);
        stored.Should().HaveCount(6);
        foreach (var candidate in candidates.Concat(stored))
        {
            var definition = definitions.Single(x => x.Id == candidate.CronJobId);
            candidate.Function.Should().Be(definition.Function);
            candidate.ContractVersion.Should().Be(definition.ContractVersion);
            candidate.Request.Should().Equal(definition.Request!);
            candidate.CorrelationId.Should().Be(definition.CorrelationId);
            candidate.CausationId.Should().Be(definition.CausationId);
        }

        candidates.Should().OnlyContain(row => row.CronJob == null);
    }

    public virtual async Task empty_batch_issues_no_definition_commands()
    {
        var log = new CommandLog();
        var factory = await _SetupAsync(log);
        log.Armed = true;
        (await factory.Store.InsertCronJobOccurrencesAsync([], AbortToken)).Should().Be(0);
        log.Phases.Should().BeEmpty();
    }

    public virtual async Task missing_definition_rolls_back_and_leaves_inputs_unchanged()
    {
        var log = new CommandLog();
        var definition = _Definitions()[0];
        var factory = await _SetupAsync(log, definitions: [definition]);
        var candidates = new[]
        {
            _Occurrence(definition.Id),
            _Occurrence(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")),
        };
        log.Armed = true;
        var insert = () => factory.Store.InsertCronJobOccurrencesAsync(candidates, AbortToken);

        await insert
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("A cron occurrence requires an existing definition.");

        log.Armed = false;
        candidates.Should().OnlyContain(row => row.Function == "stale-caller");
        (await _LoadOccurrencesAsync(factory)).Should().BeEmpty();
        // A subsequent write to the fenced definition must succeed after the failed transaction rolls back.
        (await factory.Store.InsertCronJobOccurrencesAsync([candidates[0]], AbortToken))
            .Should()
            .Be(1);
    }

    public virtual async Task retry_rebuilds_context_candidates_and_definition_snapshots()
    {
        var log = new CommandLog();
        var fault = new SaveFault();
        var definitions = _Definitions();
        var factory = await _SetupAsync(log, fault, definitions);
        var candidates = definitions.Select(definition => _Occurrence(definition.Id)).ToArray();
        fault.Armed = true;
        log.Armed = true;

        (await factory.Store.InsertCronJobOccurrencesAsync(candidates, AbortToken)).Should().Be(3);

        log.Armed = false;
        fault.Armed = false;
        fault.Attempts.Should().Be(2);
        fault.Contexts.Should().HaveCount(2);
        fault.Entities.Should().OnlyHaveUniqueItems();
        log.LockIds.Should().Equal(definitions.Select(x => x.Id).Order().Concat(definitions.Select(x => x.Id).Order()));
        log.Reads.Should().Be(2);

        var stored = await _LoadOccurrencesAsync(factory);
        stored.Should().HaveCount(3);
        foreach (var row in stored.Concat(candidates))
        {
            row.Request.Should().Equal(definitions.Single(x => x.Id == row.CronJobId).Request!);
            row.ExecutionTime.Should().Be(_BaseTime);
        }
    }

    public virtual async Task definition_edit_waits_until_the_complete_snapshot_batch_commits()
    {
        var log = new CommandLog { PauseRead = true };
        var definitions = _Definitions();
        var factory = await _SetupAsync(log, definitions: definitions);
        var candidates = definitions.Select(definition => _Occurrence(definition.Id)).ToArray();
        log.Armed = true;
        var insert = factory.Store.InsertCronJobOccurrencesAsync(candidates, AbortToken);
        await log.ReadReached.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await using var editor = factory.CreateDbContext();
        var edit = editor
            .Set<CronJobEntity>()
            .Where(x => x.Id == definitions[0].Id)
            .ExecuteUpdateAsync(
                setters =>
                    setters.SetProperty(x => x.Function, "edited-after-snapshot").SetProperty(x => x.Request, [99]),
                AbortToken
            );
        try
        {
            // real-wait: a negative check; a statement blocked on the snapshot's lock raises no signal
            _ = await Task.WhenAny(edit, Task.Delay(TimeSpan.FromMilliseconds(200), AbortToken));
            edit.IsCompleted.Should().BeFalse();
        }
        finally
        {
            log.ResumeRead.TrySetResult();
            await insert;
            await edit;
        }

        log.Armed = false;
        foreach (var occurrence in await _LoadOccurrencesAsync(factory))
        {
            var definition = definitions.Single(x => x.Id == occurrence.CronJobId);
            occurrence.Function.Should().Be(definition.Function);
            occurrence.Request.Should().Equal(definition.Request!);
        }

        await using var context = factory.CreateDbContext();
        (await context.Set<CronJobEntity>().SingleAsync(x => x.Id == definitions[0].Id, AbortToken))
            .Function.Should()
            .Be("edited-after-snapshot");
    }

    private async Task<MaterializationFactory> _SetupAsync(
        CommandLog log,
        SaveFault? fault = null,
        CronJobEntity[]? definitions = null
    )
    {
        var options = new DbContextOptionsBuilder<MaterializationContext>();
        configureStore(options);
        options.ReplaceService<IExecutionStrategyFactory, RetryStrategyFactory>().AddInterceptors(log);
        if (fault is not null)
        {
            options.AddInterceptors(fault);
        }

        var factory = new MaterializationFactory(options.Options);
        await using var context = factory.CreateDbContext();
        var style = HeadlessStorageNaming.ForProvider(context.Database.ProviderName);
        var dropTables = $"""
            DROP TABLE IF EXISTS "jobs_bulk_materialization"."{HeadlessStorageNaming.Apply(
                style,
                "CronJobOccurrences"
            )}";
            DROP TABLE IF EXISTS "jobs_bulk_materialization"."{HeadlessStorageNaming.Apply(style, "CronJobs")}";
            """;
        await context.Database.ExecuteSqlRawAsync(dropTables, AbortToken);
        await context.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(AbortToken);
        if (definitions is { Length: > 0 })
        {
            context.Set<CronJobEntity>().AddRange(definitions);
            await context.SaveChangesAsync(AbortToken);
        }

        return factory;
    }

    private static async Task<CronJobOccurrenceEntity<CronJobEntity>[]> _LoadOccurrencesAsync(
        MaterializationFactory factory
    )
    {
        await using var context = factory.CreateDbContext();
        return await context.Set<CronJobOccurrenceEntity<CronJobEntity>>().ToArrayAsync(AbortToken);
    }

    private static CronJobEntity[] _Definitions() =>
        [
            .. Enumerable
                .Range(1, 3)
                .Select(i => new CronJobEntity
                {
                    // The trailing bytes reverse SQL Server's native uniqueidentifier order relative to .NET Guid order.
                    Id = Guid.Parse(
                        string.Create(CultureInfo.InvariantCulture, $"0000000{i}-0000-0000-0000-00000000000{4 - i}")
                    ),
                    Function = string.Create(CultureInfo.InvariantCulture, $"materialization-{i}"),
                    ContractVersion = "1",
                    Expression = "0 * * * * *",
                    Request = [(byte)i],
                    CorrelationId = string.Create(CultureInfo.InvariantCulture, $"correlation-{i}"),
                    CausationId = string.Create(CultureInfo.InvariantCulture, $"cause-{i}"),
                }),
        ];

    private static CronJobOccurrenceEntity<CronJobEntity> _Occurrence(Guid definitionId, int minute = 0) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = definitionId,
            Function = "stale-caller",
            Request = [88],
            ExecutionTime = _BaseTime.AddMinutes(minute),
        };

    private sealed class MaterializationContext(DbContextOptions<MaterializationContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var naming = HeadlessStorageNaming.ForProvider(Database.ProviderName);
            modelBuilder.ApplyConfiguration(
                new CronJobConfigurations<CronJobEntity>("jobs_bulk_materialization", naming)
            );
            modelBuilder.ApplyConfiguration(
                new CronJobOccurrenceConfigurations<CronJobEntity>("jobs_bulk_materialization", naming)
            );
        }
    }

    private sealed class MaterializationFactory : IDbContextFactory<MaterializationContext>
    {
        private readonly DbContextOptions<MaterializationContext> _options;

        public MaterializationFactory(DbContextOptions<MaterializationContext> options)
        {
            _options = options;
            var guidGenerator = new SequentialGuidGenerator(SequentialGuidType.Version7);
            var owner = new HarnessFixedOwnerIdentity("materialization-tests");
            var scheduler = new SchedulerOptionsBuilder();
            Store = new(
                this,
                options,
                TimeProvider.System,
                guidGenerator,
                owner,
                scheduler,
                null,
                new EfCoreCasJobsClaimStrategy<MaterializationContext, TimeJobEntity, CronJobEntity>(
                    this,
                    TimeProvider.System,
                    guidGenerator,
                    owner,
                    scheduler
                ),
                NullLogger.Instance
            );
        }

        public MaterializationContext CreateDbContext() => new(_options);

        public JobsEfCorePersistenceProvider<MaterializationContext, TimeJobEntity, CronJobEntity> Store { get; }
    }

    private sealed class CommandLog : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public bool PauseRead { get; set; }
        public int Reads { get; private set; }
        public List<Guid> LockIds { get; } = [];
        public List<string> Phases { get; } = [];
        public TaskCompletionSource ReadReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (Armed && _Matches(command, "UPDATE", "ScheduleRevision", "schedule_revision"))
            {
                LockIds.Add(command.Parameters.Cast<DbParameter>().Select(x => x.Value).OfType<Guid>().Single());
                Phases.Add("lock");
            }

            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Armed && _Matches(command, "SELECT", "CronJobs", "cron_jobs"))
            {
                Reads++;
                Phases.Add("read");
                if (PauseRead)
                {
                    PauseRead = false;
                    ReadReached.TrySetResult();
                    await ResumeRead.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }
            }

            return result;
        }

        private static bool _Matches(DbCommand command, string verb, string pascal, string snake) =>
            command.CommandText.StartsWith(verb, StringComparison.Ordinal)
            && (
                command.CommandText.Contains(pascal, StringComparison.Ordinal)
                || command.CommandText.Contains(snake, StringComparison.Ordinal)
            );
    }

    public sealed class RetryFaultException : Exception;

    private sealed class RetryStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, 1, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is RetryFaultException;
    }

    private sealed class RetryStrategyFactory(ExecutionStrategyDependencies dependencies) : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryStrategy(dependencies);
    }

    private sealed class SaveFault : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public int Attempts { get; private set; }
        public HashSet<DbContextId> Contexts { get; } = [];
        public List<object> Entities { get; } = [];

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (Armed)
            {
                var context = eventData.Context!;
                Contexts.Add(context.ContextId);
                var rows = context
                    .ChangeTracker.Entries<CronJobOccurrenceEntity<CronJobEntity>>()
                    .Select(x => x.Entity)
                    .ToArray();
                Entities.AddRange(rows);
                if (++Attempts == 1)
                {
                    foreach (var row in rows)
                    {
                        row.Request![0] = 99;
                        row.ExecutionTime = row.ExecutionTime.AddHours(1);
                    }

                    throw new RetryFaultException();
                }
            }

            return ValueTask.FromResult(result);
        }
    }
}
