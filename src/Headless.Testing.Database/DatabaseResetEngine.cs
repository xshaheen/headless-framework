// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Testing.Database;

/// <summary>
/// The relational database engine targeted by <see cref="DatabaseReset"/>.
/// </summary>
[PublicAPI]
public enum DatabaseResetEngine
{
    /// <summary>Detect the database engine automatically from the <see cref="System.Data.Common.DbConnection"/> type.</summary>
    Auto = 0,

    /// <summary>PostgreSQL.</summary>
    PostgreSql = 1,

    /// <summary>Microsoft SQL Server or Azure SQL.</summary>
    SqlServer = 2,

    /// <summary>SQLite.</summary>
    Sqlite = 3,
}
