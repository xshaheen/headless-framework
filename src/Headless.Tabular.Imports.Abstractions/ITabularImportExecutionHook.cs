// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>
/// Optional execution and lifecycle hook for confirmed tabular import runs. Register host-wide hooks through
/// <c>tabular.AddExecutionHook&lt;THook&gt;()</c> (or implement this interface directly on an
/// <see cref="ITabularImportHandler{TRow}" />) to establish ambient context such as <c>ICurrentPrincipalAccessor</c>
/// around confirm execution and react after a run settles as completed or failed.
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
