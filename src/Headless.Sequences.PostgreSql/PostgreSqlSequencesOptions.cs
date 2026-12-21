// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Sequences.PostgreSql;

/// <summary>Connection, command, and table options for the PostgreSQL sequence provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class PostgreSqlSequencesOptions() : RelationalSequencesOptions(DefaultTableName)
{
    /// <summary>
    /// The canonical configuration section path for PostgreSQL sequence options (<c>Headless:Sequences:PostgreSql</c>).
    /// </summary>
    public const string SectionPath = "Headless:Sequences:PostgreSql";

    /// <summary>The table used when <see cref="RelationalSequencesOptions.TableName" /> is not set.</summary>
    public const string DefaultTableName = "sequences";
}

internal sealed class PostgreSqlSequencesOptionsValidator()
    : RelationalSequencesOptionsValidator<PostgreSqlSequencesOptions>(StorageProvider.PostgreSql, "PostgreSQL");
