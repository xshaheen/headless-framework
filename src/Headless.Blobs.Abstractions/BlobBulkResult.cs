// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;

namespace Headless.Blobs;

/// <summary>
/// Outcome of one entry in a bulk operation, paired with the raw blob identity it refers to so results correlate by
/// identity rather than position.
/// </summary>
/// <remarks>
/// A per-entry failure does not abort the rest of the batch. Invalid per-entry paths still return their raw
/// <see cref="Container"/> and <see cref="Path"/>; <see cref="Location"/> is populated only when the input successfully
/// forms a validated <see cref="BlobLocation"/>.
/// </remarks>
[PublicAPI]
public sealed record BlobBulkResult
{
    private BlobBulkResult(
        string container,
        string path,
        BlobLocation? location,
        BlobBulkOutcome outcome,
        Exception? exception
    )
    {
        Container = container;
        Path = path;
        Location = location;
        Outcome = outcome;
        Exception = exception;
    }

    /// <summary>The top-level container input this result refers to.</summary>
    public string Container { get; }

    /// <summary>The container-relative path input this result refers to.</summary>
    public string Path { get; }

    /// <summary>
    /// The validated blob location, or <see langword="null"/> when the input failed before a
    /// <see cref="BlobLocation"/> could be constructed.
    /// </summary>
    public BlobLocation? Location { get; }

    /// <summary>What happened to the entry.</summary>
    public BlobBulkOutcome Outcome { get; }

    /// <summary>
    /// The cause of the failure, or <see langword="null"/> unless <see cref="Outcome"/> is
    /// <see cref="BlobBulkOutcome.Failed"/>.
    /// </summary>
    public Exception? Exception { get; }

    /// <summary>Whether the entry failed. A blob that was already absent is not a failure.</summary>
    [MemberNotNullWhen(true, nameof(Exception))]
    public bool IsFailed => Outcome is BlobBulkOutcome.Failed;

    /// <summary>Reports an entry that was uploaded or deleted.</summary>
    /// <param name="location">The blob the entry refers to.</param>
    /// <returns>A result whose outcome is <see cref="BlobBulkOutcome.Succeeded"/>.</returns>
    public static BlobBulkResult Succeeded(BlobLocation location)
    {
        return new(location.Container, location.Path, location, BlobBulkOutcome.Succeeded, exception: null);
    }

    /// <summary>Reports a delete of a blob that does not exist.</summary>
    /// <param name="location">The blob the entry refers to.</param>
    /// <returns>A result whose outcome is <see cref="BlobBulkOutcome.NotFound"/>.</returns>
    public static BlobBulkResult NotFound(BlobLocation location)
    {
        return new(location.Container, location.Path, location, BlobBulkOutcome.NotFound, exception: null);
    }

    /// <summary>Reports an entry that failed after its input formed a validated <see cref="BlobLocation"/>.</summary>
    /// <param name="location">The blob the entry refers to.</param>
    /// <param name="exception">The cause of the failure.</param>
    /// <returns>A result whose outcome is <see cref="BlobBulkOutcome.Failed"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    public static BlobBulkResult Failed(BlobLocation location, Exception exception)
    {
        Argument.IsNotNull(exception);

        return new(location.Container, location.Path, location, BlobBulkOutcome.Failed, exception);
    }

    /// <summary>Reports an entry whose input could not form a validated <see cref="BlobLocation"/>.</summary>
    /// <param name="container">The raw input container.</param>
    /// <param name="path">The raw input path.</param>
    /// <param name="exception">The cause of the failure.</param>
    /// <returns>A result whose outcome is <see cref="BlobBulkOutcome.Failed"/>.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="container"/>, <paramref name="path"/>, or <paramref name="exception"/> is <see langword="null"/>.
    /// </exception>
    public static BlobBulkResult Failed(string container, string path, Exception exception)
    {
        Argument.IsNotNull(container);
        Argument.IsNotNull(path);
        Argument.IsNotNull(exception);

        return new(container, path, location: null, BlobBulkOutcome.Failed, exception);
    }
}
