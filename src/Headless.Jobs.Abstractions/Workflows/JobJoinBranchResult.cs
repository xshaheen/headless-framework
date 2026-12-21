// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Jobs;

/// <summary>
/// The outcome and optional typed output of one branch in a typed fan-out group, as read via
/// <see cref="JobContext.GetJoinBranchResultsAsync{T}"/>.
/// </summary>
/// <typeparam name="T">The expected branch output type.</typeparam>
[PublicAPI]
public sealed record JobJoinBranchResult<T>
{
    /// <summary>Identifier of the branch's time job.</summary>
    public required Guid Id { get; init; }

    /// <summary>The registered function name the branch ran.</summary>
    public required string Function { get; init; }

    /// <summary>Optional display label assigned to this branch, or <see langword="null"/> when unlabeled.</summary>
    public string? Label { get; init; }

    /// <summary>The branch's status when read.</summary>
    public required JobStatus Status { get; init; }

    /// <summary>Whether the branch output was found, missing, or stored under an incompatible schema version.</summary>
    public required JobValueAvailability Availability { get; init; }

    /// <summary>
    /// The deserialized branch output when <see cref="Availability"/> is <see cref="JobValueAvailability.Available"/>;
    /// otherwise <see langword="default"/>.
    /// </summary>
    public T? Value { get; init; }

    /// <summary>
    /// <see langword="true"/> when <see cref="Availability"/> is <see cref="JobValueAvailability.Available"/>.
    /// </summary>
    public bool IsAvailable => Availability == JobValueAvailability.Available;

    /// <summary>
    /// Returns <see langword="true"/> and assigns <paramref name="value"/> when the branch output is available and
    /// non-null.
    /// </summary>
    /// <param name="value">Receives the non-null value when available; otherwise <see langword="default"/>.</param>
    public bool TryGetValue([NotNullWhen(true)] out T? value)
    {
        if (IsAvailable && Value is not null)
        {
            value = Value;
            return true;
        }

        value = default;
        return false;
    }
}
