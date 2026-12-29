// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Settings.Sqlite;

/// <summary>Options for the SQLite settings storage provider.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class SqliteSettingsOptions : RelationalSettingsOptions
{
    /// <summary>The canonical configuration section path for SQLite settings storage options (<c>Headless:Settings:Storage:Sqlite</c>).</summary>
    public const string SectionPath = "Headless:Settings:Storage:Sqlite";
}

internal sealed class SqliteSettingsOptionsValidator : RelationalSettingsOptionsValidator<SqliteSettingsOptions>;
