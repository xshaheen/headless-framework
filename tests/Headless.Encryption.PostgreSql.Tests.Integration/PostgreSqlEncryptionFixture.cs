// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Encryption;
using Headless.Hosting;
using Headless.Testing.Testcontainers;
using Npgsql;

namespace Tests;

/// <summary>PostgreSQL leaf fixture for the encryption key-store conformance suite.</summary>
[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlEncryptionFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlEncryptionFixture>,
        IEncryptionFixture
{
    public void ConfigureKeyStore(HeadlessEncryptionSetupBuilder setup, string tableName)
    {
        // Each host gets its own pool, and the race tests run several hosts at once.
        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString();

        setup.UsePostgreSql(options =>
        {
            options.ConnectionString = connectionString;
            options.TableName = tableName;
            options.ScopesTableName = tableName + "_scopes";
        });
    }

    public void ConfigureUnreachableKeyStore(HeadlessEncryptionSetupBuilder setup)
    {
        // Port 1 accepts no connections, so the TCP connect fails before any authentication is attempted.
        setup.UsePostgreSql(
            "Host=127.0.0.1;Port=1;Database=missing;Username=postgres;Password=placeholder-never-used;Timeout=2"
        );
    }

#pragma warning disable CA2100 // Test fixture table name is generated in-process.
    public async Task BackdateKeyCreatedAtAsync(
        string tableName,
        Guid keyId,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""UPDATE "{HeadlessStorageDefaults.Schema}"."{tableName}" SET created_at = @CreatedAt WHERE key_id = @KeyId;""";
        command.Parameters.AddWithValue("CreatedAt", createdAt.ToUniversalTime());
        command.Parameters.AddWithValue("KeyId", keyId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
#pragma warning restore CA2100
}
