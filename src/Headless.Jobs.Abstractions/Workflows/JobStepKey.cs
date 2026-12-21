// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Immutable typed contract identifying a workflow step output or typed fan-out group output by its durable
/// <see cref="Name"/> and schema <see cref="Version"/>.
/// </summary>
/// <typeparam name="T">The CLR type serialized and deserialized for this step output.</typeparam>
/// <remarks>
/// Declare each key once and share it between workflow authoring (<see cref="JobWorkflowNodeBuilder.Named{T}"/> or
/// <see cref="JobWorkflowNodeBuilder.FanOut{T}"/>), the producer (<see cref="JobContext.SetResult{T}"/>), and readers
/// (<see cref="JobContext.GetStepResultAsync{T}"/> or <see cref="JobContext.GetJoinBranchResultsAsync{T}"/>).
/// The store persists only <see cref="Name"/> and <see cref="Version"/> and compares both ordinally; bump
/// <see cref="Version"/> whenever the serialized schema changes incompatibly.
/// </remarks>
[PublicAPI]
public sealed record JobStepKey<T>
{
    /// <summary>Initializes a new step result key after validating <paramref name="name"/> and <paramref name="version"/>.</summary>
    /// <param name="name">Stable output name unique across a workflow's scalar producers and fan-out groups.</param>
    /// <param name="version">Schema version compared ordinally against persisted rows.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> or <paramref name="version"/> violates <see cref="JobContract"/> identity rules.
    /// </exception>
    public JobStepKey(string name, string version)
    {
        Name = JobContract.ValidateName(name);
        Version = JobContract.ValidateVersion(version);
    }

    /// <summary>Stable output name compared ordinally across stores.</summary>
    public string Name { get; }

    /// <summary>Schema version compared ordinally across stores.</summary>
    public string Version { get; }
}
