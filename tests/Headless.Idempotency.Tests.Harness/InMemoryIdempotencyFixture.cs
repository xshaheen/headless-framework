// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Fencing;
using Headless.Idempotency;
using Headless.Idempotency.InMemory;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>
/// The in-memory provider as a fixture: the conformance suite's in-memory leaf, and the model the differential oracle
/// runs every history against. Every host it configures shares one record table, the way hosts built by a relational
/// fixture share one database, and units are resource-less.
/// </summary>
public class InMemoryIdempotencyFixture : IIdempotencyFixture, IDisposable
{
    private readonly InMemoryIdempotencyStorage _storage = new();

    public bool RunsUnitsOnConnections => false;

    public void ConfigureIdempotency(HeadlessIdempotencySetupBuilder setup)
    {
        setup.RegisterExtension(new InMemoryIdempotencyOptionsExtension(_storage));
    }

    public DbConnection CreateConnection()
    {
        throw new NotSupportedException("The in-memory provider has no database; this scenario does not apply.");
    }

    public Task RunOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("The in-memory provider has no database; this scenario does not apply.");
    }

    public ValueTask<IUnitOfWork> BeginOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("The in-memory provider has no database; this scenario does not apply.");
    }

    public Task<StoredRecord?> ReadRecordAsync(IdempotencyRecordKey key, CancellationToken cancellationToken)
    {
        var row = _storage.Table.Read(key);

        return Task.FromResult(
            row is null
                ? null
                : new StoredRecord(
                    row.Lease.State == RowLeaseState.Settled
                        ? IdempotencyRecordStatus.Completed
                        : IdempotencyRecordStatus.Pending,
                    row.Fingerprint.Algorithm,
                    row.Fingerprint.Hash.ToArray(),
                    row.Lease.State is RowLeaseState.Active or RowLeaseState.Settled ? row.Lease.Generation : null,
                    row.Lease.State == RowLeaseState.Active ? row.Lease.ExpiresAt : null,
                    row.Result?.Payload.ToArray(),
                    row.Result?.Contract,
                    row.RetentionUntil,
                    row.RecoveryPoint?.Name,
                    row.RecoveryPoint?.State.ToArray(),
                    row.RecoveryPoint?.Contract
                )
        );
    }

    public Task ShiftRecordIntoPastAsync(IdempotencyRecordKey key, TimeSpan by, CancellationToken cancellationToken)
    {
        var row = _storage.Table.Read(key);
        row.Should().NotBeNull("the record to age must exist");
        _storage.Table.Write(key, row! with { RetentionUntil = row.RetentionUntil - by });

        return Task.CompletedTask;
    }

    public Task ShiftLeaseIntoPastAsync(IdempotencyRecordKey key, TimeSpan by, CancellationToken cancellationToken)
    {
        var row = _storage.Table.Read(key);
        row.Should().NotBeNull("the lease to age must exist");
        row!.Lease.State.Should().Be(RowLeaseState.Active, "the lease to age must exist");
        _storage.Table.Write(key, row with { Lease = row.Lease with { ExpiresAt = row.Lease.ExpiresAt - by } });

        return Task.CompletedTask;
    }

    public Task TouchAsync(IUnitOfWork unit, CancellationToken cancellationToken)
    {
        // A resource-less unit has no transaction to begin; the unit is live from the moment it is begun.
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _storage.Dispose();
        }
    }
}
