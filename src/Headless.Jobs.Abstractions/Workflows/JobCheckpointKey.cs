// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Immutable typed contract identifying a durable per-job checkpoint by its <see cref="Name"/> and schema
/// <see cref="Version"/>.
/// </summary>
/// <typeparam name="T">The CLR type serialized and deserialized for this checkpoint.</typeparam>
/// <remarks>
/// Checkpoints are scoped to a single logical job row (a standalone time job, a workflow step, or an individual cron
/// occurrence). They survive retry, reclaim, and requeue of the same work and are cleared atomically on success,
/// deletion, or replacement with different work. Bump <see cref="Version"/> whenever the checkpoint schema changes
/// incompatibly.
/// </remarks>
[PublicAPI]
public sealed record JobCheckpointKey<T>
{
    /// <summary>Initializes a new checkpoint key after validating <paramref name="name"/> and <paramref name="version"/>.</summary>
    /// <param name="name">Stable checkpoint key name scoped to the logical job row.</param>
    /// <param name="version">Schema version compared ordinally against persisted rows.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> or <paramref name="version"/> violates <see cref="JobContract"/> identity rules.
    /// </exception>
    public JobCheckpointKey(string name, string version)
    {
        Name = JobContract.ValidateName(name);
        Version = JobContract.ValidateVersion(version);
    }

    /// <summary>Stable checkpoint key name compared ordinally across stores.</summary>
    public string Name { get; }

    /// <summary>Schema version compared ordinally across stores.</summary>
    public string Version { get; }
}
