// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SharedConnectionSectionBindingTests
{
    private sealed class TestSqlOptions
    {
        public string ConnectionString { get; set; } = "";

        public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);
    }

    [Fact]
    public void postgresql_helper_prefers_section_connection_merges_partial_and_throws_when_unconfigured()
    {
        // Full section overrides shared connection.
        var fullConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Test:PostgreSql:ConnectionString"] = "Host=cfg;Database=db",
                    ["Test:PostgreSql:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var fullServices = new ServiceCollection();
        fullServices.AddSingleton<IConfiguration>(fullConfig);
        fullServices.AddPostgreSqlSql("Host=shared;Database=db");
        using (var sp = fullServices.BuildServiceProvider())
        {
            var opts = new TestSqlOptions();
            sp.BindSectionOrSharedPostgreSqlConnection(
                opts,
                "Test:PostgreSql",
                static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                static (o, cs) => o.ConnectionString = cs
            );
            opts.ConnectionString.Should().Be("Host=cfg;Database=db");
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));
        }

        // Partial section without shared connection leaves ConnectionString empty so options validation handles it.
        var partialConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Test:PostgreSql:CommandTimeout"] = "00:00:20",
                }
            )
            .Build();

        var partialNoShared = new ServiceCollection();
        partialNoShared.AddSingleton<IConfiguration>(partialConfig);
        using (var sp = partialNoShared.BuildServiceProvider())
        {
            var opts = new TestSqlOptions();
            sp.BindSectionOrSharedPostgreSqlConnection(
                opts,
                "Test:PostgreSql",
                static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                static (o, cs) => o.ConnectionString = cs
            );
            opts.ConnectionString.Should().BeEmpty();
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(20));
        }

        // Absent section with no shared connection throws naming AddPostgreSqlSql.
        using (var sp = new ServiceCollection().BuildServiceProvider())
        {
            var act = () =>
                sp.BindSectionOrSharedPostgreSqlConnection(
                    new TestSqlOptions(),
                    "Test:PostgreSql",
                    static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                    static (o, cs) => o.ConnectionString = cs
                );
            act.Should().Throw<InvalidOperationException>().WithMessage("*AddPostgreSqlSql*");
        }
    }

    [Fact]
    public void sqlserver_helper_merges_partial_section_with_shared_and_throws_when_unconfigured()
    {
        var partialConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Test:SqlServer:CommandTimeout"] = "00:00:50",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(partialConfig);
        services.AddSqlServerSql("Server=shared;Database=db");
        using (var sp = services.BuildServiceProvider())
        {
            var opts = new TestSqlOptions();
            sp.BindSectionOrSharedSqlServerConnection(
                opts,
                "Test:SqlServer",
                static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                static (o, cs) => o.ConnectionString = cs
            );
            opts.ConnectionString.Should().Be("Server=shared;Database=db");
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(50));
        }

        using (var sp = new ServiceCollection().BuildServiceProvider())
        {
            var act = () =>
                sp.BindSectionOrSharedSqlServerConnection(
                    new TestSqlOptions(),
                    "Test:SqlServer",
                    static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                    static (o, cs) => o.ConnectionString = cs
                );
            act.Should().Throw<InvalidOperationException>().WithMessage("*AddSqlServerSql*");
        }
    }

    [Fact]
    public void sqlite_helper_merges_partial_section_with_shared_and_throws_when_unconfigured()
    {
        var partialConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Test:Sqlite:CommandTimeout"] = "00:00:15" }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(partialConfig);
        services.AddSqliteSql("Data Source=shared.db");
        using (var sp = services.BuildServiceProvider())
        {
            var opts = new TestSqlOptions();
            sp.BindSectionOrSharedSqliteConnection(
                opts,
                "Test:Sqlite",
                static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                static (o, cs) => o.ConnectionString = cs
            );
            opts.ConnectionString.Should().Be("Data Source=shared.db");
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(15));
        }

        using (var sp = new ServiceCollection().BuildServiceProvider())
        {
            var act = () =>
                sp.BindSectionOrSharedSqliteConnection(
                    new TestSqlOptions(),
                    "Test:Sqlite",
                    static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                    static (o, cs) => o.ConnectionString = cs
                );
            act.Should().Throw<InvalidOperationException>().WithMessage("*AddSqliteSql*");
        }
    }
}
