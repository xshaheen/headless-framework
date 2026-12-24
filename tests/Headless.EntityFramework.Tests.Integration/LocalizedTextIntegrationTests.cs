// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Testing.Testcontainers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tests.Fixture;
using Tests.Tests;

namespace Tests;

public sealed class PostgreSqlLocalizedTextDbContext(DbContextOptions<PostgreSqlLocalizedTextDbContext> options)
    : LocalizedTextConformanceDbContext(options);

public sealed class SqlServerLocalizedTextDbContext(DbContextOptions<SqlServerLocalizedTextDbContext> options)
    : LocalizedTextConformanceDbContext(options);

public sealed class SqliteLocalizedTextDbContext(DbContextOptions<SqliteLocalizedTextDbContext> options)
    : LocalizedTextConformanceDbContext(options);

[Collection<HeadlessDbContextTestFixture>]
public sealed class PostgreSqlLocalizedTextIntegrationTests(HeadlessDbContextTestFixture fixture)
    : LocalizedTextConformanceTestBase<PostgreSqlLocalizedTextDbContext>
{
    protected override string ExpectedColumnStoreType => "jsonb";

    protected override async Task<IServiceProvider> CreateServicesAsync(CancellationToken cancellationToken)
    {
        var database = fixture.PostgreSql.DerivedDatabaseName($"loc_{Guid.NewGuid():N}");
        await fixture.PostgreSql.CreateDatabaseAsync(database, cancellationToken);
        var connectionString = fixture.PostgreSql.ConnectionStringFor(database);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDbContext<PostgreSqlLocalizedTextDbContext>(options => options.UseNpgsql(connectionString));

        return services.BuildServiceProvider();
    }
}

[CollectionDefinition]
public sealed class SqlServerLocalizedTextCollection : ICollectionFixture<SqlServerLocalizedTextFixture>;

public sealed class SqlServerLocalizedTextFixture : HeadlessSqlServerFixture;

[Collection<SqlServerLocalizedTextCollection>]
public sealed class SqlServerLocalizedTextIntegrationTests(SqlServerLocalizedTextFixture fixture)
    : LocalizedTextConformanceTestBase<SqlServerLocalizedTextDbContext>
{
    protected override string ExpectedColumnStoreType => "nvarchar(max)";

    protected override async Task<IServiceProvider> CreateServicesAsync(CancellationToken cancellationToken)
    {
        var database = fixture.DerivedDatabaseName($"loc_{Guid.NewGuid():N}");
        await fixture.CreateDatabaseAsync(database, cancellationToken);
        var connectionString = fixture.ConnectionStringFor(database);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDbContext<SqlServerLocalizedTextDbContext>(options =>
            options.UseSqlServer(connectionString)
        );

        return services.BuildServiceProvider();
    }
}

public sealed class SqliteLocalizedTextIntegrationTests : LocalizedTextConformanceTestBase<SqliteLocalizedTextDbContext>
{
    private SqliteConnection? _connection;

    protected override string ExpectedColumnStoreType => "TEXT";

    protected override async Task<IServiceProvider> CreateServicesAsync(CancellationToken cancellationToken)
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync(cancellationToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDbContext<SqliteLocalizedTextDbContext>(options => options.UseSqlite(_connection));

        return services.BuildServiceProvider();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }
}
