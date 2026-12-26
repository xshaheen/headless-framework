// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.SqlServer;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SqlServerDistributedLockSetupTests : TestBase
{
    [Fact]
    public async Task should_register_mutex_and_reader_writer_providers()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup.UseSqlServer(options =>
            {
                options.ConnectionString = "Server=localhost;Database=headless;User Id=sa;Password=Password1!";
                options.EnableFencing = false;
            })
        );

        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IDistributedLock>().Should().BeOfType<ConnectionScopedDistributedLock>();
        provider.GetRequiredService<IDistributedReadWriteLock>().Should().BeOfType<ConnectionScopedReadWriteLock>();
        provider.GetRequiredService<IConnectionScopedLockStorage>().BlocksServerSide.Should().BeFalse();
    }

    /// <summary>
    /// The storage does not block server-side (<c>sp_getapplock</c> is issued with a zero <c>@LockTimeout</c>),
    /// so the provider's retry loop is the wait path and its release signal is the only thing pacing it. A
    /// no-op signal would spin that loop with zero delay, opening a pooled connection per iteration for the
    /// whole acquire timeout.
    /// </summary>
    [Fact]
    public async Task should_register_a_release_signal_that_honours_the_polling_fallback()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup.UseSqlServer(options =>
            {
                options.ConnectionString = "Server=localhost;Database=headless;User Id=sa;Password=Password1!";
                options.EnableFencing = false;
            })
        );

        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IReleaseSignal>().Should().BeOfType<PollingReleaseSignal>();
    }

    [Theory]
    [InlineData("", 30, 30)] // empty connection string
    [InlineData("Server=localhost;", 0, 30)] // zero timeout
    [InlineData("Server=localhost;", -5, 30)] // negative timeout
    [InlineData("Server=localhost;", 30, 0)] // zero probe interval
    [InlineData("Server=localhost;", 30, -1)] // negative probe interval
    [InlineData("Server=localhost;", 30, 601)] // probe interval above ten minutes
    public void should_fail_validation_when_options_are_invalid(
        string connectionString,
        int commandTimeoutSeconds,
        int probeIntervalSeconds
    )
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup.UseSqlServer(options =>
            {
                options.ConnectionString = connectionString;
                options.CommandTimeout = TimeSpan.FromSeconds(commandTimeoutSeconds);
                options.ConnectionProbeInterval = TimeSpan.FromSeconds(probeIntervalSeconds);
            })
        );

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<SqlServerDistributedLockOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("invalid schema name!")]
    [InlineData("")]
    public void should_fail_validation_when_storage_schema_is_not_a_sql_server_identifier(string schema)
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureStorage(storage => storage.Schema = schema)
                .UseSqlServer(options => options.ConnectionString = "Server=localhost;")
        );

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<DistributedLocksStorageOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task should_register_only_transaction_locks_when_called_standalone()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessSqlServerTransactionLocks();

        await using var provider = services.BuildServiceProvider();

        // then — registers IUnitOfWorkTransactionLocks without making SQL Server the lease provider or adding schema work
        provider
            .GetRequiredService<IUnitOfWorkTransactionLocks>()
            .Should()
            .BeOfType<SqlServerUnitOfWorkTransactionLocks>();
        provider.GetService<IDistributedLock>().Should().BeNull();
        provider.GetService<IDistributedReadWriteLock>().Should().BeNull();
        provider.GetService<IReleaseSignal>().Should().BeNull();
        provider.GetServices<SchemaContribution>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_compose_standalone_transaction_locks_with_use_sql_server_in_either_order(
        bool standaloneFirst
    )
    {
        // given
        using var configuration = new ConfigurationManager
        {
            [$"{SqlServerDistributedLockOptions.SectionPath}:CommandTimeout"] = "invalid",
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);

        if (standaloneFirst)
        {
            services.AddHeadlessSqlServerTransactionLocks();
        }

        services.AddHeadlessDistributedLocks(setup =>
            setup.UseSqlServer(options =>
            {
                options.ConnectionString = "Server=localhost;Database=headless;User Id=sa;Password=Password1!";
                options.CommandTimeout = TimeSpan.FromSeconds(45);
                options.EnableFencing = false;
            })
        );

        if (!standaloneFirst)
        {
            services.AddHeadlessSqlServerTransactionLocks();
        }

        await using var provider = services.BuildServiceProvider();

        // then — one feature registration, provider options preserved
        services.Count(d => d.ServiceType == typeof(IUnitOfWorkTransactionLocks)).Should().Be(1);
        provider
            .GetRequiredService<IUnitOfWorkTransactionLocks>()
            .Should()
            .BeOfType<SqlServerUnitOfWorkTransactionLocks>();
        provider.GetRequiredService<IDistributedLock>().Should().BeOfType<ConnectionScopedDistributedLock>();
        provider
            .GetRequiredService<IOptions<SqlServerDistributedLockOptions>>()
            .Value.CommandTimeout.Should()
            .Be(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task should_read_the_command_timeout_from_the_provider_section_when_only_transaction_locks_are_registered()
    {
        // given
        await using var provider = _BuildWithConfiguration(
            services => services.AddHeadlessSqlServerTransactionLocks(),
            ($"{SqlServerDistributedLockOptions.SectionPath}:CommandTimeout", "00:00:45")
        );

        // then
        provider
            .GetRequiredService<IOptions<SqlServerDistributedLockOptions>>()
            .Value.CommandTimeout.Should()
            .Be(TimeSpan.FromSeconds(45));
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:05")]
    [InlineData("00:10:01")] // above ten minutes
    public async Task should_stop_a_host_with_only_transaction_locks_when_the_configured_command_timeout_is_out_of_range(
        string commandTimeout
    )
    {
        // given
        await using var provider = _BuildWithConfiguration(
            services => services.AddHeadlessSqlServerTransactionLocks(),
            ($"{SqlServerDistributedLockOptions.SectionPath}:CommandTimeout", commandTimeout)
        );

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*CommandTimeout*");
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
            services => services.AddHeadlessSqlServerTransactionLocks(),
            ($"{DistributedLockOptions.SectionPath}:KeyPrefix", keyPrefix)
        );

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*KeyPrefix*");
    }

    [Theory]
    [InlineData(null, null, "DistributedLocks", "DistributedLocksFence_distributed_lock")]
    [InlineData(null, "wt1", "DistributedLocks", "DistributedLocksFence_distributed_lock")]
    [InlineData("billing:", null, "DistributedLocks:DistributedLocksFence_billing", "DistributedLocksFence_billing")]
    [InlineData("billing:", "wt1", "DistributedLocks:DistributedLocksFence_billing", "DistributedLocksFence_billing")]
    public async Task should_name_the_fence_sequence_and_its_history_row_with_the_shared_key_prefix(
        string? keyPrefix,
        string? hostPrefix,
        string expectedFeature,
        string expectedSequence
    )
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        if (hostPrefix is not null)
        {
            services.ConfigureHeadlessPrefix(hostPrefix);
        }

        services.AddHeadlessDistributedLocks(setup =>
        {
            if (keyPrefix is not null)
            {
                setup.ConfigureOptions(options => options.KeyPrefix = keyPrefix);
            }

            setup.UseSqlServer("Server=localhost;Database=headless");
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var contribution = provider.GetServices<SchemaContribution>().Single();

        // then
        contribution.Feature.Should().Be(expectedFeature);
        contribution.Objects.Should().Equal(SchemaObject.Sequence(expectedSequence));
    }

    [Fact]
    public void should_throw_when_another_transaction_locks_provider_is_already_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IUnitOfWorkTransactionLocks>());

        // when
        var act = () => services.AddHeadlessSqlServerTransactionLocks();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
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
