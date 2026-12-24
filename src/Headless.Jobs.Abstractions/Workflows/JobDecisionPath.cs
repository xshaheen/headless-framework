// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Immutable, validated stable name for a workflow decider branch. Declare each path once and share it between
/// workflow authoring (<see cref="JobDecisionPathsBuilder.Path(JobDecisionPath, Action{JobDecisionPathBuilder})"/>)
/// and the decider handler (<see cref="JobContext.Decide(JobDecisionPath)"/>).
/// </summary>
/// <remarks>
/// Compared ordinally across all stores. There is no implicit <see cref="string"/> conversion so misspelled paths fail
/// at compile time rather than at run time.
/// </remarks>
[PublicAPI]
public sealed record JobDecisionPath
{
    /// <summary>Initializes a new decision path after validating <paramref name="name"/>.</summary>
    /// <param name="name">Stable path name validated against <see cref="JobContract"/> identity rules.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> violates <see cref="JobContract"/> identity rules.
    /// </exception>
    public JobDecisionPath(string name)
    {
        Name = JobContract.ValidateName(name);
    }

    /// <summary>Stable path name compared ordinally across stores.</summary>
    public string Name { get; }

    /// <inheritdoc />
    public override string ToString() => Name;
}
