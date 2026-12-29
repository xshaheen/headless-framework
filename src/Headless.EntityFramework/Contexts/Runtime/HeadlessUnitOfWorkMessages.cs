// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework;

/// <summary>
/// Exception messages the save pipeline and the outbox dispatcher share, so a mis-wired save fails with the
/// same remedy wherever the check trips.
/// </summary>
internal static class HeadlessUnitOfWorkMessages
{
    /// <summary>
    /// A save inside a caller-owned transaction carried integration events, but no unit of work owns that
    /// transaction (none is active, or the active one is resource-less or on another resource).
    /// </summary>
    public const string CallerOwnedTransactionWithoutUnitOfWork =
        "SaveChanges ran inside a caller-owned transaction that no unit of work owns, so integration events and jobs "
        + "would dispatch non-atomically. Run the work in IUnitOfWorkFactory.RunAsync(db, …), which begins the "
        + "transaction, or enlist the transaction you began with Enlist(db, transaction).";
}
