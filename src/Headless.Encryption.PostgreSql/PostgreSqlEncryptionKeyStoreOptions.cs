// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.ConfigurationSchema;
using Headless.Hosting;
using Headless.Sql;
using Npgsql;

namespace Headless.Encryption.PostgreSql;

/// <summary>Connection, command, and table options for the PostgreSQL encryption key store.</summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlEncryptionKeyStoreOptions()
    : RelationalEncryptionKeyStoreOptions(DefaultTableName, DefaultScopesTableName)
{
    /// <summary>The canonical configuration section path for PostgreSQL encryption key store options (<c>Headless:Encryption:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:Encryption:PostgreSql";

    /// <summary>The key table used when <see cref="RelationalEncryptionKeyStoreOptions.TableName" /> is not set.</summary>
    public const string DefaultTableName = "encryption_keys";

    /// <summary>
    /// The scopes table used when <see cref="RelationalEncryptionKeyStoreOptions.ScopesTableName" /> is not set.
    /// </summary>
    public const string DefaultScopesTableName = "encryption_scopes";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalEncryptionKeyStoreOptions.ConnectionString"/> when set. Use this to share a data source
    /// with connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlEncryptionKeyStoreOptionsValidator()
    : RelationalEncryptionKeyStoreOptionsValidator<PostgreSqlEncryptionKeyStoreOptions>(
        StorageProvider.PostgreSql,
        "PostgreSQL"
    );
