// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Tabular;

/// <summary>
/// Optional execution and lifecycle hook for confirmed tabular import runs. Register host-wide hooks through
/// <c>tabular.AddExecutionHook&lt;THook&gt;()</c> (or implement this interface directly on an
/// <see cref="ITabularImportHandler{TRow}" />) to establish ambient context such as <c>ICurrentPrincipalAccessor</c>
/// around confirm execution, enlist completion side effects atomically with run completion, and react after a run
/// settles as completed or failed.
/// </summary>
public interface ITabularImportExecutionHook
{
    /// <summary>
    /// Wraps confirm execution for <paramref name="run" />. Establish ambient context (such as
    /// <c>ICurrentPrincipalAccessor</c> or logging scopes) before invoking <paramref name="next" /> so
    /// <see cref="AsyncLocal{T}" /> state flows into every chunk commit and terminal callback and disposes when
    /// execution exits.
    /// </summary>
    ValueTask OnExecuteConfirmAsync(
        TabularImportRun run,
        Func<CancellationToken, ValueTask> next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);

    /// <summary>
    /// Invoked inside the same <see cref="IUnitOfWork" /> transaction as the durable transition of
    /// <paramref name="completingRun" /> to <see cref="TabularImportStatus.Completed" />. Enlist audit rows with
    /// <c>IAuditLog&lt;TContext&gt;.LogAsync(unitOfWork, request)</c>, <c>unitOfWork.Outbox</c> messages, or
    /// <c>unitOfWork.Jobs</c> follow-up jobs here so they commit or roll back atomically with run completion.
    /// </summary>
    /// <remarks>
    /// The PostgreSQL and SQL Server import stores pass a unit over their own ADO.NET connection. A <c>DbContext</c> you
    /// inject does not take part in it: its <c>SaveChanges</c>, and an <c>IAuditLog&lt;TContext&gt;.LogAsync</c> call
    /// without the unit, commit on their own. An enlisted write must target the import store's database. The in-memory
    /// store's unit has no transaction, so it refuses enlisted relational writes.
    /// <para>
    /// Runs inside the ambient scope established by <see cref="OnExecuteConfirmAsync" />. Throwing, calling
    /// <see cref="IUnitOfWork.MarkRollbackOnly" />, or ending the unit early rolls back the
    /// <see cref="TabularImportStatus.Completed" /> transition and releases the lease so a subsequent retry runs
    /// completion and this hook again. A transient relational fault before commit may replay this hook on the same
    /// scoped instance; keep hook work idempotent within the transaction.
    /// </para>
    /// </remarks>
    ValueTask OnCompletingAsync(
        IUnitOfWork unitOfWork,
        TabularImportRun completingRun,
        CancellationToken cancellationToken
    ) => ValueTask.CompletedTask;

    /// <summary>
    /// Invoked after <paramref name="run" /> has durably settled as <see cref="TabularImportStatus.Completed" />.
    /// </summary>
    /// <remarks>
    /// Runs inside the ambient scope established by <see cref="OnExecuteConfirmAsync" />. Exceptions thrown here are
    /// logged and do not revert the already-committed terminal status or block remaining hooks.
    /// </remarks>
    ValueTask OnCompletedAsync(TabularImportRun run, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>
    /// Invoked after <paramref name="run" /> has durably settled as <see cref="TabularImportStatus.Failed" />.
    /// </summary>
    /// <remarks>
    /// Runs inside the ambient scope established by <see cref="OnExecuteConfirmAsync" />. Exceptions thrown here are
    /// logged and do not hide the primary <see cref="TabularException" /> or block remaining hooks.
    /// </remarks>
    ValueTask OnFailedAsync(TabularImportRun run, Exception exception, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}
