// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Encryption;

/// <summary>The result of <see cref="IDataKeyStore.DeleteSupersededVersionAsync" />.</summary>
[PublicAPI]
public sealed record DataKeyDeleteSupersededResult
{
    /// <summary>Gets the outcome of the delete attempt.</summary>
    public required DataKeyDeleteSupersededStatus Status { get; init; }

    /// <summary>
    /// Gets the earliest UTC instant, by the store's clock, at which the delete may succeed when
    /// <see cref="Status" /> is <see cref="DataKeyDeleteSupersededStatus.TooEarly" />; otherwise
    /// <see langword="null" />.
    /// </summary>
    public DateTimeOffset? EarliestRetryAt { get; init; }

    /// <summary>Creates a result indicating the version was deleted.</summary>
    public static DataKeyDeleteSupersededResult Deleted() => new() { Status = DataKeyDeleteSupersededStatus.Deleted };

    /// <summary>Creates a result indicating the version was absent or not superseded.</summary>
    public static DataKeyDeleteSupersededResult NotSuperseded() =>
        new() { Status = DataKeyDeleteSupersededStatus.NotSuperseded };

    /// <summary>Creates a result indicating the superseding version is too new to retire the requested version.</summary>
    /// <param name="earliestRetryAt">The earliest UTC instant at which the version may retire.</param>
    public static DataKeyDeleteSupersededResult TooEarly(DateTimeOffset earliestRetryAt) =>
        new() { Status = DataKeyDeleteSupersededStatus.TooEarly, EarliestRetryAt = earliestRetryAt.ToUniversalTime() };
}
