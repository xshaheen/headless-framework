// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Sequences.SqlServer;

/// <summary>Connection, command, and table options for the SQL Server sequence provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class SqlServerSequencesOptions() : RelationalSequencesOptions(DefaultTableName)
{
    /// <summary>
    /// The canonical configuration section path for SQL Server sequence options (<c>Headless:Sequences:SqlServer</c>).
    /// </summary>
    public const string SectionPath = "Headless:Sequences:SqlServer";

    /// <summary>The table used when <see cref="RelationalSequencesOptions.TableName" /> is not set.</summary>
    public const string DefaultTableName = "Sequences";
}

internal sealed class SqlServerSequencesOptionsValidator()
    : RelationalSequencesOptionsValidator<SqlServerSequencesOptions>(StorageProvider.SqlServer, "SQL Server");
