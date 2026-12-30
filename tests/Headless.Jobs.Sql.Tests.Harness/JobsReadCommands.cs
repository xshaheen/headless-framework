// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;

namespace Tests;

/// <summary>Tells the store's reads apart by their SQL, for tests that act on one of them.</summary>
public static class JobsReadCommands
{
    /// <summary>Whether <paramref name="command"/> loads job rows, unlike a read that picks, counts, or grants them.</summary>
    /// <remarks>
    /// Only a load selects the culture. A read that names a table hint lists every column again in its inner query, so only
    /// the outer select list counts. The engines case the column differently.
    /// </remarks>
    public static bool LoadsJobs(DbCommand command)
    {
        var sql = command.CommandText;
        var from = sql.IndexOf("FROM", StringComparison.Ordinal);

        return from >= 0 && sql[..from].Contains(nameof(TimeJobEntity.Culture), StringComparison.OrdinalIgnoreCase);
    }
}
