// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using DotNet.Testcontainers.Containers;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Testing.Testcontainers;
using Npgsql;
using Testcontainers.PostgreSql;
using Tests.Fixtures;

namespace Tests.Stack;

[UsedImplicitly]
public sealed class PostgreSqlChaosFixture : ChaosStackFixture
{
    private readonly PostgreSqlComponent _postgreSql = new();

    public override string Database => "PostgreSQL";

    public override string StorageConnectionString =>
        new NpgsqlConnectionStringBuilder(_postgreSql.ConnectionString)
        {
            MaxPoolSize = StoragePoolSize,
        }.ConnectionString;

    public override string ProxiedStorageConnectionString =>
        new NpgsqlConnectionStringBuilder(StorageConnectionString)
        {
            Host = StorageProxy.Host,
            Port = StorageProxy.Port,
            // A cut route refuses at once; a short connect timeout keeps a black-holed one from stalling a whole pool.
            Timeout = 5,
        }.ConnectionString;

    protected override IAsyncLifetime StorageComponent => _postgreSql;

    protected override IContainer StorageContainer => _postgreSql.Container;

    protected override PublishedPortCheck StoragePortCheck => _postgreSql.PortCheck;

    public override string CreateEffectsTableSql =>
        "CREATE TABLE IF NOT EXISTS chaos_effects (run_id varchar(64) NOT NULL, message_key varchar(128) NOT NULL)";

    public override DbConnection CreateStorageConnection() =>
        new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(StorageConnectionString) { Pooling = false }.ConnectionString
        );

    public override string NameApplication(string connectionString, string application) =>
        new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = application }.ConnectionString;

    protected override int StorageHostPort =>
        _postgreSql.Container.GetMappedPublicPort(PostgreSqlBuilder.PostgreSqlPort);

    public override void UseStorage(MessagingSetupBuilder setup, string connectionString) =>
        setup.UsePostgreSql(connectionString);

    protected override void ClearStoragePools() => NpgsqlConnection.ClearAllPools();

    protected override async Task OpenUnpooledProxiedConnectionAsync(CancellationToken cancellationToken)
    {
        var unpooled = new NpgsqlConnectionStringBuilder(ProxiedStorageConnectionString) { Pooling = false };
        await using var connection = new NpgsqlConnection(unpooled.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void UseCoordination(HeadlessCoordinationSetupBuilder setup, string connectionString) =>
        setup.UsePostgreSql(connectionString);

    private sealed class PostgreSqlComponent : PostgreSqlStackComponent
    {
        // A chaos run measures recovery under load, so its store keeps a server no other run shares.
        protected override bool ShareContainer => false;

        // The crash scenarios kill this server, and every commit it acknowledged must outlive it.
        protected override PostgreSqlBuilder ConfigureContainer(PostgreSqlBuilder builder) =>
            builder.WithCommand([.. DatabaseServerCrash.PostgreSqlArguments]);
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgreSqlChaosCollection : ICollectionFixture<PostgreSqlChaosFixture>
{
    public const string Name = "chaos-postgresql";
}
