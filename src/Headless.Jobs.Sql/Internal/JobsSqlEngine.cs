// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>The engine behind a dialect, for the few statements the dialect kit does not render.</summary>
internal enum JobsSqlEngine
{
    PostgreSql = 0,
    SqlServer = 1,
    Sqlite = 2,
}
