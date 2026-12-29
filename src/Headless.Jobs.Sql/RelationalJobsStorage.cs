// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Fencing;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>The resolved store a host runs: its provider, connections, timeout, and table names.</summary>
internal sealed record RelationalJobsStorage(
    RelationalJobsProvider Provider,
    Func<DbConnection> CreateConnection,
    int CommandTimeoutSeconds,
    JobsRelationalTables Tables
)
{
    public ISqlDialect Dialect => Provider.Dialect;

    public static RelationalJobsStorage Create(
        RelationalJobsProvider provider,
        Func<DbConnection> createConnection,
        int commandTimeoutSeconds,
        string schema
    )
    {
        return new(
            provider,
            createConnection,
            commandTimeoutSeconds,
            new JobsRelationalTables(provider.Dialect, schema, commandTimeoutSeconds)
        );
    }

    /// <summary>The fenced-row descriptor that guards time-job leases.</summary>
    public FencedRowTable<Guid> TimeJobLeases => Tables.TimeJobLeases;

    /// <summary>The fenced-row descriptor that guards cron-occurrence leases.</summary>
    public FencedRowTable<Guid> CronOccurrenceLeases => Tables.CronOccurrenceLeases;
}
