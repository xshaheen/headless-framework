// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Features.Sqlite;

/// <summary>Connection and command options for the SQLite features storage provider.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class SqliteFeaturesOptions : RelationalFeaturesOptions
{
    /// <summary>The canonical configuration section path for SQLite features storage options (<c>Headless:Features:Storage:Sqlite</c>).</summary>
    public const string SectionPath = "Headless:Features:Storage:Sqlite";
}

internal sealed class SqliteFeaturesOptionsValidator : RelationalFeaturesOptionsValidator<SqliteFeaturesOptions>;
