// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

/// <summary>
/// Restores the job's persisted <see cref="JobExecutionState.Culture"/> and
/// <see cref="JobExecutionState.UICulture"/> around every handler attempt via
/// <see cref="CultureHelper.Use(CultureInfo, CultureInfo?)"/>.
/// Runs inside the frame awaiting the handler so the <see cref="AsyncLocal{T}"/>-backed thread cultures flow into the
/// handler and always revert on dispose.
/// </summary>
public sealed class CultureRestoreExecuteMiddleware(ILogger<CultureRestoreExecuteMiddleware>? logger = null)
    : IJobExecuteMiddleware
{
    /// <inheritdoc/>
    public async Task<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(next);

        using var scope = JobCultureValidation.EnterCultureScope(
            context.Execution.Culture,
            context.Execution.UICulture,
            logger
        );

        return await next(cancellationToken).ConfigureAwait(false);
    }
}
