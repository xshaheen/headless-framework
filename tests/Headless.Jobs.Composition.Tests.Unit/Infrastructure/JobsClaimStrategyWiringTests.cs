// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.Infrastructure;

public sealed class JobsClaimStrategyWiringTests : TestBase
{
    [Fact]
    public void portable_claims_resolve_the_ef_cas_strategy()
    {
        var builder = new JobsEfCoreOptionBuilder();
        builder.UsePortableClaims(SqliteDialect.Instance);

        using var provider = _BuildProvider(builder);

        provider.GetRequiredService<JobsSqlDialect>().Dialect.Should().BeSameAs(SqliteDialect.Instance);

        provider
            .GetRequiredService<IJobsClaimStrategy>()
            .Should()
            .BeOfType<EfCoreCasJobsClaimStrategy<TestJobsDbContext>>();
    }

    [Fact]
    public void a_context_requires_an_explicit_claim_strategy()
    {
        var build = () => _BuildProvider(new JobsEfCoreOptionBuilder());

        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*UsePortableClaims*UsePostgreSqlClaims*UseSqlServerClaims*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void portable_and_native_claims_cannot_override_each_other(bool nativeFirst)
    {
        var builder = new JobsEfCoreOptionBuilder();

        var configure = () =>
            nativeFirst
                ? builder.UseSqlServerClaims().UsePortableClaims(SqliteDialect.Instance)
                : builder.UsePortableClaims(SqliteDialect.Instance).UsePostgreSqlClaims();

        configure.Should().Throw<InvalidOperationException>().WithMessage("*already configured*");
    }

    [Fact]
    public void configured_native_strategy_replaces_the_default()
    {
        var builder = new JobsEfCoreOptionBuilder();
        // SqlServer: resolving the pair must also resolve the backend-keyed GUID generator the provider declared.
        builder.UseClaimStrategy(typeof(FakeJobsClaimStrategy<>), SequentialGuidType.SqlServer, SqliteDialect.Instance);

        using var provider = _BuildProvider(builder);

        provider
            .GetRequiredService<IJobsClaimStrategy>()
            .Should()
            .BeOfType<CompatibleJobsClaimStrategy<TestJobsDbContext>>();
    }

    [Fact]
    public void configuring_two_native_strategies_fails_deterministically()
    {
        var builder = new JobsEfCoreOptionBuilder();
        builder.UseClaimStrategy(typeof(FakeJobsClaimStrategy<>), SequentialGuidType.SqlServer, SqliteDialect.Instance);

        var act = () =>
            builder.UseClaimStrategy(
                typeof(SecondFakeJobsClaimStrategy<>),
                SequentialGuidType.Version7,
                SqliteDialect.Instance
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*already configured*Select exactly one database claim strategy*");
    }

    [Fact]
    public async Task filtered_jobs_model_uses_cas_strategy()
    {
        var native = new CountingJobsClaimStrategy();
        var cas = new CountingJobsClaimStrategy();
        var strategy = _CreateCompatibleStrategy<FilteredJobsDbContext>(native, cas);

        await strategy.ClaimTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);

        native.Calls.Should().Be(0);
        cas.Calls.Should().Be(1);
    }

    [Fact]
    public async Task discriminator_sensitive_jobs_model_uses_cas_strategy()
    {
        var native = new CountingJobsClaimStrategy();
        var cas = new CountingJobsClaimStrategy();
        var strategy = _CreateCompatibleStrategy<DiscriminatedJobsDbContext>(native, cas);

        await strategy.ClaimTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);

        native.Calls.Should().Be(0);
        cas.Calls.Should().Be(1);
    }

    [Fact]
    public async Task unfiltered_jobs_model_uses_native_strategy()
    {
        var native = new CountingJobsClaimStrategy();
        var cas = new CountingJobsClaimStrategy();
        var strategy = _CreateCompatibleStrategy<PlainJobsDbContext>(native, cas);

        await strategy.ClaimTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);

        native.Calls.Should().Be(1);
        cas.Calls.Should().Be(0);
    }

    private static ServiceProvider _BuildProvider(JobsEfCoreOptionBuilder builder)
    {
        ServiceBuilder.UseJobsDbContext<TestJobsDbContext>(builder, options =>
            options.UseSqlite("Data Source=:memory:")
        );

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IJobsOwnerIdentity>());
        services.AddSingleton(new SchedulerOptionsBuilder());
        builder.ConfigureServices(services);

        return services.BuildServiceProvider();
    }

    private static CompatibleJobsClaimStrategy<TDbContext> _CreateCompatibleStrategy<TDbContext>(
        IJobsClaimStrategy native,
        IJobsClaimStrategy cas
    )
        where TDbContext : DbContext
    {
        var options = new DbContextOptionsBuilder<TDbContext>().UseSqlite("Data Source=:memory:").Options;
        var factory = new TestDbContextFactory<TDbContext>(options);
        return new(factory, native, cas, NullLogger<CompatibleJobsClaimStrategy<TDbContext>>.Instance);
    }

    private sealed class TestJobsDbContext(DbContextOptions<TestJobsDbContext> options) : JobsDbContext(options);

    private sealed class FilteredJobsDbContext(DbContextOptions<FilteredJobsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _ConfigureJobsModel(modelBuilder);
            modelBuilder.Entity<TimeJobEntity>().HasQueryFilter(x => x.Function != "excluded");
        }
    }

    private sealed class DiscriminatedJobsDbContext(DbContextOptions<DiscriminatedJobsDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _ConfigureJobsModel(modelBuilder);
            modelBuilder
                .Entity<TimeJobEntity>()
                .HasDiscriminator<string>("JobKind")
                .HasValue<TimeJobEntity>("standard")
                .HasValue<SpecialTimeJob>("special");
        }
    }

    private sealed class PlainJobsDbContext(DbContextOptions<PlainJobsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            _ConfigureJobsModel(modelBuilder);
        }
    }

    private static void _ConfigureJobsModel(ModelBuilder modelBuilder)
    {
        // The lease is a complex value EF cannot map by convention, so even a minimal model maps it the way the Jobs
        // configurations do.
        modelBuilder.Entity<TimeJobEntity>().HasKey(x => x.Id);
        modelBuilder.Entity<TimeJobEntity>().HasRowLease(x => x.Lease);
        modelBuilder.Entity<CronJobEntity>().HasKey(x => x.Id);
        modelBuilder.Entity<CronJobOccurrenceEntity>().HasKey(x => x.Id);
        modelBuilder.Entity<CronJobOccurrenceEntity>().HasRowLease(x => x.Lease);
    }

    private sealed class SpecialTimeJob : TimeJobEntity;

    private sealed class TestDbContextFactory<TDbContext>(DbContextOptions<TDbContext> options)
        : IDbContextFactory<TDbContext>
        where TDbContext : DbContext
    {
        public TDbContext CreateDbContext()
        {
            return (TDbContext)Activator.CreateInstance(typeof(TDbContext), options)!;
        }
    }

    private sealed class CountingJobsClaimStrategy : IJobsClaimStrategy
    {
        public int Calls { get; private set; }

        public IAsyncEnumerable<TimeJobEntity> ClaimTimeJobsAsync(
            TimeJobEntity[] timeJobs,
            CancellationToken cancellationToken
        )
        {
            return _Count<TimeJobEntity>();
        }

        public IAsyncEnumerable<TimeJobEntity> ClaimTimedOutTimeJobsAsync(CancellationToken cancellationToken)
        {
            return _Count<TimeJobEntity>();
        }

        public IAsyncEnumerable<CronJobOccurrenceEntity> ClaimCronJobOccurrencesAsync(
            (DateTimeOffset Key, JobManagerDispatchContext[] Items) cronJobOccurrences,
            CancellationToken cancellationToken
        )
        {
            return _Count<CronJobOccurrenceEntity>();
        }

        public IAsyncEnumerable<CronJobOccurrenceEntity> ClaimTimedOutCronJobOccurrencesAsync(
            CancellationToken cancellationToken
        )
        {
            return _Count<CronJobOccurrenceEntity>();
        }

        private async IAsyncEnumerable<T> _Count<T>()
        {
            Calls++;
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }
    }

    private class FakeJobsClaimStrategy<TDbContext> : IJobsClaimStrategy
        where TDbContext : DbContext
    {
        public IAsyncEnumerable<TimeJobEntity> ClaimTimeJobsAsync(
            TimeJobEntity[] timeJobs,
            CancellationToken cancellationToken
        )
        {
            return _Empty<TimeJobEntity>();
        }

        public IAsyncEnumerable<TimeJobEntity> ClaimTimedOutTimeJobsAsync(CancellationToken cancellationToken)
        {
            return _Empty<TimeJobEntity>();
        }

        public IAsyncEnumerable<CronJobOccurrenceEntity> ClaimCronJobOccurrencesAsync(
            (DateTimeOffset Key, JobManagerDispatchContext[] Items) cronJobOccurrences,
            CancellationToken cancellationToken
        )
        {
            return _Empty<CronJobOccurrenceEntity>();
        }

        public IAsyncEnumerable<CronJobOccurrenceEntity> ClaimTimedOutCronJobOccurrencesAsync(
            CancellationToken cancellationToken
        )
        {
            return _Empty<CronJobOccurrenceEntity>();
        }

        private static async IAsyncEnumerable<T> _Empty<T>()
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }
    }

    private sealed class SecondFakeJobsClaimStrategy<TDbContext> : FakeJobsClaimStrategy<TDbContext>
        where TDbContext : DbContext;
}
