// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.ConfigurationSchema;

namespace Headless.Features.SqlServer;

/// <summary>Connection and command options for the SQL Server features storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class SqlServerFeaturesOptions : RelationalFeaturesOptions
{
    /// <summary>The canonical configuration section path for SQL Server features storage options (<c>Headless:Features:Storage:SqlServer</c>).</summary>
    public const string SectionPath = "Headless:Features:Storage:SqlServer";
}

internal sealed class SqlServerFeaturesOptionsValidator : RelationalFeaturesOptionsValidator<SqlServerFeaturesOptions>;
