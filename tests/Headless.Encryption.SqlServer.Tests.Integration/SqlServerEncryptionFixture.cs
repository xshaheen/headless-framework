// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Encryption;
using Headless.Hosting;
using Headless.Testing.Testcontainers;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>SQL Server leaf fixture for the encryption key-store conformance suite.</summary>
[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class SqlServerEncryptionFixture
    : HeadlessSqlServerFixture,
        ICollectionFixture<SqlServerEncryptionFixture>,
        IEncryptionFixture
{
    /// <summary>Connection string of the fixture's own database, which holds the keys.</summary>
    public string KeysConnectionString =>
        new SqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString();

    public void ConfigureKeyStore(HeadlessEncryptionSetupBuilder setup, string tableName)
    {
        setup.UseSqlServer(options =>
        {
            options.ConnectionString = KeysConnectionString;
            options.TableName = tableName;
            options.ScopesTableName = tableName + "_scopes";
        });
    }

    public void ConfigureUnreachableKeyStore(HeadlessEncryptionSetupBuilder setup)
    {
        setup.UseSqlServer(
            "Server=127.0.0.1,1;Database=missing;User Id=sa;Password=placeholder-never-used;Connect Timeout=2;TrustServerCertificate=True"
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
        await using var connection = new SqlConnection(KeysConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"UPDATE [{HeadlessStorageDefaults.Schema}].[{tableName}] SET [CreatedAt] = @CreatedAt WHERE [KeyId] = @KeyId;";
        command.Parameters.Add(
            new SqlParameter("CreatedAt", SqlDbType.DateTimeOffset) { Value = createdAt.ToUniversalTime() }
        );
        command.Parameters.Add(new SqlParameter("KeyId", SqlDbType.UniqueIdentifier) { Value = keyId });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
#pragma warning restore CA2100
}
