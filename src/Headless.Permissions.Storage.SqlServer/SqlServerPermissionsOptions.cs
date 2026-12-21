// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Permissions.SqlServer;

/// <summary>Connection and command options for the SQL Server permissions storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class SqlServerPermissionsOptions : RelationalPermissionsOptions
{
    /// <summary>The canonical configuration section path for SQL Server permissions storage options (<c>Headless:Permissions:Storage:SqlServer</c>).</summary>
    public const string SectionPath = "Headless:Permissions:Storage:SqlServer";
}

internal sealed class SqlServerPermissionsOptionsValidator
    : RelationalPermissionsOptionsValidator<SqlServerPermissionsOptions>;
