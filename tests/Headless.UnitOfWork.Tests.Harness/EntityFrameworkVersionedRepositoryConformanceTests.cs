// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// What every EF Core repository that stores a versioned group of records owes a unit of work, on a real SQLite
/// database: its enlisted members read the unit's own uncommitted rows and roll back with it, an observed unit commits
/// with the caller's transaction, and a versioned save retries only conflicts raised before the commit, on a fresh
/// context and within a bound, without replaying a commit whose reply was lost.
/// </summary>
/// <remarks>
/// A feature's test class supplies its context, its registration and a thin adapter over its repository, and keeps
/// the scenarios only that feature has, such as what each write stores in its cache.
/// </remarks>
/// <typeparam name="TContext">The feature's EF Core context.</typeparam>
/// <typeparam name="TRecord">The record the repository stores.</typeparam>
public abstract class EntityFrameworkVersionedRepositoryConformanceTests<TContext, TRecord> : TestBase
    where TContext : DbContext
{
    /// <summary>The record name the shared scenarios write.</summary>
    protected const string Name = "Sample.First";

    /// <summary>A second record name, in the same group as <see cref="Name" />.</summary>
    protected const string OtherName = "Sample.Second";

    // A file under the test output, not an in-memory database or the temp directory: an open SQLite connection reports
    // no data source for memory and the resolved path for a file, so neither would match the configured data source.
    private readonly string _databasePath = Path.Combine(AppContext.BaseDirectory, $"versioned-{Guid.NewGuid():N}.db");

    private readonly SaveObserver _saveObserver = new();
    private readonly CommitFault _commitFault = new();
    private readonly SqliteConnection _unitConnection;
    private ServiceProvider? _services;
    private bool _useRetryStrategy;

    protected EntityFrameworkVersionedRepositoryConformanceTests()
    {
        _unitConnection = new SqliteConnection(_ConnectionString);
    }

    /// <summary>The value before and after of every update a repository's context has saved, in save order.</summary>
    protected IReadOnlyList<(object? Before, object? After)> SavedValueChanges => _saveObserver.ValueChanges;

    /// <summary>The container the feature's storage is registered in.</summary>
    protected IServiceProvider Services =>
        _services ?? throw new InvalidOperationException("The test has not been initialized.");

    protected IUnitOfWorkFactory Factory => Services.GetRequiredService<IUnitOfWorkFactory>();

    /// <summary>Entities the <see cref="SaveChangesInterceptor" /> saw in <see cref="EntityState.Deleted" /> state.</summary>
    protected IReadOnlyList<object> ObservedDeletedEntities => _saveObserver.DeletedEntities;

    protected void ClearObservedDeletedEntities() => _saveObserver.DeletedEntities.Clear();

    private string _ConnectionString => $"Data Source={_databasePath};Pooling=False";

    /// <summary>Registers the feature's EF Core storage over <typeparamref name="TContext" /> and its cache double.</summary>
    protected abstract void ConfigureStorage(IServiceCollection services);

    protected abstract TContext CreateContext(DbContextOptions<TContext> options);

    /// <summary>Creates a record named <paramref name="name" /> in the one group the scenarios use.</summary>
    protected abstract TRecord CreateRecord(string name);

    protected abstract Task InsertEnlistedAsync(IUnitOfWork unit, IReadOnlyCollection<TRecord> records);

    /// <summary>Reads the group inside <paramref name="unit" />: all of it, or only <paramref name="names" />.</summary>
    protected abstract Task<List<TRecord>> GetListEnlistedAsync(IUnitOfWork unit, IReadOnlyCollection<string>? names);

    /// <summary>Reads the committed group: all of it, or only <paramref name="names" />.</summary>
    protected abstract Task<List<TRecord>> GetListAsync(IReadOnlyCollection<string>? names = null);

    protected abstract string ComputeVersion(IReadOnlyCollection<string> names, IReadOnlyCollection<TRecord> records);

    protected abstract Task<string> SaveIfVersionAsync(
        IReadOnlyCollection<string> names,
        string expectedVersion,
        IReadOnlyCollection<TRecord> inserted,
        IReadOnlyCollection<TRecord> deleted
    );

    /// <summary>Makes every later cache write throw <paramref name="exception" />.</summary>
    protected abstract void FailCacheWrites(Exception exception);

    /// <summary>Asserts that nothing has called the cache.</summary>
    protected abstract void AssertCacheUntouched();

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<TContext>(options =>
        {
            options.UseSqlite(_ConnectionString).AddInterceptors(_saveObserver, _commitFault);
            if (_useRetryStrategy)
            {
                options.ReplaceService<IExecutionStrategyFactory, RetryStrategyFactory>();
            }
        });
        ConfigureStorage(services);
        _services = services.BuildServiceProvider();
    }

    [Fact]
    public async Task should_see_its_own_writes_inside_the_unit_and_discard_them_on_rollback()
    {
        // given
        await using var owner = await CreateOwnerAsync();

        // when
        await Factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                await InsertEnlistedAsync(unit, [CreateRecord(Name), CreateRecord(OtherName)]);

                (await GetListEnlistedAsync(unit, names: null)).Should().HaveCount(2);
                (await GetListEnlistedAsync(unit, [Name])).Should().ContainSingle();

                await unit.RollbackAsync();
            },
            AbortToken
        );

        // then
        (await GetListAsync()).Should().BeEmpty();
        AssertCacheUntouched();
    }

    [Fact]
    public async Task should_mark_an_observed_unit_not_replayable_and_commit_with_the_callers_transaction()
    {
        // given a transaction the caller commits itself
        await using var owner = await CreateOwnerAsync();
        await using var transaction = await owner.Database.BeginTransactionAsync(AbortToken);
        await using var unit = Factory.Enlist(owner, transaction);

        // when
        await InsertEnlistedAsync(unit, [CreateRecord(Name)]);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);

        // then
        unit.IsRetryPrevented.Should().BeTrue();
        (await GetListAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task should_return_the_committed_version_even_when_cache_maintenance_throws_a_concurrency_exception()
    {
        await using var owner = await CreateOwnerAsync();
        string[] names = [Name];
        var version = ComputeVersion(names, []);
        FailCacheWrites(new DBConcurrencyException("cache unavailable after commit"));

        var committedVersion = await SaveIfVersionAsync(names, version, [CreateRecord(Name)], []);

        committedVersion.Should().Be(ComputeVersion(names, await GetListAsync(names)));
        committedVersion.Should().NotBe(version);
        _saveObserver.Saves.Should().Be(1);
    }

    [Fact]
    public async Task should_write_nothing_for_an_unchanged_group_and_accept_the_original_absent_version_after_clear()
    {
        await using var owner = await CreateOwnerAsync();
        string[] names = [Name];
        var absentVersion = ComputeVersion(names, []);
        var stored = CreateRecord(Name);
        var addedVersion = await SaveIfVersionAsync(names, absentVersion, [stored], []);
        _saveObserver.Saves = 0;

        var unchangedVersion = await SaveIfVersionAsync(names, addedVersion, [], []);
        unchangedVersion.Should().Be(addedVersion);
        _saveObserver.Saves.Should().Be(0);

        var clearedVersion = await SaveIfVersionAsync(names, unchangedVersion, [], [stored]);
        clearedVersion.Should().Be(absentVersion);
        var restored = await SaveIfVersionAsync(names, absentVersion, [stored], []);
        restored.Should().Be(ComputeVersion(names, await GetListAsync(names)));
    }

    [Theory]
    [InlineData(5, 5, 1, 2, true)]
    [InlineData(19, 2067, 1, 2, true)]
    [InlineData(1, 1, 1, 1, false)]
    [InlineData(5, 5, 3, 3, false)]
    public async Task should_retry_only_precommit_conflicts_on_fresh_contexts_with_a_bound(
        int errorCode,
        int extendedCode,
        int failures,
        int expectedAttempts,
        bool succeeds
    )
    {
        _useRetryStrategy = true;
        await using var owner = await CreateOwnerAsync();
        string[] names = [Name];
        var version = ComputeVersion(names, []);
        _saveObserver.Failure = new SqliteException("injected database failure", errorCode, extendedCode);
        _saveObserver.FailuresRemaining = failures;

        var save = () => SaveIfVersionAsync(names, version, [CreateRecord(Name)], []);
        if (succeeds)
        {
            var committed = await save();
            var rows = await GetListAsync(names);
            committed.Should().Be(ComputeVersion(names, rows));
            rows.Should().ContainSingle();
        }
        else
        {
            // A conflict that outlasts every attempt is reported as a version conflict, so the caller re-reads.
            if (errorCode == 1)
            {
                await save.Should().ThrowExactlyAsync<SqliteException>();
            }
            else
            {
                (await save.Should().ThrowExactlyAsync<DBConcurrencyException>())
                    .Which.InnerException.Should()
                    .BeOfType<SqliteException>();
            }

            (await GetListAsync(names)).Should().BeEmpty();
        }

        _saveObserver.Saves.Should().Be(expectedAttempts);
        _saveObserver.Contexts.Should().HaveCount(expectedAttempts);
    }

    [Theory]
    [InlineData(1, 2, true)]
    [InlineData(3, 3, false)]
    public async Task should_retry_a_commit_serialization_failure_on_a_fresh_context(
        int failures,
        int attempts,
        bool succeeds
    )
    {
        await using var owner = await CreateOwnerAsync();
        string[] names = [Name];
        var version = ComputeVersion(names, []);
        _commitFault.ConflictsRemaining = failures;
        var save = () => SaveIfVersionAsync(names, version, [CreateRecord(Name)], []);

        if (succeeds)
        {
            var savedVersion = await save();
            var rows = await GetListAsync(names);
            rows.Should().ContainSingle();
            savedVersion.Should().Be(ComputeVersion(names, rows));
        }
        else
        {
            (await save.Should().ThrowExactlyAsync<DBConcurrencyException>())
                .Which.InnerException.Should()
                .BeOfType<CommitConflictException>();
            (await GetListAsync(names)).Should().BeEmpty();
        }

        _saveObserver.Saves.Should().Be(attempts);
        _saveObserver.Contexts.Should().HaveCount(attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_reconcile_a_lost_commit_reply_without_replay_even_under_a_retrying_execution_strategy(
        bool committed
    )
    {
        _useRetryStrategy = true;
        await using var owner = await CreateOwnerAsync();
        string[] names = [Name];
        var version = ComputeVersion(names, []);
        _commitFault.Armed = true;
        _commitFault.FailBeforeCommit = !committed;

        var save = () => SaveIfVersionAsync(names, version, [CreateRecord(Name)], []);

        if (committed)
        {
            var savedVersion = await save();
            var rows = await GetListAsync(names);
            rows.Should().ContainSingle();
            savedVersion.Should().Be(ComputeVersion(names, rows));
        }
        else
        {
            (await save.Should().ThrowExactlyAsync<IOException>()).Which.Should().BeSameAs(_commitFault.Failure);
            (await GetListAsync(names)).Should().BeEmpty();
            AssertCacheUntouched();
        }

        _commitFault.Commits.Should().Be(committed ? 1 : 0);
        _saveObserver.Saves.Should().Be(1);
    }

    /// <summary>
    /// Opens the context a test begins its units on, creating the schema on first use. It shares one connection with
    /// the units, apart from the contexts the repository creates for its own writes.
    /// </summary>
    protected async Task<TContext> CreateOwnerAsync()
    {
        await _unitConnection.OpenAsync(AbortToken);
        var owner = CreateContext(new DbContextOptionsBuilder<TContext>().UseSqlite(_unitConnection).Options);
        await owner.Database.EnsureCreatedAsync(AbortToken);

        return owner;
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        await _unitConnection.DisposeAsync();
        File.Delete(_databasePath);
        await base.DisposeAsyncCore();
    }

    // A retrying strategy would replay both injected faults if the repository let them escape its delegate.
    private sealed class RetryStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is SqliteException or IOException;
    }

    private sealed class RetryStrategyFactory(ExecutionStrategyDependencies dependencies) : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryStrategy(dependencies);
    }

    private sealed class CommitConflictException() : DbException("serialization rejected")
    {
        public override string SqlState => "40001";
    }

    private sealed class CommitFault : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public bool FailBeforeCommit { get; set; }
        public int ConflictsRemaining { get; set; }
        public IOException Failure { get; } = new("lost commit reply");
        public int Commits { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (ConflictsRemaining > 0)
            {
                ConflictsRemaining--;
                throw new CommitConflictException();
            }

            if (Armed && FailBeforeCommit)
            {
                Armed = false;
                throw Failure;
            }

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Commits++;
            if (Armed)
            {
                Armed = false;
                throw Failure;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class SaveObserver : SaveChangesInterceptor
    {
        public int Saves { get; set; }
        public Exception? Failure { get; set; }
        public int FailuresRemaining { get; set; }
        public HashSet<Guid> Contexts { get; } = [];
        public List<(object? Before, object? After)> ValueChanges { get; } = [];
        public List<object> DeletedEntities { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Saves++;
            if (eventData.Context is { } context)
            {
                Contexts.Add(context.ContextId.InstanceId);
                ValueChanges.AddRange(
                    context
                        .ChangeTracker.Entries()
                        .Where(x => x.State is EntityState.Modified && x.Metadata.FindProperty("Value") is not null)
                        .Select(x => (x.OriginalValues["Value"], x.CurrentValues["Value"]))
                );
                DeletedEntities.AddRange(
                    context
                        .ChangeTracker.Entries()
                        .Where(static entry => entry.State == EntityState.Deleted)
                        .Select(static entry => entry.Entity)
                );
            }

            if (FailuresRemaining > 0 && Failure is { } failure)
            {
                FailuresRemaining--;
                throw failure;
            }

            return ValueTask.FromResult(result);
        }
    }
}
