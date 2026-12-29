// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.Hosting.Schema;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

public sealed class PostgreSqlDistributedLockSetupTests : TestBase
{
    [Fact]
    public async Task should_register_mutex_and_reader_writer_providers()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup.UsePostgreSql(options =>
            {
                options.ConnectionString = "Host=localhost;Database=headless";
                options.EnablePushWakeup = false;
            })
        );

        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IDistributedLock>().Should().BeOfType<ConnectionScopedDistributedLock>();
        provider.GetRequiredService<IDistributedReadWriteLock>().Should().BeOfType<ConnectionScopedReadWriteLock>();
    }

    [Theory]
    [InlineData("", 100, 30, 30)] // empty connection string (and null DataSource)
    [InlineData("Host=localhost;", 0, 30, 30)] // zero polling fallback
    [InlineData("Host=localhost;", 100, 0, 30)] // zero command timeout
    [InlineData("Host=localhost;", 100, 30, -5)] // negative keep alive
    [InlineData("Host=localhost;", 100, 30, 86401)] // keep alive over 1 day
    public void should_fail_validation_when_options_are_invalid(
        string connectionString,
        int pollingFallbackMs,
        int commandTimeoutSeconds,
        int keepAliveSeconds
    )
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup.UsePostgreSql(options =>
            {
                options.ConnectionString = connectionString;
                options.PollingFallback = TimeSpan.FromMilliseconds(pollingFallbackMs);
                options.CommandTimeout = TimeSpan.FromSeconds(commandTimeoutSeconds);
                options.KeepAlive = TimeSpan.FromSeconds(keepAliveSeconds);
            })
        );

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<PostgreSqlDistributedLockOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task should_leave_application_data_source_slot_to_the_application()
    {
        // given
        await using var appDataSource = NpgsqlDataSource.Create("Host=app-db;Database=app");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup.UsePostgreSql(options =>
            {
                options.ConnectionString = "Host=lock-db;Database=locks";
                options.EnablePushWakeup = false;
            })
        );

        // when - Npgsql.DependencyInjection's AddNpgsqlDataSource registers with TryAdd
        services.TryAddSingleton(appDataSource);
        await using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<NpgsqlDataSource>().Should().BeSameAs(appDataSource);
    }

    [Fact]
    public async Task should_register_only_transaction_locks_when_called_standalone()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessPostgreSqlTransactionLocks();

        await using var provider = services.BuildServiceProvider();

        // then — registers IUnitOfWorkTransactionLocks without making PostgreSQL the lease provider or adding schema work
        provider
            .GetRequiredService<IUnitOfWorkTransactionLocks>()
            .Should()
            .BeOfType<PostgreSqlUnitOfWorkTransactionLocks>();
        provider.GetService<IDistributedLock>().Should().BeNull();
        provider.GetService<IDistributedReadWriteLock>().Should().BeNull();
        provider.GetService<PostgresLockDataSource>().Should().BeNull();
        provider.GetService<IReleaseSignal>().Should().BeNull();
        provider.GetServices<SchemaContribution>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_compose_standalone_transaction_locks_with_use_postgresql_in_either_order(
        bool standaloneFirst
    )
    {
        // given
        using var configuration = new ConfigurationManager
        {
            [$"{PostgreSqlDistributedLockOptions.SectionPath}:CommandTimeout"] = "invalid",
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);

        if (standaloneFirst)
        {
            services.AddHeadlessPostgreSqlTransactionLocks();
        }

        services.AddHeadlessDistributedLocks(setup =>
            setup.UsePostgreSql(options =>
            {
                options.ConnectionString = "Host=localhost;Database=headless";
                options.CommandTimeout = TimeSpan.FromSeconds(45);
                options.EnablePushWakeup = false;
            })
        );

        if (!standaloneFirst)
        {
            services.AddHeadlessPostgreSqlTransactionLocks();
        }

        await using var provider = services.BuildServiceProvider();

        // then — one feature registration, provider options preserved
        services.Count(d => d.ServiceType == typeof(IUnitOfWorkTransactionLocks)).Should().Be(1);
        provider
            .GetRequiredService<IUnitOfWorkTransactionLocks>()
            .Should()
            .BeOfType<PostgreSqlUnitOfWorkTransactionLocks>();
        provider.GetRequiredService<IDistributedLock>().Should().BeOfType<ConnectionScopedDistributedLock>();
        provider
            .GetRequiredService<IOptions<PostgreSqlDistributedLockOptions>>()
            .Value.CommandTimeout.Should()
            .Be(TimeSpan.FromSeconds(45));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_stop_a_host_with_only_transaction_locks_when_the_shared_key_prefix_is_empty(
        string keyPrefix
    )
    {
        // given
        await using var provider = _BuildWithConfiguration(
            services => services.AddHeadlessPostgreSqlTransactionLocks(),
            ($"{DistributedLockOptions.SectionPath}:KeyPrefix", keyPrefix)
        );

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*KeyPrefix*");
    }

    [Fact]
    public void should_throw_when_another_transaction_locks_provider_is_already_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IUnitOfWorkTransactionLocks>());

        // when
        var act = () => services.AddHeadlessPostgreSqlTransactionLocks();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
    }

    [Fact]
    public async Task should_round_sub_second_keep_alive_up_to_one_second_on_data_source()
    {
        // given
        var options = new PostgreSqlDistributedLockOptions
        {
            ConnectionString = "Host=localhost;Database=headless",
            KeepAlive = TimeSpan.FromMilliseconds(500),
        };

        // when
        await using var dataSource = PostgresDataSourceFactory.CreateDataSource(options);

        // then
        new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).KeepAlive.Should().Be(1);
    }

    [Fact]
    public void should_compute_acquire_command_timeout_above_lock_wait_and_unbounded_for_infinite()
    {
        PostgreSqlDistributedLock.GetAcquireCommandTimeoutSeconds(Timeout.InfiniteTimeSpan, 30).Should().Be(0);
        PostgreSqlDistributedLock.GetAcquireCommandTimeoutSeconds(TimeSpan.Zero, 15).Should().Be(15);
        PostgreSqlDistributedLock
            .GetAcquireCommandTimeoutSeconds(TimeSpan.FromSeconds(30), 30)
            .Should()
            .BeGreaterThan(30);
        PostgreSqlDistributedLock.GetAcquireCommandTimeoutSeconds(TimeSpan.MaxValue, 30).Should().Be(int.MaxValue);
    }

    private static ServiceProvider _BuildWithConfiguration(
        Action<IServiceCollection> register,
        params (string Key, string Value)[] settings
    )
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create(setting.Key, (string?)setting.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        register(services);

        return services.BuildServiceProvider();
    }
}
