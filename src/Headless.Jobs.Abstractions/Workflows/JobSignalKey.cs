// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Immutable typed contract identifying a workflow wait signal by its durable <see cref="Name"/> and schema
/// <see cref="Version"/>.
/// </summary>
/// <typeparam name="T">The non-null CLR type serialized and deserialized for this signal payload.</typeparam>
/// <remarks>
/// Declare each key once and share it between workflow authoring (<see cref="JobWorkflowNodeBuilder.WaitFor{T}"/> or
/// <see cref="JobDecisionPathBuilder.WaitFor{T}"/>), the sender (<see cref="IJobScheduler.SignalAsync{T}(JobSignalKey{T},string,T,CancellationToken)"/>),
/// and downstream readers (<see cref="JobContext.GetSignalAsync{T}"/>). The store persists only <see cref="Name"/> and
/// <see cref="Version"/> and compares both ordinally; bump <see cref="Version"/> whenever the serialized schema changes
/// incompatibly.
/// </remarks>
[PublicAPI]
public sealed record JobSignalKey<T>
    where T : notnull
{
    /// <summary>Initializes a new signal key after validating <paramref name="name"/> and <paramref name="version"/>.</summary>
    /// <param name="name">Stable signal name compared ordinally across stores.</param>
    /// <param name="version">Schema version compared ordinally against persisted waits and signals.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> or <paramref name="version"/> violates <see cref="JobContract"/> identity rules.
    /// </exception>
    public JobSignalKey(string name, string version)
    {
        Name = JobContract.ValidateName(name);
        Version = JobContract.ValidateVersion(version);
    }

    /// <summary>Stable signal name compared ordinally across stores.</summary>
    public string Name { get; }

    /// <summary>Schema version compared ordinally across stores.</summary>
    public string Version { get; }
}
