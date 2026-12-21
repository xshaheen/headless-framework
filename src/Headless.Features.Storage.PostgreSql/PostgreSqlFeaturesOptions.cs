// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Features.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL features storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class PostgreSqlFeaturesOptions : RelationalFeaturesOptions
{
    /// <summary>The canonical configuration section path for PostgreSQL features storage options (<c>Headless:Features:Storage:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:Features:Storage:PostgreSql";
}

internal sealed class PostgreSqlFeaturesOptionsValidator
    : RelationalFeaturesOptionsValidator<PostgreSqlFeaturesOptions>;
