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

    /// <summary>
    /// Attaches one static compensation undo to this fan-out branch using a request payload resolved at enqueue.
    /// </summary>
    /// <typeparam name="TRequest">The undo request payload type.</typeparam>
    /// <param name="payload">The undo request payload.</param>
    /// <param name="options">Optional compensation policy overrides, operation key, and attempt timeout.</param>
    /// <returns>This branch builder for fluent chaining.</returns>
    public JobWorkflowBranchBuilder CompensateWith<TRequest>(TRequest payload, JobCompensationOptions? options = null)
        where TRequest : notnull
    {
        _node.CompensateWith(payload, options);
        return this;
    }

    /// <summary>
    /// Attaches one static compensation undo to this fan-out branch using a job that takes no arguments.
    /// </summary>
    /// <typeparam name="TJob">The no-arg <c>[Job]</c> class to run during rollback.</typeparam>
    /// <param name="options">Optional compensation policy overrides, operation key, and attempt timeout.</param>
    /// <returns>This branch builder for fluent chaining.</returns>
    public JobWorkflowBranchBuilder CompensateWith<TJob>(JobCompensationOptions? options = null)
        where TJob : IJob
    {
        _node.CompensateWith<TJob>(options);
        return this;
    }
}
