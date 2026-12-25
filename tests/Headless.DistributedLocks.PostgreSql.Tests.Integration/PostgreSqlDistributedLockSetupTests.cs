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
    [InlineData("", "prefix:", 100, 30, 30)] // empty connection string (and null DataSource)
    [InlineData("Host=localhost;", "", 100, 30, 30)] // empty prefix
    [InlineData("Host=localhost;", "prefix:", 0, 30, 30)] // zero polling fallback
    [InlineData("Host=localhost;", "prefix:", 100, 0, 30)] // zero command timeout
    [InlineData("Host=localhost;", "prefix:", 100, 30, -5)] // negative keep alive
    public void should_fail_validation_when_options_are_invalid(
        string connectionString,
        string keyPrefix,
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
                options.KeyPrefix = keyPrefix;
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
            [$"{PostgreSqlDistributedLockOptions.SectionPath}:KeyPrefix"] = "ignored:",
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
                options.KeyPrefix = "custom:";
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
            .Value.KeyPrefix.Should()
            .Be("custom:");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_fail_validation_when_standalone_transaction_locks_key_prefix_is_empty(string keyPrefix)
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessPostgreSqlTransactionLocks();
        services.Configure<PostgreSqlDistributedLockOptions>(options => options.KeyPrefix = keyPrefix);

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<PostgreSqlDistributedLockOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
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
    public async Task should_refuse_an_unknown_key_when_standalone_transaction_locks_read_the_section()
    {
        // given
        await using var provider = _BuildWithSection("KeyPrefixx", static services =>
            services.AddHeadlessPostgreSqlTransactionLocks()
        );

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage("*Did you mean \"KeyPrefix\"?");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_name_the_section_when_the_provider_is_configured_in_code(bool standaloneFirst)
    {
        // given: the provider's delegate owns the options, so nothing reads the section
        await using var provider = _BuildWithSection("KeyPrefixx", services =>
        {
            if (standaloneFirst)
            {
                services.AddHeadlessPostgreSqlTransactionLocks();
            }

            services.AddHeadlessDistributedLocks(setup =>
                setup.UsePostgreSql(options =>
                {
                    options.ConnectionString = "Host=localhost;Database=headless";
                    options.KeyPrefix = "";
                })
            );

            if (!standaloneFirst)
            {
                services.AddHeadlessPostgreSqlTransactionLocks();
            }
        });

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        var exception = (await act.Should().ThrowAsync<Exception>()).Which;
        exception.ToString().Should().Contain("KeyPrefix").And.NotContain(PostgreSqlDistributedLockOptions.SectionPath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_refuse_an_unknown_key_when_the_application_binds_the_section_itself(bool standaloneFirst)
    {
        // given: the provider's delegate runs after the application's own binding, which still reads the section
        await using var provider = _BuildWithSection("KeyPrefixx", services =>
        {
            services
                .AddOptions<PostgreSqlDistributedLockOptions>()
                .BindSection(PostgreSqlDistributedLockOptions.SectionPath);

            if (standaloneFirst)
            {
                services.AddHeadlessPostgreSqlTransactionLocks();
            }

            services.AddHeadlessDistributedLocks(setup =>
                setup.UsePostgreSql(options => options.ConnectionString = "Host=localhost;Database=headless")
            );
        });

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage("*Did you mean \"KeyPrefix\"?");
    }

    private static ServiceProvider _BuildWithSection(string key, Action<IServiceCollection> register)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([
                KeyValuePair.Create($"{PostgreSqlDistributedLockOptions.SectionPath}:{key}", (string?)"value"),
            ])
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        register(services);

        return services.BuildServiceProvider();
    }
}
