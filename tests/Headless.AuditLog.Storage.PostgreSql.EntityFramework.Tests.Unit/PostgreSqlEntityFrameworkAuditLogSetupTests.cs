// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class PostgreSqlEntityFrameworkAuditLogSetupTests : TestBase
{
    [Fact]
    public async Task should_register_the_storage_with_the_postgresql_retention_and_partitions()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<AuditDbContext>(_UseNpgsql);

        // when
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSqlEntityFramework<AuditDbContext>());
        await using var provider = services.BuildServiceProvider();

        // then - the purge passes the append-only trigger, and the partitions are kept, only through these two
        provider
            .GetRequiredService<IAuditLogRetention<AuditDbContext>>()
            .GetType()
            .Name.Should()
            .StartWith("PostgreSqlEfAuditLogRetention");
        provider
            .GetRequiredService<IAuditLogPartitions<AuditDbContext>>()
            .GetType()
            .Name.Should()
            .StartWith("PostgreSqlEfAuditLogPartitions");
        provider.GetRequiredService<IReadAuditLog<AuditDbContext>>().Should().NotBeNull();
    }

    [Fact]
    public async Task should_offer_one_partitions_seeder_by_its_public_name_beside_a_second_audited_context()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<AuditDbContext>(_UseNpgsql);
        services.AddDbContextFactory<SecondaryAuditDbContext>(_UseNpgsql);

        // when
        services.AddHeadlessAuditLog(setup =>
        {
            setup.UsePostgreSqlEntityFramework<AuditDbContext>();
            setup.AddAuditContext<SecondaryAuditDbContext>();
        });
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // then - the name is a contract: another seeder's DependsOn selects it
        SetupAuditLogPostgreSqlEntityFramework.PartitionsSeederName.Should().Be("AuditLogPartitions");
        scope
            .ServiceProvider.GetServices<ISeeder>()
            .Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be(SetupAuditLogPostgreSqlEntityFramework.PartitionsSeederName);
    }

    [Fact]
    public async Task should_run_the_partitions_target_before_the_retention_that_may_use_up_the_time()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<AuditDbContext>(_UseNpgsql);
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSqlEntityFramework<AuditDbContext>());
        await using var provider = services.BuildServiceProvider();

        // when
        var targets = await provider.GetRequiredService<IRetentionRunner>().ListTargetsAsync(AbortToken);

        // then
        targets
            .Should()
            .Equal(
                new RetentionTargetInfo { Name = "audit_log.partitions", IsEnabled = true },
                new RetentionTargetInfo { Name = "audit_log", IsEnabled = false }
            );
    }

    [Fact]
    public async Task should_add_no_partitions_target_or_seeder_to_the_provider_neutral_storage()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<AuditDbContext>(_UseNpgsql);

        // when
        services.AddHeadlessAuditLog(setup => setup.UseEntityFramework<AuditDbContext>());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var targets = await provider.GetRequiredService<IRetentionRunner>().ListTargetsAsync(AbortToken);

        // then
        targets.Should().Equal(new RetentionTargetInfo { Name = "audit_log", IsEnabled = false });
        scope.ServiceProvider.GetServices<ISeeder>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task should_drop_nothing_when_the_period_and_its_margin_reach_past_the_first_instant(
        int minutesAfterTheFirstInstant
    )
    {
        // given - a context that cannot connect, so a call that reaches the database fails
        var clock = new FakeTimeProvider(DateTimeOffset.MinValue.AddMinutes(minutesAfterTheFirstInstant));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddDbContextFactory<AuditDbContext>(_UseNpgsql);
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSqlEntityFramework<AuditDbContext>());
        await using var provider = services.BuildServiceProvider();

        // when
        var dropped = await provider
            .GetRequiredService<IAuditLogPartitions<AuditDbContext>>()
            .DropExpiredAsync(TimeSpan.FromMinutes(1), AbortToken);

        // then
        dropped.Should().Be(0);
    }

    [Fact]
    public async Task should_refuse_a_retention_period_that_is_not_positive_before_reaching_the_database()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<AuditDbContext>(_UseNpgsql);
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSqlEntityFramework<AuditDbContext>());
        await using var provider = services.BuildServiceProvider();
        var partitions = provider.GetRequiredService<IAuditLogPartitions<AuditDbContext>>();

        // when
        var act = () => partitions.DropExpiredAsync(TimeSpan.Zero, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_pass_the_startup_check_for_a_context_on_postgresql()
    {
        // given
        var services = new ServiceCollection();
        services.AddDbContextFactory<AuditDbContext>(_UseNpgsql);
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSqlEntityFramework<AuditDbContext>());

        // when
        var failures = await _RunStartupValidatorsAsync(services);

        // then
        failures.Should().NotContain(failure => failure is InvalidOperationException);
    }

    [Fact]
    public async Task should_refuse_startup_when_the_provider_neutral_registration_is_used_on_postgresql()
    {
        // given - that registration purges without passing the append-only trigger and keeps no partitions
        var services = new ServiceCollection();
        services.AddDbContextFactory<AuditDbContext>(_UseNpgsql);
        services.AddHeadlessAuditLog(setup => setup.UseEntityFramework<AuditDbContext>());

        // when
        var failures = await _RunStartupValidatorsAsync(services);

        // then - the failure names the registration to use
        failures
            .OfType<InvalidOperationException>()
            .Should()
            .ContainSingle()
            .Which.Message.Should()
            .Contain("UsePostgreSqlEntityFramework<TContext>()")
            .And.Contain("Headless.AuditLog.Storage.PostgreSql.EntityFramework");
    }

    [Fact]
    public async Task should_refuse_startup_when_the_context_runs_on_another_database()
    {
        // given
        var services = new ServiceCollection();
        services.AddDbContextFactory<AuditDbContext>(options => options.UseSqlite("Data Source=:memory:"));
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSqlEntityFramework<AuditDbContext>());

        // when
        var failures = await _RunStartupValidatorsAsync(services);

        // then
        failures
            .OfType<InvalidOperationException>()
            .Should()
            .ContainSingle()
            .Which.Message.Should()
            .Contain("Microsoft.EntityFrameworkCore.Sqlite")
            .And.Contain("UseEntityFramework<TContext>()");
    }

    [Fact]
    public async Task should_support_add_audit_context_alongside_postgresql_ef_without_duplicating_partitions_or_retention()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<AuditDbContext>(_UseNpgsql);
        services.AddDbContextFactory<SecondaryAuditDbContext>(_UseNpgsql);

        // when
        services.AddHeadlessAuditLog(setup =>
        {
            setup.UsePostgreSqlEntityFramework<AuditDbContext>();
            setup.AddAuditContext<SecondaryAuditDbContext>();
        });
        await using var provider = services.BuildServiceProvider();

        // then
        provider.GetService<IReadAuditLog<SecondaryAuditDbContext>>().Should().NotBeNull();
        provider.GetService<IAuditLogRetention<SecondaryAuditDbContext>>().Should().BeNull();
        provider.GetService<IAuditLogPartitions<SecondaryAuditDbContext>>().Should().BeNull();

        var failures = await _RunStartupValidatorsAsync(services);
        failures.Should().NotContain(failure => failure is InvalidOperationException);
    }

    private static void _UseNpgsql(DbContextOptionsBuilder options)
    {
        // Never opened: the checks read the provider name from the options.
        options.UseNpgsql("Host=localhost;Database=audit");
    }

    private static async Task<List<Exception>> _RunStartupValidatorsAsync(ServiceCollection services)
    {
        await using var provider = services.BuildServiceProvider();
        var failures = new List<Exception>();

        foreach (var validator in provider.GetServices<IHeadlessStartupValidator>())
        {
            try
            {
                await validator.ValidateAsync(AbortToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failures.Add(exception);
            }
        }

        return failures;
    }

    private sealed class AuditDbContext(DbContextOptions<AuditDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessAuditLog(
                new AuditLogStorageOptions(),
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
        }
    }

    private sealed class SecondaryAuditDbContext(DbContextOptions<SecondaryAuditDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessAuditLog(
                new AuditLogStorageOptions(),
                HeadlessStorageNaming.ForProvider(Database.ProviderName)
            );
        }
    }
}
