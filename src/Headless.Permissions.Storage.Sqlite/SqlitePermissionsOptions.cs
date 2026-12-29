// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Permissions.Sqlite;

/// <summary>Connection and command options for the SQLite permissions storage provider.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class SqlitePermissionsOptions : RelationalPermissionsOptions
{
    /// <summary>The canonical configuration section path for SQLite permissions storage options (<c>Headless:Permissions:Storage:Sqlite</c>).</summary>
    public const string SectionPath = "Headless:Permissions:Storage:Sqlite";
}

internal sealed class SqlitePermissionsOptionsValidator
    : RelationalPermissionsOptionsValidator<SqlitePermissionsOptions>;
