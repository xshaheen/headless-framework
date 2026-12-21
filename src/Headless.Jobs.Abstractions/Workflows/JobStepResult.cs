// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Jobs;

/// <summary>
/// The outcome of reading a predecessor workflow step's durable result via
/// <see cref="JobContext.GetStepResultAsync{T}"/>.
/// </summary>
/// <typeparam name="T">The expected step output type.</typeparam>
/// <remarks>
/// A step that the caller is not authorized to read (or an unknown output name) returns
/// <see cref="JobValueAvailability.Missing"/> with <see cref="Status"/> equal to <see langword="null"/>.
/// An authorized predecessor that finished without calling <see cref="JobContext.SetResult{T}"/> returns
/// <see cref="JobValueAvailability.Missing"/> with that producer's <see cref="Status"/>.
/// </remarks>
[PublicAPI]
public sealed record JobStepResult<T>
{
    /// <summary>Whether the step result was found, missing, or stored under an incompatible schema version.</summary>
    public required JobValueAvailability Availability { get; init; }

    /// <summary>
    /// The deserialized output when <see cref="Availability"/> is <see cref="JobValueAvailability.Available"/>;
    /// otherwise <see langword="default"/>.
    /// </summary>
    public T? Value { get; init; }

    /// <summary>
    /// The producer step's status when the caller is authorized to read that step; <see langword="null"/> when the
    /// key is unknown or the caller may not read it.
    /// </summary>
    public JobStatus? Status { get; init; }

    /// <summary>
    /// Store-stamped UTC instant when the step result was saved, or <see langword="null"/> when missing or incompatible.
    /// </summary>
    public DateTimeOffset? SavedAt { get; init; }

    /// <summary>
    /// <see langword="true"/> when <see cref="Availability"/> is <see cref="JobValueAvailability.Available"/>.
    /// </summary>
    public bool IsAvailable => Availability == JobValueAvailability.Available;

    /// <summary>
    /// Returns <see langword="true"/> and assigns <paramref name="value"/> when the result is available and non-null.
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

#pragma warning disable CA1000 // Factory helpers live directly on JobStepResult<T> so callers construct typed outcomes without a second static helper class.
    /// <summary>Creates a <see cref="JobValueAvailability.Missing"/> result.</summary>
    public static JobStepResult<T> Missing(JobStatus? status = null) =>
        new() { Availability = JobValueAvailability.Missing, Status = status };

    /// <summary>Creates a <see cref="JobValueAvailability.Incompatible"/> result.</summary>
    public static JobStepResult<T> Incompatible(JobStatus? status = null) =>
        new() { Availability = JobValueAvailability.Incompatible, Status = status };

    /// <summary>Creates a <see cref="JobValueAvailability.Available"/> result.</summary>
    public static JobStepResult<T> Available(T? value, JobStatus? status = null, DateTimeOffset? savedAt = null) =>
        new()
        {
            Availability = JobValueAvailability.Available,
            Value = value,
            Status = status,
            SavedAt = savedAt,
        };
#pragma warning restore CA1000
}
