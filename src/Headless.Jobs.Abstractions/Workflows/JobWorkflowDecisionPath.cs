// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// One immutable declared path on a frozen decider <see cref="JobWorkflowNode"/>. An empty path has a
/// <see langword="null"/> <see cref="Root"/>.
/// </summary>
[PublicAPI]
public sealed class JobWorkflowDecisionPath
{
    internal JobWorkflowDecisionPath(JobDecisionPath path, JobWorkflowNode? root)
    {
        Path = path;
        Root = root;
    }

    /// <summary>The validated decision path contract.</summary>
    public JobDecisionPath Path { get; }

    /// <summary>
    /// The path root node gated by <see cref="RunCondition.OnDecision"/>, or <see langword="null"/> for an empty path.
    /// </summary>
    public JobWorkflowNode? Root { get; }
}
