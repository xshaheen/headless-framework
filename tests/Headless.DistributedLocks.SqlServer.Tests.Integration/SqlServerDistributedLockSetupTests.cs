// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.SqlServer;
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
    [InlineData("", "prefix:", 30, 30)] // empty connection string
    [InlineData("Server=localhost;", "", 30, 30)] // empty prefix
    [InlineData("Server=localhost;", "prefix:", 0, 30)] // zero timeout
    [InlineData("Server=localhost;", "prefix:", -5, 30)] // negative timeout
    [InlineData("Server=localhost;", "prefix:", 30, 0)] // zero probe interval
    [InlineData("Server=localhost;", "prefix:", 30, -1)] // negative probe interval
    [InlineData("Server=localhost;", "prefix:", 30, 601)] // probe interval above ten minutes
    public void should_fail_validation_when_options_are_invalid(
        string connectionString,
        string keyPrefix,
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
                options.KeyPrefix = keyPrefix;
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
            [$"{SqlServerDistributedLockOptions.SectionPath}:KeyPrefix"] = "ignored:",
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
                options.KeyPrefix = "custom:";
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
        provider.GetRequiredService<IOptions<SqlServerDistributedLockOptions>>().Value.KeyPrefix.Should().Be("custom:");
    }

    [Theory]
    [InlineData("", 30)] // empty prefix
    [InlineData("   ", 30)] // whitespace prefix
    [InlineData("prefix:", 0)] // zero command timeout
    [InlineData("prefix:", -5)] // negative command timeout
    [InlineData("prefix:", 601)] // command timeout above ten minutes
    public void should_fail_validation_when_standalone_transaction_locks_options_are_invalid(
        string keyPrefix,
        int commandTimeoutSeconds
    )
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessSqlServerTransactionLocks();
        services.Configure<SqlServerDistributedLockOptions>(options =>
        {
            options.KeyPrefix = keyPrefix;
            options.CommandTimeout = TimeSpan.FromSeconds(commandTimeoutSeconds);
        });

        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<SqlServerDistributedLockOptions>>().Value;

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
        var act = () => services.AddHeadlessSqlServerTransactionLocks();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
    }

    [Fact]
    public async Task should_refuse_an_unknown_key_when_standalone_transaction_locks_read_the_section()
    {
        // given
        await using var provider = _BuildWithSection("KeyPrefixx", static services =>
            services.AddHeadlessSqlServerTransactionLocks()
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
                services.AddHeadlessSqlServerTransactionLocks();
            }

            services.AddHeadlessDistributedLocks(setup =>
                setup.UseSqlServer(options =>
                {
                    options.ConnectionString = "Server=localhost;Database=headless";
                    options.KeyPrefix = "";
                })
            );

            if (!standaloneFirst)
            {
                services.AddHeadlessSqlServerTransactionLocks();
            }
        });

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        var exception = (await act.Should().ThrowAsync<Exception>()).Which;
        exception.ToString().Should().Contain("KeyPrefix").And.NotContain(SqlServerDistributedLockOptions.SectionPath);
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
                .AddOptions<SqlServerDistributedLockOptions>()
                .BindSection(SqlServerDistributedLockOptions.SectionPath);

            if (standaloneFirst)
            {
                services.AddHeadlessSqlServerTransactionLocks();
            }

            services.AddHeadlessDistributedLocks(setup =>
                setup.UseSqlServer(options => options.ConnectionString = "Server=localhost;Database=headless")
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
                KeyValuePair.Create($"{SqlServerDistributedLockOptions.SectionPath}:{key}", (string?)"value"),
            ])
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        register(services);

        return services.BuildServiceProvider();
    }
}
