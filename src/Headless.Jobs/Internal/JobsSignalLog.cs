// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Jobs.Internal;

internal static partial class JobsSignalLog
{
    [LoggerMessage(
        EventId = 3245,
        Level = LogLevel.Warning,
        Message = "Unmatched early workflow signal reply expired without a wait claiming it: signal '{SignalName}', occurrence '{Occurrence}', scope '{Scope}'."
    )]
    internal static partial void UnmatchedEarlyReplyExpired(
        ILogger logger,
        string signalName,
        string occurrence,
        string scope
    );

    [LoggerMessage(
        EventId = 3246,
        Level = LogLevel.Warning,
        Message = "Discarded early signal reply with version '{ActualVersion}' while arming wait {WaitJobId} in workflow {WorkflowId} expecting signal '{SignalName}' version '{ExpectedVersion}' (occurrence '{Occurrence}'); the wait remains armed."
    )]
    internal static partial void EarlyReplyVersionMismatchDiscarded(
        ILogger logger,
        Guid workflowId,
        Guid waitJobId,
        string signalName,
        string occurrence,
        string expectedVersion,
        string actualVersion
    );
}
