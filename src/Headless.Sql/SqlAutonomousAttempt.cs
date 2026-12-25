// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Headless.Sql;

/// <summary>
/// One attempt of <see cref="SqlAutonomousTransaction.RetryAsync{T}" />: it records whether the attempt opened its
/// connection and whether its commit started, which decide whether its fault may be retried.
/// </summary>
[PublicAPI]
public sealed class SqlAutonomousAttempt
{
    /// <summary>Gets whether the attempt started its commit; a fault raised from then on is never retried.</summary>
    public bool CommitStarted { get; private set; }

    /// <summary>Gets whether the attempt opened its connection; a command that times out from then on is never repeated.</summary>
    public bool ConnectionOpened { get; private set; }

    /// <summary>
    /// Marks the connection as open. Call it immediately after the open: PostgreSQL's driver reports a command that ran
    /// past its timeout and a connection it could not open in time as the same transient fault, and only the second is
    /// worth another attempt.
    /// </summary>
    public void MarkConnectionOpened() => ConnectionOpened = true;

    /// <summary>
    /// Marks the commit as started. Call it immediately before the commit: a fault raised by the commit may come
    /// from a transaction the server already committed, so a retry could apply the attempt twice.
    /// </summary>
    public void MarkCommitStarted() => CommitStarted = true;

    /// <summary>Returns whether another attempt may run after this one failed with <paramref name="fault" />.</summary>
    internal bool MayRetry(Exception fault, CancellationToken cancellationToken) =>
        !CommitStarted
        && !(ConnectionOpened && CommandTimeoutFaults.IsDriverTimeout(fault))
        && RelationalTransientFaults.IsTransient(fault, cancellationToken);
}
