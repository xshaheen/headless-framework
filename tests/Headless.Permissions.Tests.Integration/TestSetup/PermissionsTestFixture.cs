// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Database;
using Headless.Testing.Testcontainers;
using Npgsql;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace Tests.TestSetup;

[CollectionDefinition]
public sealed class PermissionsTestFixture : ICollectionFixture<PermissionsTestFixture>, IAsyncLifetime
{
    private readonly HeadlessPostgreSqlFixture _postgreSql = new();
    private readonly RedisContainer _redisContainer = _CreateRedisContainer();

    public string SqlConnectionString { get; private set; } = null!;

    private NpgsqlConnection SqlConnection { get; set; } = null!;

    private DatabaseReset DatabaseReset { get; set; } = null!;

    public string RedisConnectionString { get; private set; } = null!;

    public ConnectionMultiplexer Multiplexer { get; private set; } = null!;

    /// <summary>This runs before all tests finished and Called just after the constructor</summary>
    public async ValueTask InitializeAsync()
    {
        await _StartContainersAsync();
        await Task.WhenAll(_InitializePostgreSqlAsync(), _InitializeRedisAsync());
        await ResetAsync();
    }

    /// <summary>This runs after all the tests finished and Called before Dispose()</summary>
    public async ValueTask DisposeAsync()
    {
        await SqlConnection.DisposeAsync();
        await _postgreSql.DisposeAsync();
        await Multiplexer.DisposeAsync();
        await _redisContainer.DisposeAsync();
    }

    private async Task _StartContainersAsync()
    {
        await Task.WhenAll(((IAsyncLifetime)_postgreSql).InitializeAsync().AsTask(), _redisContainer.StartAsync());
    }

    private async Task _InitializePostgreSqlAsync()
    {
        SqlConnectionString = _postgreSql.ConnectionString;
        SqlConnection = new NpgsqlConnection(SqlConnectionString);
        await SqlConnection.OpenAsync();
        await _RunMigrationAsync();
        DatabaseReset = await DatabaseReset.CreateAsync(SqlConnection);
    }

    private async Task _InitializeRedisAsync()
    {
        RedisConnectionString = _redisContainer.GetConnectionString() + ",allowAdmin=true";
        Multiplexer = await ConnectionMultiplexer.ConnectAsync(RedisConnectionString);
    }

    public async Task ResetAsync()
    {
        await Task.WhenAll(DatabaseReset.ResetAsync(SqlConnection), _redisContainer.FlushAllAsync())
            .WithAggregatedExceptions();
    }

    private async Task _RunMigrationAsync()
    {
        var migrationScript = await File.ReadAllTextAsync("TestSetup/postgre-init.sql");
        await using var command = new NpgsqlCommand(migrationScript, SqlConnection);
        await command.ExecuteNonQueryAsync();
    }

    private static RedisContainer _CreateRedisContainer()
    {
        return new RedisBuilder(TestImages.Redis)
            .WithHostPingWaitStrategy()
            .WithLabel("type", "permissions-redis")
            .Build();
    }
}
