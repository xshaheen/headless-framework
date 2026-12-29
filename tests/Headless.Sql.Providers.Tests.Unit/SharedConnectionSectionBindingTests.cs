// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

public sealed class SharedConnectionSectionBindingTests
{
    private sealed class TestSqlOptions
    {
        public string ConnectionString { get; set; } = "";

        public NpgsqlDataSource? DataSource { get; set; }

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

    [Fact]
    public async Task postgresql_helper_inherits_shared_datasource_and_respects_section_override()
    {
        await using var dataSource = NpgsqlDataSource.Create(
            "Host=shared;Database=db;Username=app;Password=secret;Persist Security Info=false"
        );

        // Partial section merges with shared NpgsqlDataSource when setDataSource is provided.
        var partialConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Test:PostgreSql:CommandTimeout"] = "00:00:25",
                }
            )
            .Build();

        var partialServices = new ServiceCollection();
        partialServices.AddSingleton<IConfiguration>(partialConfig);
        partialServices.AddPostgreSqlSql(dataSource);
        await using (var sp = partialServices.BuildServiceProvider())
        {
            var opts = new TestSqlOptions();
            sp.BindSectionOrSharedPostgreSqlConnection(
                opts,
                "Test:PostgreSql",
                static o => o.DataSource is not null || !string.IsNullOrWhiteSpace(o.ConnectionString),
                static (o, cs) => o.ConnectionString = cs,
                setDataSource: static (o, ds) => o.DataSource = ds
            );
            opts.DataSource.Should().BeSameAs(dataSource);
            opts.ConnectionString.Should().BeEmpty();
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(25));

            // Omitting setDataSource fails fast instead of reading a stripped connection string.
            var withoutSetter = () =>
                sp.BindSectionOrSharedPostgreSqlConnection(
                    new TestSqlOptions(),
                    "Test:PostgreSql",
                    static o => !string.IsNullOrWhiteSpace(o.ConnectionString),
                    static (o, cs) => o.ConnectionString = cs
                );
            withoutSetter.Should().Throw<InvalidOperationException>().WithMessage("*NpgsqlDataSource*");
        }

        // Section ConnectionString overrides shared NpgsqlDataSource.
        var overrideConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Test:PostgreSql:ConnectionString"] = "Host=override;Database=db",
                }
            )
            .Build();

        var overrideServices = new ServiceCollection();
        overrideServices.AddSingleton<IConfiguration>(overrideConfig);
        overrideServices.AddPostgreSqlSql(dataSource);
        await using (var sp = overrideServices.BuildServiceProvider())
        {
            var opts = new TestSqlOptions();
            sp.BindSectionOrSharedPostgreSqlConnection(
                opts,
                "Test:PostgreSql",
                static o => o.DataSource is not null || !string.IsNullOrWhiteSpace(o.ConnectionString),
                static (o, cs) => o.ConnectionString = cs,
                setDataSource: static (o, ds) => o.DataSource = ds
            );
            opts.DataSource.Should().BeNull();
            opts.ConnectionString.Should().Be("Host=override;Database=db");
        }
    }
}
