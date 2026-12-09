// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// Collection fixture providing a SQL Server container for integration tests.
/// Uses the shared <see cref="HeadlessSqlServerFixture"/> for ARM64/x64 compatibility.
/// Tests share the fixture's database, so the tests of one collection run one at a time. Every collection gets its
/// own instance of this fixture, and so its own database on the shared server, which lets the collections below run
/// beside each other. This collection holds the outbox, delivery, schema, and monitoring suites.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class SqlServerTestFixture : HeadlessSqlServerFixture, ICollectionFixture<SqlServerTestFixture>
{
    /// <summary>
    /// Gets the host port the container publishes, read from the connection string's <c>host,port</c> data source, so
    /// a test can put a proxy in front of the database.
    /// </summary>
    public int HostPort
    {
        get
        {
            var dataSource = new SqlConnectionStringBuilder(ConnectionString).DataSource;
            return int.Parse(dataSource[(dataSource.LastIndexOf(',') + 1)..], CultureInfo.InvariantCulture);
        }
    }
}

/// <summary>The provider's own storage suite, on a database of its own.</summary>
[CollectionDefinition]
public sealed class SqlServerStorageCollection : ICollectionFixture<SqlServerTestFixture>;

/// <summary>The storage suite run through an EF Core context, on a database of its own.</summary>
[CollectionDefinition]
public sealed class SqlServerEntityFrameworkStorageCollection : ICollectionFixture<SqlServerTestFixture>;

/// <summary>The inbox operation and transactional inbox suites, on a database of their own.</summary>
[CollectionDefinition]
public sealed class SqlServerInboxCollection : ICollectionFixture<SqlServerTestFixture>;

/// <summary>
/// The suites that read state the whole server or the whole test process shares. It runs alone, after the others: these
/// suites read the instance-wide plan cache (<c>sys.dm_exec_query_stats</c>) or switch this database's Query Store on
/// and off, and hold one pooled session by its id, while the other collections flush that cache (<c>ALTER DATABASE</c>
/// offline and online, <c>DROP DATABASE</c>) and call <c>SqlConnection.ClearAllPools</c>. The lost-reply suite runs
/// here too: its publish must reuse the connection its schema apply left in the pool, because a new connection's login
/// replies are dropped with the publish's.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class SqlServerServerWideStateCollection : ICollectionFixture<SqlServerTestFixture>;
