// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests.PostgreSql;

public sealed class PostgreSqlSharedConnectionStringTests : TestBase
{
    [Fact]
    public void should_return_registered_connection_string_when_postgresql_factory_is_registered()
    {
        // given
        const string connectionString = "Host=localhost;Database=shared";
        var services = new ServiceCollection();
        services.AddPostgreSqlSql(connectionString);
        using var provider = services.BuildServiceProvider();

        // when
        var result = provider.GetPostgreSqlConnectionString();
        var shared = provider.GetPostgreSqlDataSourceOrConnectionString();

        // then
        result.Should().Be(connectionString);
        shared.DataSource.Should().BeNull();
        shared.ConnectionString.Should().Be(connectionString);
    }

    [Fact]
    public void should_throw_naming_add_postgresql_sql_when_no_factory_is_registered()
    {
        // given
        using var provider = new ServiceCollection().BuildServiceProvider();

        // when
        var act = () => provider.GetPostgreSqlConnectionString();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*AddPostgreSqlSql(connectionString)*");
    }

    [Fact]
    public void should_throw_naming_add_postgresql_sql_when_sql_server_factory_is_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddSqlServerSql("Server=localhost;Database=shared");
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetPostgreSqlConnectionString();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*SqlServerConnectionFactory*AddPostgreSqlSql(connectionString)*");
    }

    [Fact]
    public async Task should_register_and_resolve_shared_datasource_for_direct_factory_and_container_overloads()
    {
        await using var dataSource = NpgsqlDataSource.Create(
            "Host=localhost;Database=shared;Username=app;Password=secret;Persist Security Info=false"
        );

        // Direct instance overload
        var directServices = new ServiceCollection();
        directServices.AddPostgreSqlSql(dataSource);
        await using (var provider = directServices.BuildServiceProvider())
        {
            var shared = provider.GetPostgreSqlDataSourceOrConnectionString();
            shared.DataSource.Should().BeSameAs(dataSource);
            shared.ConnectionString.Should().BeNull();

            var factory = provider
                .GetRequiredService<ISqlConnectionFactory>()
                .Should()
                .BeOfType<NpgsqlConnectionFactory>()
                .Subject;
            factory.DataSource.Should().BeSameAs(dataSource);
            await using var unopened = factory.CreateUnopenedConnection();
            unopened.State.Should().Be(System.Data.ConnectionState.Closed);
        }

        // Factory delegate overload
        var factoryServices = new ServiceCollection();
        factoryServices.AddPostgreSqlSql(_ => dataSource);
        await using (var provider = factoryServices.BuildServiceProvider())
        {
            provider.GetPostgreSqlDataSourceOrConnectionString().DataSource.Should().BeSameAs(dataSource);
        }

        // Container overload
        var containerServices = new ServiceCollection();
        containerServices.AddSingleton(dataSource);
        containerServices.AddPostgreSqlSqlFromContainer();
        await using (var provider = containerServices.BuildServiceProvider())
        {
            provider.GetPostgreSqlDataSourceOrConnectionString().DataSource.Should().BeSameAs(dataSource);
        }

        // Caller still owns the NpgsqlDataSource after all service providers are disposed.
        await using var stillUsable = dataSource.CreateConnection();
        stillUsable.State.Should().Be(System.Data.ConnectionState.Closed);
    }

    [Fact]
    public async Task should_throw_actionable_error_when_reading_raw_connection_string_from_datasource_factory()
    {
        await using var dataSource = NpgsqlDataSource.Create(
            "Host=localhost;Database=shared;Username=app;Password=secret;Persist Security Info=false"
        );
        var services = new ServiceCollection();
        services.AddPostgreSqlSql(dataSource);
        await using var provider = services.BuildServiceProvider();

        var fromProvider = () => provider.GetPostgreSqlConnectionString();
        fromProvider
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*NpgsqlDataSource*GetPostgreSqlDataSourceOrConnectionString*");

        var factory = provider.GetRequiredService<ISqlConnectionFactory>();
        var fromFactory = () => factory.GetConnectionString();
        fromFactory
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*NpgsqlDataSource*CreateNewConnectionAsync*");
    }

    [Fact]
    public void should_throw_when_add_postgresql_sql_from_container_has_no_registered_datasource()
    {
        var services = new ServiceCollection();
        services.AddPostgreSqlSqlFromContainer();
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<ISqlConnectionFactory>();
        act.Should().Throw<InvalidOperationException>().WithMessage("*NpgsqlDataSource*");
    }

    [Fact]
    public async Task should_register_concrete_npgsql_connection_factory_for_every_add_postgresql_sql_overload()
    {
        const string cs = "Host=localhost;Database=shared";
        await using var dataSource = NpgsqlDataSource.Create(cs);

        var registrations = new Action<IServiceCollection>[]
        {
            s => s.AddPostgreSqlSql(cs),
            s => s.AddPostgreSqlSql(_ => cs),
            s => s.AddPostgreSqlSql(dataSource),
            s => s.AddPostgreSqlSql(_ => dataSource),
            s =>
            {
                s.AddSingleton(dataSource);
                s.AddPostgreSqlSqlFromContainer();
            },
        };

        foreach (var register in registrations)
        {
            var services = new ServiceCollection();
            register(services);
            await using var provider = services.BuildServiceProvider();

            var concrete = provider.GetRequiredService<NpgsqlConnectionFactory>();
            var abstraction = provider.GetRequiredService<ISqlConnectionFactory>();
            abstraction.Should().BeSameAs(concrete);
        }
    }
}
