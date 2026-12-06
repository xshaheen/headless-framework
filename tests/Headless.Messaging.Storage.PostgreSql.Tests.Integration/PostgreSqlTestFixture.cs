// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Npgsql;

namespace Tests;

/// <summary>
/// Collection fixture providing a PostgreSQL database of its own for integration tests.
/// Tests share the fixture's database, so the tests of one collection run one at a time. Every collection gets its
/// own instance of this fixture, and so its own database on the shared server, which lets the collections below run
/// beside each other. This collection holds the outbox, delivery, schema, and monitoring suites.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class PostgreSqlTestFixture : HeadlessPostgreSqlFixture, ICollectionFixture<PostgreSqlTestFixture>
{
    /// <summary>
    /// Gets a connection string whose <c>Host</c> lists the container twice, under a second loopback spelling when the
    /// host is a loopback address, so Npgsql treats it as a multi-host source and reports no data source until opened.
    /// </summary>
    public string MultiHostConnectionString
    {
        get
        {
            var builder = new NpgsqlConnectionStringBuilder(ConnectionString);
            var host = builder.Host!;
            var second = host switch
            {
                "localhost" => "127.0.0.1",
                "127.0.0.1" => "localhost",
                _ => host,
            };
            builder.Host = $"{host},{second}";

            return builder.ConnectionString;
        }
    }
}

/// <summary>The provider's own storage suite, on a database of its own.</summary>
[CollectionDefinition]
public sealed class PostgreSqlStorageCollection : ICollectionFixture<PostgreSqlTestFixture>;

/// <summary>The storage suite run through an EF Core context, on a database of its own.</summary>
[CollectionDefinition]
public sealed class PostgreSqlEntityFrameworkStorageCollection : ICollectionFixture<PostgreSqlTestFixture>;

/// <summary>The inbox operation and transactional inbox suites, on a database of their own.</summary>
[CollectionDefinition]
public sealed class PostgreSqlInboxCollection : ICollectionFixture<PostgreSqlTestFixture>;
