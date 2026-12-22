// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Authors the steps that run when a decider selects a specific <see cref="JobDecisionPath"/>. The first <c>Then</c>
/// call creates the path root (gated by <see cref="RunCondition.OnDecision"/>); subsequent <c>Then</c> calls on this
/// builder or on the returned <see cref="JobWorkflowNodeBuilder"/> extend that path.
/// </summary>
[PublicAPI]
public sealed class JobDecisionPathBuilder
{
    private readonly JobWorkflowBuilder _owner;
    private readonly string _decisionPath;
    private JobWorkflowNodeBuilder? _tail;
    private bool _closed;

    internal JobDecisionPathBuilder(JobWorkflowBuilder owner, string decisionPath)
    {
        _owner = owner;
        _decisionPath = decisionPath;
    }

    internal JobWorkflowNodeBuilder? Root { get; private set; }

    internal void Close() => _closed = true;

    /// <summary>
    /// Attaches the next step on this decision path using a request payload whose descriptor is resolved at enqueue.
    /// The first call creates the path root.
    /// </summary>
    public JobWorkflowNodeBuilder Then<TRequest>(TRequest payload, JobOptions? options = null)
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return _AddStep(jobType: null, payload, typeof(TRequest), options, executionTime: null);
    }

    /// <summary>Authors this path step at an explicit execution instant. The first call creates the path root.</summary>
    public JobWorkflowNodeBuilder Then<TRequest>(
        TRequest payload,
        DateTimeOffset executionTime,
        JobOptions? options = null
    )
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return _AddStep(jobType: null, payload, typeof(TRequest), options, executionTime);
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowNodeBuilder Then<TRequest>(TRequest payload, DateTime executionTime, JobOptions? options = null)
        where TRequest : notnull =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>Attaches the next step on this decision path as a job that takes no arguments. The first call creates the path root.</summary>
    public JobWorkflowNodeBuilder Then<TJob>(JobOptions? options = null)
        where TJob : IJob
    {
        return _AddStep(typeof(TJob), payload: null, payloadType: null, options, executionTime: null);
    }

    /// <summary>Authors this no-argument path step at an explicit execution instant. The first call creates the path root.</summary>
    public JobWorkflowNodeBuilder Then<TJob>(DateTimeOffset executionTime, JobOptions? options = null)
        where TJob : IJob
    {
        return _AddStep(typeof(TJob), payload: null, payloadType: null, options, executionTime);
    }

    /// <summary>Rejects implicit DateTime conversion; supply an explicit DateTimeOffset instant.</summary>
    [Obsolete(
        "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset.",
        error: true
    )]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public JobWorkflowNodeBuilder Then<TJob>(DateTime executionTime, JobOptions? options = null)
        where TJob : IJob =>
        throw new NotSupportedException(
            "Pass an explicit DateTimeOffset instant. Convert wall-clock times with an explicit time zone or offset."
        );

    /// <summary>
    /// Attaches a durable workflow wait on this decision path. The first call creates the path root (gated by
    /// <see cref="RunCondition.OnDecision"/>); subsequent calls extend the path on success.
    /// </summary>
    /// <typeparam name="T">The non-null signal payload type declared by <paramref name="key"/>.</typeparam>
    /// <param name="key">The immutable signal contract shared by the workflow, sender, and downstream readers.</param>
    /// <param name="occurrence">Unique business identity for this reply, validated like a stable name and compared ordinally.</param>
    /// <param name="timeout">Positive, finite, non-overflowing duration counted from the parent's stored terminal stamp.</param>
    /// <returns>The new wait node handle.</returns>
    public JobWorkflowNodeBuilder WaitFor<T>(JobSignalKey<T> key, string occurrence, TimeSpan timeout)
        where T : notnull
    {
        Argument.IsNotNull(key);
        var validatedOccurrence = JobContract.ValidateName(occurrence);
        var validatedTimeout = JobContract.ValidateWaitTimeout(timeout, nameof(timeout));

        if (_closed)
        {
            throw new InvalidOperationException("Cannot add steps after Path(...) has completed.");
        }

        _owner.EnsureNotBuilt();

        if (Root is null)
        {
            var root = new JobWorkflowNodeBuilder(
                _owner,
                jobType: null,
                payload: null,
                payloadType: null,
                options: null,
                executionTime: null,
                decisionPath: _decisionPath,
                signalName: key.Name,
                signalVersion: key.Version,
                signalOccurrence: validatedOccurrence,
                waitTimeout: validatedTimeout
            );
            Root = root;
            _tail = root;
            return root;
        }

        while (_tail!.OnSuccessNode is { } advanced)
        {
            _tail = advanced;
        }

        var next = _tail.AddWaitStep(key.Name, key.Version, validatedOccurrence, validatedTimeout);
        _tail = next;
        return next;
    }

    private JobWorkflowNodeBuilder _AddStep(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobOptions? options,
        DateTimeOffset? executionTime
    )
    {
        if (_closed)
        {
            throw new InvalidOperationException("Cannot add steps after Path(...) has completed.");
        }

        _owner.EnsureNotBuilt();

        if (Root is null)
        {
            var root = new JobWorkflowNodeBuilder(
                _owner,
                jobType,
                payload,
                payloadType,
                options,
                executionTime,
                decisionPath: _decisionPath
            );
            Root = root;
            _tail = root;
            return root;
        }

        while (_tail!.OnSuccessNode is { } advanced)
        {
            _tail = advanced;
        }

        var next = _tail.AddSuccessStep(jobType, payload, payloadType, options, executionTime);
        _tail = next;
        return next;
    }
}
