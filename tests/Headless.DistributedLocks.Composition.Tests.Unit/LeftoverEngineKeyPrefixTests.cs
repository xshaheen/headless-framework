// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.DistributedLocks.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// Earlier versions read a <c>KeyPrefix</c> from the section of the database engine. One left there has to stop every
/// host that read it, because its locks would otherwise change their names without a sign.
/// </summary>
public sealed class LeftoverEngineKeyPrefixTests : TestBase
{
    private const string _PostgreSqlConnection = "Host=localhost;Database=headless";
    private const string _SqlServerConnection = "Server=localhost;Database=headless";

    public enum Engine
    {
        PostgreSql,
        SqlServer,
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    public async Task should_stop_the_start_when_the_host_takes_only_transaction_locks(Engine engine)
    {
        var failures = await _StartAsync(engine, services => _AddTransactionLocks(services, engine));

        failures.Should().Equal(_Unknown(engine));
    }

    [Theory]
    [InlineData(Engine.PostgreSql, true)]
    [InlineData(Engine.PostgreSql, false)]
    [InlineData(Engine.SqlServer, true)]
    [InlineData(Engine.SqlServer, false)]
    public async Task should_stop_the_start_when_transaction_locks_stand_beside_another_provider(
        Engine engine,
        bool transactionLocksFirst
    )
    {
        var failures = await _StartAsync(engine, services =>
        {
            if (transactionLocksFirst)
            {
                _AddTransactionLocks(services, engine);
            }

            services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());

            if (!transactionLocksFirst)
            {
                _AddTransactionLocks(services, engine);
            }
        });

        failures.Should().Equal(_Unknown(engine));
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    public async Task should_stop_the_start_when_the_provider_reads_its_section(Engine engine)
    {
        var failures = await _StartAsync(engine, services =>
            services.AddHeadlessDistributedLocks(setup =>
            {
                if (engine is Engine.PostgreSql)
                {
                    setup.UsePostgreSql();
                }
                else
                {
                    setup.UseSqlServer();
                }
            })
        );

        failures.Should().Equal(_Unknown(engine));
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    public async Task should_start_when_code_configures_the_provider(Engine engine)
    {
        // given: no version read the section on such a host
        var failures = await _StartAsync(engine, services =>
        {
            services.AddHeadlessDistributedLocks(setup =>
            {
                if (engine is Engine.PostgreSql)
                {
                    setup.UsePostgreSql(_PostgreSqlConnection);
                }
                else
                {
                    setup.UseSqlServer(_SqlServerConnection);
                }
            });
            _AddTransactionLocks(services, engine);
        });

        failures.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    public async Task should_check_the_shared_section_when_the_host_takes_only_transaction_locks(Engine engine)
    {
        var failures = await _StartAsync(
            services => _AddTransactionLocks(services, engine),
            ($"{DistributedLockOptions.SectionPath}:KeyPrefx", "billing:")
        );

        failures
            .Should()
            .Equal($"{DistributedLockOptions.SectionPath} has no option \"KeyPrefx\" (from in-memory configuration).");
    }

    private static string _SectionPath(Engine engine) =>
        engine is Engine.PostgreSql
            ? PostgreSqlDistributedLockOptions.SectionPath
            : SqlServerDistributedLockOptions.SectionPath;

    private static string _Unknown(Engine engine) =>
        $"{_SectionPath(engine)} has no option \"KeyPrefix\" (from in-memory configuration).";

    private static void _AddTransactionLocks(IServiceCollection services, Engine engine)
    {
        if (engine is Engine.PostgreSql)
        {
            services.AddHeadlessPostgreSqlTransactionLocks();
        }
        else
        {
            services.AddHeadlessSqlServerTransactionLocks();
        }
    }

    private static Task<IEnumerable<string>> _StartAsync(Engine engine, Action<IServiceCollection> register)
    {
        return _StartAsync(
            register,
            (
                $"{_SectionPath(engine)}:ConnectionString",
                engine is Engine.PostgreSql ? _PostgreSqlConnection : _SqlServerConnection
            ),
            ($"{_SectionPath(engine)}:KeyPrefix", "billing:")
        );
    }

    /// <summary>Runs the startup validation and returns the messages it failed with; empty when it passed.</summary>
    private static async Task<IEnumerable<string>> _StartAsync(
        Action<IServiceCollection> register,
        params (string Key, string Value)[] values
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(
            new ConfigurationBuilder()
                .AddInMemoryCollection(values.Select(value => KeyValuePair.Create(value.Key, (string?)value.Value)))
                .Build()
        );
        register(services);
        await using var provider = services.BuildServiceProvider();

        try
        {
            await provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);
        }
        catch (OptionsValidationException exception)
        {
            return exception.Failures;
        }

        return [];
    }
}
