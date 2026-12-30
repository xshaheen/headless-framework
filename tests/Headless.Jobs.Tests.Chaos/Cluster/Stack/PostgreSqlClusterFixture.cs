// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using DotNet.Testcontainers.Containers;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Tests.Toxiproxy;

namespace Tests.Cluster;

public sealed class PostgreSqlClusterFixture : ClusterStoreFixture
{
    private readonly PostgreSqlComponent _postgreSql = new();

    public override string Store => "PostgreSQL";

    protected override IAsyncLifetime Database => _postgreSql;

    protected override IContainer DatabaseContainer => _postgreSql.Container;

    protected override PublishedPortCheck DatabasePortCheck => _postgreSql.PortCheck;

    protected override int DatabaseHostPort =>
        _postgreSql.Container.GetMappedPublicPort(PostgreSqlBuilder.PostgreSqlPort);

    protected override async Task<string> CreateDatabaseAsync(string suffix, CancellationToken cancellationToken)
    {
        var database = _postgreSql.DerivedDatabaseName(suffix);
        await _postgreSql.CreateDatabaseAsync(database, cancellationToken).ConfigureAwait(false);
        return _postgreSql.ConnectionStringFor(database);
    }

    public override string Proxied(string direct, ToxiproxyProxy route, string applicationName) =>
        new NpgsqlConnectionStringBuilder(direct)
        {
            Host = route.Host,
            Port = route.Port,
            ApplicationName = applicationName,
            // A cut route refuses at once; short timeouts keep a black-holed one from stalling a pool for long.
            Timeout = 5,
            CommandTimeout = (int)CommandTimeout.TotalSeconds,
        }.ConnectionString;

    public override void UseJobsStore(JobsOptionsBuilder jobs, string connectionString) =>
        jobs.UsePostgreSql(options =>
        {
            options.ConnectionString = connectionString;
            // The store sets this on each command, over whatever the connection string says.
            options.CommandTimeout = CommandTimeout;
        });

    public override void UseCoordination(HeadlessCoordinationSetupBuilder setup, string connectionString) =>
        setup.UsePostgreSql(connectionString);

    public override DbConnection CreateConnection(string connectionString) => new NpgsqlConnection(connectionString);

    public override void ClearPool(string connectionString)
    {
        using var connection = new NpgsqlConnection(connectionString);
        NpgsqlConnection.ClearPool(connection);
    }

    public override IJobsCoordinationFixture View(string connectionString) => new StoreView(connectionString);

    private sealed class PostgreSqlComponent : HeadlessPostgreSqlFixture
    {
        // A chaos run measures recovery under load, so its store keeps a server no other run shares.
        protected override bool ShareContainer => false;

        // The crash scenarios kill this server, and every commit it acknowledged must outlive it.
        protected override PostgreSqlBuilder ConfigureContainer(PostgreSqlBuilder builder) =>
            builder.WithCommand([.. DatabaseServerCrash.PostgreSqlArguments]);
    }

    /// <summary>The harness's PostgreSQL view of one run's database; the members a cluster run never uses throw.</summary>
    private sealed class StoreView(string connectionString) : IJobsCoordinationFixture
    {
        public string ConnectionString => connectionString;

        public StorageNamingStyle NamingStyle => StorageNamingStyle.SnakeCase;

        public string UtcNowSqlExpression => "now()";

        public string UtcNowOffsetSqlExpression(int seconds) =>
            string.Create(CultureInfo.InvariantCulture, $"(now() + interval '{seconds} seconds')");

        public string LeaseDatabaseClockSql => "clock_timestamp()";

        public string TransactionClockSql => "now()";

        public string ResetSql => throw new NotSupportedException("A cluster run gets a fresh database instead.");

        public string CreateProbeTableSql => throw new NotSupportedException();

        public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup) =>
            setup.UsePostgreSql(connectionString);

        public void ConfigureJobsStore(JobsOptionsBuilder builder, JobsCommandInterceptor? interceptor = null) =>
            builder.UsePostgreSql(connectionString);

        public ISqlDialect Dialect => PostgreSqlDialect.Instance;

        public DbConnection CreateConnection() => new NpgsqlConnection(connectionString);

        public DbConnection CreateOtherDatabaseConnection() => throw new NotSupportedException();

        public Task<TResult> RunUnitAsync<TResult>(
            IUnitOfWorkFactory factory,
            DbConnection connection,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            IsolationLevel isolationLevel,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task RunReplayableUnitAsync(
            IUnitOfWorkFactory factory,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public void ConfigureUnitOfWork(IServiceCollection services) => throw new NotSupportedException();

        public void ConfigureMessagingStorage(MessagingSetupBuilder setup) => throw new NotSupportedException();

        public Task RunCoordinatedTransactionAsync(
            IServiceProvider services,
            Func<IServiceProvider, IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgreSqlClusterCollection : ICollectionFixture<PostgreSqlClusterFixture>
{
    public const string Name = "chaos-jobs-cluster-postgresql";
}
