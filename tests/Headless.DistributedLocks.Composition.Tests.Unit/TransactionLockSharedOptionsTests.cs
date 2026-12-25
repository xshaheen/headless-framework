// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// Who reads <c>Headless:DistributedLocks</c> on a host with standalone transaction locks: the transaction locks when
/// they are alone, and only <c>ConfigureOptions()</c> beside a lease provider.
/// </summary>
public sealed class TransactionLockSharedOptionsTests : TestBase
{
    public enum Engine
    {
        PostgreSql,
        SqlServer,
    }

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.SqlServer)]
    public async Task should_read_the_shared_section_when_transaction_locks_are_the_only_lock_registration(
        Engine engine
    )
    {
        // given
        await using var provider = _Build("configured:", services => _AddTransactionLocks(services, engine));

        // then
        _KeyPrefix(provider).Should().Be("configured:");
    }

    [Theory]
    [InlineData(Engine.PostgreSql, true, true)]
    [InlineData(Engine.PostgreSql, true, false)]
    [InlineData(Engine.PostgreSql, false, true)]
    [InlineData(Engine.PostgreSql, false, false)]
    [InlineData(Engine.SqlServer, true, true)]
    [InlineData(Engine.SqlServer, true, false)]
    [InlineData(Engine.SqlServer, false, true)]
    [InlineData(Engine.SqlServer, false, false)]
    public async Task should_leave_the_shared_section_to_configure_options_beside_a_lease_provider(
        Engine engine,
        bool configureOptions,
        bool transactionLocksFirst
    )
    {
        // given
        await using var provider = _Build("configured:", services =>
            _AddBoth(services, engine, configureOptions, transactionLocksFirst)
        );

        // then
        _KeyPrefix(provider).Should().Be(configureOptions ? "configured:" : DistributedLockOptions.DefaultKeyPrefix);
    }

    [Theory]
    [InlineData(Engine.PostgreSql, true)]
    [InlineData(Engine.PostgreSql, false)]
    [InlineData(Engine.SqlServer, true)]
    [InlineData(Engine.SqlServer, false)]
    public async Task should_start_with_an_invalid_shared_section_when_nothing_reads_it(
        Engine engine,
        bool transactionLocksFirst
    )
    {
        // given
        await using var provider = _Build("", services =>
            _AddBoth(services, engine, configureOptions: false, transactionLocksFirst)
        );

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    private static string _KeyPrefix(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<DistributedLockOptions>>().Value.KeyPrefix;

    private static void _AddBoth(
        IServiceCollection services,
        Engine engine,
        bool configureOptions,
        bool transactionLocksFirst
    )
    {
        if (transactionLocksFirst)
        {
            _AddTransactionLocks(services, engine);
        }

        services.AddHeadlessDistributedLocks(setup =>
        {
            if (configureOptions)
            {
                setup.ConfigureOptions();
            }

            setup.UseInMemory();
        });

        if (!transactionLocksFirst)
        {
            _AddTransactionLocks(services, engine);
        }
    }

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

    private static ServiceProvider _Build(string keyPrefix, Action<IServiceCollection> register)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([
                KeyValuePair.Create($"{DistributedLockOptions.SectionPath}:KeyPrefix", (string?)keyPrefix),
            ])
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        register(services);

        return services.BuildServiceProvider();
    }
}
