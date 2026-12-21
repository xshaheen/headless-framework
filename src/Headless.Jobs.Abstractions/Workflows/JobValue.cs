// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Jobs;

/// <summary>
/// The outcome of reading a durable per-job checkpoint via <see cref="JobContext.GetCheckpointAsync{T}"/>.
/// </summary>
/// <typeparam name="T">The expected checkpoint value type.</typeparam>
/// <remarks>
/// An available JSON <see langword="null"/> has <see cref="Availability"/> equal to
/// <see cref="JobValueAvailability.Available"/> with a <see langword="null"/> <see cref="Value"/>, distinguishing it
/// from <see cref="JobValueAvailability.Missing"/>.
/// </remarks>
[PublicAPI]
public sealed record JobValue<T>
{
    /// <summary>Whether the value was found, missing, or stored under an incompatible schema version.</summary>
    public required JobValueAvailability Availability { get; init; }

    /// <summary>
    /// The deserialized value when <see cref="Availability"/> is <see cref="JobValueAvailability.Available"/>;
    /// otherwise <see langword="default"/>.
    /// </summary>
    public T? Value { get; init; }

    /// <summary>
    /// Store-stamped UTC instant when the value was last saved, or <see langword="null"/> when missing or incompatible.
    /// </summary>
    public DateTimeOffset? SavedAt { get; init; }

    /// <summary>
    /// <see langword="true"/> when <see cref="Availability"/> is <see cref="JobValueAvailability.Available"/>.
    /// </summary>
    public bool IsAvailable => Availability == JobValueAvailability.Available;

    /// <summary>
    /// Returns <see langword="true"/> and assigns <paramref name="value"/> when the value is available and non-null.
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

#pragma warning disable CA1000 // Factory helpers live directly on JobValue<T> so callers construct typed outcomes without a second static helper class.
    /// <summary>Creates a <see cref="JobValueAvailability.Missing"/> result.</summary>
    public static JobValue<T> Missing() => new() { Availability = JobValueAvailability.Missing };

    /// <summary>Creates a <see cref="JobValueAvailability.Incompatible"/> result.</summary>
    public static JobValue<T> Incompatible() => new() { Availability = JobValueAvailability.Incompatible };

    /// <summary>Creates a <see cref="JobValueAvailability.Available"/> result.</summary>
    public static JobValue<T> Available(T? value, DateTimeOffset? savedAt = null) =>
        new()
        {
            Availability = JobValueAvailability.Available,
            Value = value,
            SavedAt = savedAt,
        };
#pragma warning restore CA1000
}
