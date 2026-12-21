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
    private readonly string? _resultName;
    private readonly string? _resultVersion;
    private readonly List<JobWorkflowNodeBuilder> _nodes = [];
    private bool _closed;

    internal JobWorkflowBranchesBuilder(
        JobWorkflowBuilder owner,
        string? resultName = null,
        string? resultVersion = null
    )
    {
        _owner = owner;
        _resultName = resultName;
        _resultVersion = resultVersion;
    }

    internal IReadOnlyList<JobWorkflowNodeBuilder> Nodes => _nodes;

    internal void Close() => _closed = true;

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

        return _Add(jobType: null, payload, typeof(TRequest), options, configure: null);
    }

    /// <summary>
    /// Adds a branch that runs the job whose request is <paramref name="payload"/> and configures the branch (such as
    /// assigning a display label).
    /// </summary>
    /// <typeparam name="TRequest">The request payload type used to resolve the generated descriptor.</typeparam>
    /// <param name="payload">The request payload of the branch.</param>
    /// <param name="configure">Configures branch metadata such as its label.</param>
    /// <returns>This builder, to add more branches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The owning workflow has already been built.</exception>
    public JobWorkflowBranchesBuilder Add<TRequest>(
        TRequest payload,
        [InstantHandle] Action<JobWorkflowBranchBuilder> configure
    )
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);
        Argument.IsNotNull(configure);

        return _Add(jobType: null, payload, typeof(TRequest), options: null, configure);
    }

    /// <summary>
    /// Adds a branch that runs the job whose request is <paramref name="payload"/> with <paramref name="options"/> and
    /// branch configuration.
    /// </summary>
    /// <typeparam name="TRequest">The request payload type used to resolve the generated descriptor.</typeparam>
    /// <param name="payload">The request payload of the branch.</param>
    /// <param name="options">Optional per-branch options.</param>
    /// <param name="configure">Configures branch metadata such as its label.</param>
    /// <returns>This builder, to add more branches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The owning workflow has already been built.</exception>
    public JobWorkflowBranchesBuilder Add<TRequest>(
        TRequest payload,
        JobOptions? options,
        [InstantHandle] Action<JobWorkflowBranchBuilder> configure
    )
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);
        Argument.IsNotNull(configure);

        return _Add(jobType: null, payload, typeof(TRequest), options, configure);
    }

    /// <summary>Adds a branch that runs a job which takes no arguments.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class the branch runs.</typeparam>
    /// <param name="options">Optional per-branch options.</param>
    /// <returns>This builder, to add more branches.</returns>
    /// <exception cref="InvalidOperationException">The owning chain has already been built.</exception>
    public JobWorkflowBranchesBuilder Add<TJob>(JobOptions? options = null)
        where TJob : IJob
    {
        return _Add(typeof(TJob), payload: null, payloadType: null, options, configure: null);
    }

    /// <summary>
    /// Adds a branch that runs a job which takes no arguments and configures the branch (such as assigning a display
    /// label).
    /// </summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class the branch runs.</typeparam>
    /// <param name="configure">Configures branch metadata such as its label.</param>
    /// <returns>This builder, to add more branches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The owning workflow has already been built.</exception>
    public JobWorkflowBranchesBuilder Add<TJob>([InstantHandle] Action<JobWorkflowBranchBuilder> configure)
        where TJob : IJob
    {
        Argument.IsNotNull(configure);

        return _Add(typeof(TJob), payload: null, payloadType: null, options: null, configure);
    }

    /// <summary>
    /// Adds a branch that runs a job which takes no arguments with <paramref name="options"/> and branch configuration.
    /// </summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class the branch runs.</typeparam>
    /// <param name="options">Optional per-branch options.</param>
    /// <param name="configure">Configures branch metadata such as its label.</param>
    /// <returns>This builder, to add more branches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The owning workflow has already been built.</exception>
    public JobWorkflowBranchesBuilder Add<TJob>(
        JobOptions? options,
        [InstantHandle] Action<JobWorkflowBranchBuilder> configure
    )
        where TJob : IJob
    {
        Argument.IsNotNull(configure);

        return _Add(typeof(TJob), payload: null, payloadType: null, options, configure);
    }

    private JobWorkflowBranchesBuilder _Add(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobOptions? options,
        Action<JobWorkflowBranchBuilder>? configure
    )
    {
        if (_closed)
        {
            throw new InvalidOperationException("Cannot add branches after FanOut(...) has completed.");
        }

        _owner.EnsureNotBuilt();
        var node = new JobWorkflowNodeBuilder(_owner, jobType, payload, payloadType, options, executionTime: null);
        if (_resultName is not null)
        {
            node.BindGroupResult(_resultName, _resultVersion!);
        }

        if (configure is not null)
        {
            configure(new JobWorkflowBranchBuilder(node));
            _owner.EnsureNotBuilt();
        }

        _nodes.Add(node);

        return this;
    }
}
