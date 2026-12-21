// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Settings.PostgreSql;

/// <summary>Options for the PostgreSQL settings storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class PostgreSqlSettingsOptions : RelationalSettingsOptions
{
    /// <summary>The canonical configuration section path for PostgreSQL settings storage options (<c>Headless:Settings:Storage:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:Settings:Storage:PostgreSql";
}

internal sealed class PostgreSqlSettingsOptionsValidator
    : RelationalSettingsOptionsValidator<PostgreSqlSettingsOptions>;
