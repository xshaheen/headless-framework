// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Jobs.Internal;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.Caching;

public sealed class CronExpressionCacheTests : TestBase
{
    [Fact]
    public async Task get_all_cron_job_expressions_without_cache_reads_database()
    {
        await using var fixture = await CronCacheFixture.CreateAsync();
        await fixture.SeedCronJobsAsync(_Cron("daily", "0 0 * * *"));
        var sut = fixture.CreateProvider();

        var result = await sut.GetAllCronJobExpressionsAsync(AbortToken);

        result.Should().ContainSingle().Which.Expression.Should().Be("0 0 * * *");
    }

    [Fact]
    public async Task get_all_cron_job_expressions_cache_hit_skips_database_factory()
    {
        await using var fixture = await CronCacheFixture.CreateAsync();
        var cache = new CacheHarness(CacheBehavior.ReturnCached)
        {
            CachedCronExpressions = [_Cron("cached", "*/5 * * * *")],
        };
        var sut = fixture.CreateProvider(cache.Cache);

        var result = await sut.GetAllCronJobExpressionsAsync(AbortToken);

        result.Should().ContainSingle().Which.Function.Should().Be("cached");
        cache.GetOrAddCalls.Should().Be(1);
        cache.FactoryCalls.Should().Be(0);
        cache.LastKey.Should().Be("jobs:cron:expressions");
        cache.LastOptions.Duration.Should().Be(TimeSpan.FromMinutes(10));
    }

    [Theory]
    [InlineData("miss", false, 1)]
    [InlineData("read-failure", false, 0)]
    [InlineData("write-failure", false, 1)]
    [InlineData("foreign-cancel", true, 0)] // OCE bound to a foreign/internal token fails open to the DB
    public async Task get_all_cron_job_expressions_miss_or_cache_failure_returns_database_result(
        string scenario,
        bool foreignCancel,
        int expectedFactoryCalls
    )
    {
        await using var fixture = await CronCacheFixture.CreateAsync();
        await fixture.SeedCronJobsAsync(_Cron("db", "0 */2 * * *"));
        var behavior = scenario switch
        {
            "miss" => CacheBehavior.InvokeFactory,
            "write-failure" => CacheBehavior.ThrowAfterFactory,
            _ => CacheBehavior.ThrowBeforeFactory,
        };
        var cache = new CacheHarness(behavior)
        {
            ReadException = foreignCancel
                ? new OperationCanceledException("cache store timeout")
                : new InvalidOperationException("cache read failed"),
        };
        var sut = fixture.CreateProvider(cache.Cache);

        var result = await sut.GetAllCronJobExpressionsAsync(AbortToken);

        result.Should().ContainSingle().Which.Function.Should().Be("db");
        cache.GetOrAddCalls.Should().Be(1);
        cache.FactoryCalls.Should().Be(expectedFactoryCalls);
    }

    [Theory]
    [InlineData("no-value")]
    [InlineData("null-value")]
    public async Task get_all_cron_job_expressions_authoritative_empty_cache_hit_returns_empty_without_database(
        string scenario
    )
    {
        await using var fixture = await CronCacheFixture.CreateAsync();
        await fixture.SeedCronJobsAsync(_Cron("db", "0 9 * * *"));
        var behavior = string.Equals(scenario, "no-value", StringComparison.Ordinal)
            ? CacheBehavior.ReturnNoValue
            : CacheBehavior.ReturnNullValue;
        var cache = new CacheHarness(behavior);
        var sut = fixture.CreateProvider(cache.Cache);

        var result = await sut.GetAllCronJobExpressionsAsync(AbortToken);

        // Contract (#6): a cache hit (NoValue or HasValue=true with Value=null) is authoritative and collapses to []
        // without re-querying the DB — providers must never persist a no-value/null cron entry.
        result.Should().BeEmpty();
        cache.FactoryCalls.Should().Be(0);
    }

    [Fact]
    public async Task get_all_cron_job_expressions_factory_failure_propagates_without_fallback()
    {
        var cache = new CacheHarness(CacheBehavior.InvokeFactory);
        // The factory (DB load) itself throwing is a real load failure, not a cache-layer failure: factoryFailed
        // suppresses the fail-open path so the error surfaces rather than being masked as an empty cron set.
        var sut = _CreateProviderWithoutDatabase(cache.Cache);

        var act = () => sut.GetAllCronJobExpressionsAsync(AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        cache.FactoryCalls.Should().Be(1);
    }

    [Fact]
    public async Task get_all_cron_job_expressions_caller_cancellation_propagates()
    {
        await using var fixture = await CronCacheFixture.CreateAsync();
        var cache = new CacheHarness(CacheBehavior.ThrowBeforeFactory)
        {
            ReadException = new OperationCanceledException("caller cancelled"),
        };
        var sut = fixture.CreateProvider(cache.Cache);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // The caller's own token is cancelled, so the cancellation is genuine and must propagate (no DB fallback).
        var act = () => sut.GetAllCronJobExpressionsAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task get_all_cron_job_expressions_cache_failure_after_caller_cancellation_leaves_the_database_alone()
    {
        var cache = new CacheHarness(CacheBehavior.ThrowBeforeFactory);
        var sut = _CreateProviderWithoutDatabase(cache.Cache);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Neither the cache failure nor the database failure behind it is news to a caller that has left.
        var act = () => sut.GetAllCronJobExpressionsAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task get_all_cron_job_expressions_cache_write_failure_after_caller_cancellation_returns_loaded_rows()
    {
        await using var fixture = await CronCacheFixture.CreateAsync();
        await fixture.SeedCronJobsAsync(_Cron("db", "0 */2 * * *"));
        using var cts = new CancellationTokenSource();
        var cache = new CacheHarness(CacheBehavior.ThrowAfterFactory) { BeforeWriteFailure = cts.Cancel };
        var sut = fixture.CreateProvider(cache.Cache);

        var result = await sut.GetAllCronJobExpressionsAsync(cts.Token);

        cts.IsCancellationRequested.Should().BeTrue();
        result.Should().ContainSingle().Which.Function.Should().Be("db");
    }

    [Fact]
    public async Task cron_job_writes_invalidate_registered_cache()
    {
        await using var fixture = await CronCacheFixture.CreateAsync();
        var cronJob = _Cron("db", "0 6 * * *");
        await fixture.SeedCronJobsAsync(cronJob);
        var cache = new CacheHarness();
        var sut = fixture.CreateProvider(cache.Cache);

        await sut.InsertCronJobsAsync([_Cron("new", "0 7 * * *")], AbortToken);
        cronJob.Expression = "0 8 * * *";
        await sut.UpdateCronJobsAsync([cronJob], AbortToken);
        await sut.RemoveCronJobsAsync([cronJob.Id], AbortToken);

        cache.RemovedKeys.Should().Equal("jobs:cron:expressions", "jobs:cron:expressions", "jobs:cron:expressions");
    }

    [Fact]
    public async Task cron_job_write_cache_invalidation_failure_is_best_effort()
    {
        await using var fixture = await CronCacheFixture.CreateAsync();
        var cache = new CacheHarness { RemoveException = new InvalidOperationException("cache remove failed") };
        var sut = fixture.CreateProvider(cache.Cache);

        var result = await sut.InsertCronJobsAsync([_Cron("new", "0 7 * * *")], AbortToken);

        result.Should().Be(1);
        cache.RemoveCalls.Should().Be(1);
    }

    [Fact]
    public async Task cron_seed_migration_rethrows_a_non_provider_duplicate_failure()
    {
        await using var fixture = await CronCacheFixture.CreateAsync();
        var conflicting = _Cron("different-function", "0 6 * * *");
        conflicting.Id = JobsSeedId.ForCronSeed(JobsSeedId.DefaultOwner, "new-seed");
        await fixture.SeedCronJobsAsync(conflicting);
        var sut = fixture.CreateProvider();

        var act = () =>
            sut.MigrateDefinedCronJobsAsync(
                JobsSeedId.DefaultOwner,
                [
                    CronSeedDefinition.ForCronFunction(
                        JobsSeedId.DefaultOwner,
                        "new-seed",
                        "0 7 * * *",
                        MissedRunPolicy.Coalesce,
                        JobsRecoveryDefaults.MissedRunGraceSeconds,
                        CronOverlapPolicy.Allow
                    ),
                ],
                AbortToken
            );

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    private static CronJobEntity _Cron(string function, string expression) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = function,
            Description = function,
            Expression = expression,
            Request = [],
        };

    private static JobsEfCorePersistenceProvider<
        JobsDbContext,
        TimeJobEntity,
        CronJobEntity
    > _CreateProviderWithoutDatabase(ICache cache)
    {
        var options = new DbContextOptionsBuilder<JobsDbContext>().UseSqlite("DataSource=:memory:").Options;
        var dbContextFactory = Substitute.For<IDbContextFactory<JobsDbContext>>();
        dbContextFactory.CreateDbContext().Returns(_ => throw new InvalidOperationException("database unavailable"));
        dbContextFactory
            .CreateDbContextAsync(AbortToken)
            .ReturnsForAnyArgs<Task<JobsDbContext>>(_ => throw new InvalidOperationException("database unavailable"));

        return _CreateProvider(dbContextFactory, options, cache);
    }

    private static JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity> _CreateProvider(
        IDbContextFactory<JobsDbContext> dbContextFactory,
        DbContextOptions<JobsDbContext> options,
        ICache? cache = null
    )
    {
        var ownerIdentity = new TestOwnerIdentity();
        var schedulerOptions = new SchedulerOptionsBuilder();
        var guidGenerator = new SequentialGuidGenerator(SequentialGuidType.Version7);

        return new(
            dbContextFactory,
            options,
            TimeProvider.System,
            guidGenerator,
            ownerIdentity,
            schedulerOptions,
            cache,
            new EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>(
                dbContextFactory,
                TimeProvider.System,
                guidGenerator,
                ownerIdentity,
                schedulerOptions
            ),
            NullLogger.Instance
        );
    }

    private sealed class CronCacheFixture : IDbContextFactory<JobsDbContext>, IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        private readonly DbContextOptions<JobsDbContext> _options;

        private CronCacheFixture(
            SqliteConnection connection,
            ServiceProvider services,
            DbContextOptions<JobsDbContext> options
        )
        {
            _connection = connection;
            _services = services;
            _options = options;
        }

        public static async Task<CronCacheFixture> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync(AbortToken);

            var services = new ServiceCollection()
                .AddEntityFrameworkSqlite()
                .AddSingleton(new JobsEfCoreOptionBuilder<TimeJobEntity, CronJobEntity>())
                .AddSingleton(new JobsStorageOptions())
                .AddSingleton(new JobsSqlDialect(SqliteDialect.Instance))
                .BuildServiceProvider();

            var options = new DbContextOptionsBuilder<JobsDbContext>()
                .UseSqlite(connection)
                .UseApplicationServiceProvider(services)
                .Options;

            var fixture = new CronCacheFixture(connection, services, options);
            await using var dbContext = fixture.CreateDbContext();
            await dbContext.Database.EnsureCreatedAsync(AbortToken);

            return fixture;
        }

        public JobsDbContext CreateDbContext() => new(_options);

        public JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity> CreateProvider(
            ICache? cache = null
        ) => _CreateProvider(this, _options, cache);

        public async Task SeedCronJobsAsync(params CronJobEntity[] cronJobs)
        {
            await using var dbContext = CreateDbContext();
            await dbContext.Set<CronJobEntity>().AddRangeAsync(cronJobs, AbortToken);
            await dbContext.SaveChangesAsync(AbortToken);
        }

        public async ValueTask DisposeAsync()
        {
            await _connection.DisposeAsync();
            await _services.DisposeAsync();
        }
    }

    private sealed class TestOwnerIdentity : IJobsOwnerIdentity
    {
        public string DisplayOwner => "test-node";

        public CancellationToken MembershipLostToken => CancellationToken.None;

        public CancellationToken GetMembershipLostToken(string? claimOwner) => MembershipLostToken;

        public ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);

        public bool TryGetStampOwner([NotNullWhen(true)] out string? owner)
        {
            owner = DisplayOwner;
            return true;
        }
    }

    private enum CacheBehavior
    {
        ReturnCached,
        InvokeFactory,
        ThrowBeforeFactory,
        ThrowAfterFactory,
        ReturnNoValue,
        ReturnNullValue,
    }

    private sealed class CacheHarness
    {
        private readonly CacheBehavior _behavior;

        public ICache Cache { get; } = Substitute.For<ICache>();

        public CronJobEntity[] CachedCronExpressions { get; init; } = [];

        public Exception ReadException { get; init; } = new InvalidOperationException("cache read failed");

        public Exception WriteException { get; init; } = new InvalidOperationException("cache write failed");

        /// <summary>Runs just before the cache write fails, for example to cancel the caller.</summary>
        public Action? BeforeWriteFailure { get; init; }

        public Exception? RemoveException { get; init; }

        public int GetOrAddCalls { get; private set; }

        public int FactoryCalls { get; private set; }

        public int RemoveCalls { get; private set; }

        public string? LastKey { get; private set; }

        public CacheEntryOptions LastOptions { get; private set; }

        public List<string> RemovedKeys { get; } = [];

        public CacheHarness(CacheBehavior behavior = CacheBehavior.InvokeFactory)
        {
            _behavior = behavior;
            Cache
                .GetOrAddAsync(
                    Arg.Any<string>(),
                    Arg.Any<Func<CancellationToken, ValueTask<CronJobEntity[]?>>>(),
                    Arg.Any<CacheEntryOptions>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                    _HandleGetOrAddAsync(
                        call.ArgAt<string>(0),
                        call.ArgAt<Func<CancellationToken, ValueTask<CronJobEntity[]?>>>(1),
                        call.ArgAt<CacheEntryOptions>(2),
                        call.ArgAt<CancellationToken>(3)
                    )
                );
            Cache.RemoveAsync(default!, AbortToken).ReturnsForAnyArgs(call => _HandleRemove(call.ArgAt<string>(0)));
            Cache.ExpireAsync(default!, AbortToken).ReturnsForAnyArgs(call => _HandleRemove(call.ArgAt<string>(0)));
        }

        private async ValueTask<CacheValue<CronJobEntity[]>> _HandleGetOrAddAsync(
            string key,
            Func<CancellationToken, ValueTask<CronJobEntity[]?>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken
        )
        {
            GetOrAddCalls++;
            LastKey = key;
            LastOptions = options;

            switch (_behavior)
            {
                case CacheBehavior.ReturnCached:
                    return new CacheValue<CronJobEntity[]>(CachedCronExpressions, hasValue: true);
                case CacheBehavior.ReturnNoValue:
                    return CacheValue<CronJobEntity[]>.NoValue;
                case CacheBehavior.ReturnNullValue:
                    return CacheValue<CronJobEntity[]>.Null;
                case CacheBehavior.ThrowBeforeFactory:
                    throw ReadException;
                default:
                    FactoryCalls++;
                    var value = await factory(cancellationToken).ConfigureAwait(false);
                    if (_behavior == CacheBehavior.ThrowAfterFactory)
                    {
                        BeforeWriteFailure?.Invoke();
                        throw WriteException;
                    }

                    return new CacheValue<CronJobEntity[]>(value, hasValue: true);
            }
        }

        private ValueTask<bool> _HandleRemove(string key)
        {
            RemoveCalls++;
            if (RemoveException is not null)
            {
                throw RemoveException;
            }

            RemovedKeys.Add(key);
            return ValueTask.FromResult(true);
        }
    }
}
