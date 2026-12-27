// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using Headless.UnitOfWork;

namespace Headless.AuditLog;

/// <summary>
/// The instruments of the <see cref="AuditLogDiagnostics.MeterName"/> meter. A row is counted once the transaction
/// that wrote it commits, never when it is written, so a rolled-back write counts nothing.
/// </summary>
/// <remarks>
/// The meter comes from the host's <see cref="IMeterFactory"/>, so each service provider has its own and two hosts in
/// one process never count into each other.
/// </remarks>
internal sealed class AuditLogMetrics
{
    internal const string RowsWrittenName = "headless.audit_log.rows.written";

    internal const string RowsPurgedName = "headless.audit_log.rows.purged";

    /// <summary>Which storage wrote the rows: <c>postgresql</c>, <c>sqlserver</c>, or <c>entity_framework</c>.</summary>
    internal const string TagStorage = "headless.audit_log.storage";

    internal const string StoragePostgreSql = "postgresql";

    internal const string StorageSqlServer = "sqlserver";

    internal const string StorageEntityFramework = "entity_framework";

    private readonly Counter<long> _rowsWritten;
    private readonly Counter<long> _rowsPurged;

    public AuditLogMetrics(IMeterFactory meterFactory)
    {
#pragma warning disable CA2000 // The IMeterFactory owns and disposes the meters it creates.
        var meter = meterFactory.Create(AuditLogDiagnostics.MeterName);
#pragma warning restore CA2000

        _rowsWritten = meter.CreateCounter<long>(
            RowsWrittenName,
            unit: "{row}",
            description: "Audit rows committed, by storage kind. Rows written into a transaction begun outside a unit "
                + "of work are not counted, because their commit is not observable."
        );
        _rowsPurged = meter.CreateCounter<long>(
            RowsPurgedName,
            unit: "{row}",
            description: "Audit rows purged by retention, by storage kind."
        );
    }

    /// <summary>
    /// Whether anything listens to the counter, so a write skips the commit bookkeeping when nothing does.
    /// </summary>
    public bool Enabled => _rowsWritten.Enabled;

    /// <summary>Counts rows whose transaction already committed.</summary>
    public void RowsCommitted(string storage, int count)
    {
        if (count <= 0 || !_rowsWritten.Enabled)
        {
            return;
        }

        _rowsWritten.Add(count, new KeyValuePair<string, object?>(TagStorage, storage));
    }

    /// <summary>Counts rows purged by retention.</summary>
    public void RowsPurged(string storage, int count)
    {
        if (count <= 0 || !_rowsPurged.Enabled)
        {
            return;
        }

        _rowsPurged.Add(count, new KeyValuePair<string, object?>(TagStorage, storage));
    }

    /// <summary>
    /// Counts rows written inside <paramref name="transaction"/> once the unit that carries it commits, and returns
    /// <see langword="false"/> without counting when <paramref name="unit"/> does not carry that transaction: the
    /// caller began it outside a unit of work, so nothing reports its commit.
    /// </summary>
    public bool CountWhenCommitted(IUnitOfWork? unit, DbTransaction transaction, string storage, int count)
    {
        if (count <= 0 || !_rowsWritten.Enabled || !Carries(unit, transaction))
        {
            return false;
        }

        unit.OnCompleted(() =>
        {
            RowsCommitted(storage, count);

            return ValueTask.CompletedTask;
        });

        return true;
    }

    /// <summary>Whether <paramref name="unit"/> is live on <paramref name="transaction"/>.</summary>
    public static bool Carries([NotNullWhen(true)] IUnitOfWork? unit, DbTransaction transaction)
    {
        return unit?.Resource is IRelationalUnitOfWorkResource resource
            && ReferenceEquals(resource.Transaction, transaction);
    }
}
