// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Permissions.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL permissions storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class PostgreSqlPermissionsOptions : RelationalPermissionsOptions
{
    /// <summary>The canonical configuration section path for PostgreSQL permissions storage options (<c>Headless:Permissions:Storage:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:Permissions:Storage:PostgreSql";
}

internal sealed class PostgreSqlPermissionsOptionsValidator
    : RelationalPermissionsOptionsValidator<PostgreSqlPermissionsOptions>;
