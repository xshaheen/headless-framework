// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>An upload that is about to be removed, as an <see cref="ITusUploadObserver"/> is told about it.</summary>
[PublicAPI]
public sealed class TusUploadRemoval
{
    /// <summary>The upload's file id, which names it in the store.</summary>
    public required string FileId { get; init; }

    /// <summary>Why the upload is being removed.</summary>
    public required TusUploadRemovalReason Reason { get; init; }

    /// <summary>
    /// The name of the upload endpoint the upload was created on. The default endpoint's name is empty.
    /// </summary>
    public required string EndpointName { get; init; }

    /// <summary>The tenant the upload was created in, or <see langword="null"/> when it was created in none.</summary>
    public required string? TenantId { get; init; }

    /// <summary>
    /// The owner the upload was created for: the key the endpoint's <c>OwnedBy</c> function returned, or the
    /// signed-in user's id when the endpoint has no such function.
    /// </summary>
    public required string OwnerKey { get; init; }

    /// <summary>
    /// The metadata the client sent when it created the upload, by key, with each value decoded as UTF-8. A key
    /// sent without a value has an empty one.
    /// </summary>
    /// <remarks>The client chose every key and value: nothing here is verified.</remarks>
    public required IReadOnlyDictionary<string, string> Metadata { get; init; }
}
