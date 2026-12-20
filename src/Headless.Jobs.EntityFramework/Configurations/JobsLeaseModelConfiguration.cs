// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Jobs;

/// <summary>
/// Teaches a Jobs model to judge lease expiry by the database clock, so a query that filters on a live lease
/// (<c>WhereLeaseLive</c>, <c>WhereLeaseGrantable</c>) asks the database what time it is instead of trusting the
/// node's clock, and declares filtered active-lease indexes over the final lease column names. Every path that builds
/// a Jobs model runs it, which is also where an unsupported provider fails.
/// </summary>
internal static class JobsLeaseModelConfiguration
{
    private static readonly string _ActiveStateLiteral = ((short)RowLeaseState.Active).ToString(
        CultureInfo.InvariantCulture
    );

    internal static void Configure(ModelBuilder builder, Type timeJobType, Type? occurrenceType, DbContext context)
    {
        builder.UseFencingDatabaseClock(JobsSqlDialects.Resolve(context));
        _ConfigureActiveLeaseIndex(builder, timeJobType, context);
        if (occurrenceType is not null)
        {
            _ConfigureActiveLeaseIndex(builder, occurrenceType, context);
        }
    }

    private static void _ConfigureActiveLeaseIndex(ModelBuilder builder, Type entityType, DbContext context)
    {
        var entity = builder.Model.FindEntityType(entityType);
        if (entity is null || entity.GetTableName() is not { } tableName)
        {
            return;
        }

        var lease = entity.FindComplexProperty(nameof(TimeJobEntity.Lease));
        if (lease is null || lease.ClrType != typeof(RowLeaseSnapshot))
        {
            return;
        }

        var table = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var stateColumn = lease.ComplexType.FindProperty(nameof(RowLeaseSnapshot.State))?.GetColumnName(table);
        var statusProp = entity.FindProperty(nameof(TimeJobEntity.Status));

        if (stateColumn is null || statusProp is null)
        {
            return;
        }

        // EF Core 10 cannot declare an index directly over ComplexProperty members, so the index keys on Status
        // and filters on the active LeaseState column. Because only currently leased rows have LeaseState = Active,
        // the index stays O(active concurrency) regardless of table history or future-scheduled Idle backlog,
        // serving GetTimeJobLockedOwnerCountsAsync, GetActiveOwnerIdsAsync, and stalled/dead-node reclaim queries.
        var style = JobsStorageNaming.StyleOf(context);
        var sql = context.GetService<ISqlGenerationHelper>();
        var indexName = HeadlessStorageNaming.IndexName(style, tableName, "ActiveLease");
        var index = entity.FindIndex(indexName) ?? entity.AddIndex([statusProp], indexName);
        index.SetDatabaseName(indexName);
        index.SetFilter($"{sql.DelimitIdentifier(stateColumn)} = {_ActiveStateLiteral}");
    }
}
