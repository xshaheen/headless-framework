// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Headless.Tabular;

/// <summary>
/// Storage-layer naming shared by every relational tabular import provider. Provider packages validate the schema name
/// against their engine's identifier rules.
/// </summary>
[PublicAPI]
public sealed class TabularStorageOptions
{
    /// <summary>
    /// Gets or sets the database schema that holds the import-runs table and generation sequence.
    /// Default: <see cref="HeadlessStorageDefaults.Schema" /> (<c>"headless"</c>).
    /// </summary>
    public string Schema { get; set; } = HeadlessStorageDefaults.Schema;
}
