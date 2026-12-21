// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Configures a single fan-out branch inside <see cref="JobWorkflowBranchesBuilder"/>. Branches carry no continuations.
/// </summary>
[PublicAPI]
public sealed class JobWorkflowBranchBuilder
{
    private readonly JobWorkflowNodeBuilder _node;

    internal JobWorkflowBranchBuilder(JobWorkflowNodeBuilder node)
    {
        _node = node;
    }

    /// <summary>
    /// Sets a display label on this branch, validated against <see cref="JobContract"/> name rules. Inside a typed
    /// fan-out, a branch label is independent of the group's shared output key.
    /// </summary>
    /// <param name="label">The branch label.</param>
    /// <returns>This builder for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="label"/> violates job contract identity rules.</exception>
    /// <exception cref="InvalidOperationException">
    /// The branch already has a label, or the owning workflow has already been built.
    /// </exception>
    public JobWorkflowBranchBuilder Named(string label)
    {
        _node.Named(label);
        return this;
    }
}
