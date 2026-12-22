// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Jobs.Internal;

internal static partial class JobsSignalLog
{
    [LoggerMessage(
        EventId = 3245,
        Level = LogLevel.Warning,
        Message = "Unmatched early workflow signal reply expired without a wait claiming it: signal '{SignalName}', version '{Version}', scopeKind '{ScopeKind}'."
    )]
    internal static partial void UnmatchedEarlyReplyExpired(
        ILogger logger,
        string signalName,
        string version,
        string scopeKind
    );

    [LoggerMessage(
        EventId = 3246,
        Level = LogLevel.Warning,
        Message = "Discarded early signal reply with version '{ActualVersion}' while arming wait {WaitJobId} in workflow {WorkflowId} expecting signal '{SignalName}' version '{ExpectedVersion}'; the wait remains armed."
    )]
    internal static partial void EarlyReplyVersionMismatchDiscarded(
        ILogger logger,
        Guid workflowId,
        Guid waitJobId,
        string signalName,
        string expectedVersion,
        string actualVersion
    );
}
