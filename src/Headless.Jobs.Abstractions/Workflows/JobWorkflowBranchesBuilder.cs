// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Collects the branches of a fan-out inside <see cref="JobWorkflowNodeBuilder.FanOut"/>. Each branch is a single step
/// that runs in parallel with the others once the fan-out node succeeds; a branch cannot have its own continuations.
/// </summary>
[PublicAPI]
public sealed class JobWorkflowBranchesBuilder
{
    private readonly JobWorkflowBuilder _owner;
    private readonly List<JobWorkflowNodeBuilder> _nodes = [];

    internal JobWorkflowBranchesBuilder(JobWorkflowBuilder owner)
    {
        _owner = owner;
    }

    internal IReadOnlyList<JobWorkflowNodeBuilder> Nodes => _nodes;

    /// <summary>Adds a branch that runs the job whose request is <paramref name="payload"/>.</summary>
    /// <typeparam name="TRequest">The request payload type used to resolve the generated descriptor.</typeparam>
    /// <param name="payload">The request payload of the branch.</param>
    /// <param name="options">Optional per-branch options.</param>
    /// <returns>This builder, to add more branches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The owning chain has already been built.</exception>
    public JobWorkflowBranchesBuilder Add<TRequest>(TRequest payload, JobOptions? options = null)
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return _Add(jobType: null, payload, typeof(TRequest), options);
    }

    /// <summary>Adds a branch that runs a job which takes no arguments.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class the branch runs.</typeparam>
    /// <param name="options">Optional per-branch options.</param>
    /// <returns>This builder, to add more branches.</returns>
    /// <exception cref="InvalidOperationException">The owning chain has already been built.</exception>
    public JobWorkflowBranchesBuilder Add<TJob>(JobOptions? options = null)
        where TJob : IJob
    {
        return _Add(typeof(TJob), payload: null, payloadType: null, options);
    }

    private JobWorkflowBranchesBuilder _Add(Type? jobType, object? payload, Type? payloadType, JobOptions? options)
    {
        _owner.EnsureNotBuilt();
        _nodes.Add(new JobWorkflowNodeBuilder(_owner, jobType, payload, payloadType, options, executionTime: null));

        return this;
    }
}
