// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Notifications;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>Provider fixture contract for the shared notification ledger conformance suite.</summary>
public interface INotificationLedgerFixture
{
    /// <summary>Registers the provider under test on <paramref name="setup"/>.</summary>
    void ConfigureNotifications(HeadlessNotificationsSetupBuilder setup);

    /// <summary>Whether the provider supports relational database transactions and schema provisioning.</summary>
    bool IsRelational { get; }

    /// <summary>Creates a new unopened database connection for relational providers, or <see langword="null"/> for in-memory.</summary>
    DbConnection? CreateConnection();

    /// <summary>
    /// Runs <paramref name="operation"/> through <c>RunAsync</c> in a unit the ledger can enlist in: over a new
    /// connection, or resource-less for InMemory.
    /// </summary>
    Task RunEnlistableAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    );

    /// <summary>Ages a row's <c>lease_expires_at</c> into the past so tests verify expiry without wall-clock waits.</summary>
    Task ShiftLeaseIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken);

    /// <summary>Ages a row's <c>updated_at</c> into the past so tests verify idle abandonment sweep without waits.</summary>
    Task ShiftUpdatedAtIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken);

    /// <summary>Ages a row's <c>created_at</c> into the past, as if it had been dispatched that long ago.</summary>
    Task ShiftCreatedAtIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken);
}
