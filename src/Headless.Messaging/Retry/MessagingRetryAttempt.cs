// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Retry;

internal readonly record struct MessagingRetryAttempt(
    OperateResult Result,
    bool CanRetry,
    bool BypassClassification = false,
    bool ForceStop = false
)
{
    public static MessagingRetryAttempt Completed(OperateResult result)
    {
        return new(result, CanRetry: false);
    }

    public static MessagingRetryAttempt Retryable(OperateResult result, bool bypassClassification = false)
    {
        return new(result, CanRetry: true, bypassClassification);
    }

    /// <summary>
    /// A failure no retry can fix: it ends the burst without asking the retry strategy, and the owning pipeline
    /// persists it as a terminal failure.
    /// </summary>
    public static MessagingRetryAttempt Permanent(OperateResult result)
    {
        return new(result, CanRetry: true, ForceStop: true);
    }
}
