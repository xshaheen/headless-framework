// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Settings.SqlServer;

/// <summary>Options for the SQL Server settings storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class SqlServerSettingsOptions : RelationalSettingsOptions
{
    /// <summary>The canonical configuration section path for SQL Server settings storage options (<c>Headless:Settings:Storage:SqlServer</c>).</summary>
    public const string SectionPath = "Headless:Settings:Storage:SqlServer";
}

internal sealed class SqlServerSettingsOptionsValidator : RelationalSettingsOptionsValidator<SqlServerSettingsOptions>;
