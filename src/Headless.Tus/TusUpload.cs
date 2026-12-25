// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Tus.Internal;

namespace Headless.Tus;

/// <summary>A finished upload, as <see cref="ITusUploads"/> gives it to an application.</summary>
/// <param name="openContent">Opens a new stream over the upload's content on every call.</param>
/// <param name="delete">Removes the upload from the store.</param>
/// <param name="keep">Clears the upload's removal deadline.</param>
/// <exception cref="ArgumentNullException">
/// Thrown when <paramref name="openContent"/>, <paramref name="delete"/>, or <paramref name="keep"/> is
/// <see langword="null"/>.
/// </exception>
[PublicAPI]
public sealed class TusUpload(
    Func<CancellationToken, Task<Stream>> openContent,
    Func<CancellationToken, Task> delete,
    Func<CancellationToken, Task> keep
)
{
    private readonly Func<CancellationToken, Task<Stream>> _openContent = Argument.IsNotNull(openContent);
    private readonly Func<CancellationToken, Task> _delete = Argument.IsNotNull(delete);
    private readonly Func<CancellationToken, Task> _keep = Argument.IsNotNull(keep);

    /// <summary>The upload's file id, which names it in the store.</summary>
    public required string FileId { get; init; }

    /// <summary>The length of the upload's content, in bytes.</summary>
    public required long Length { get; init; }

    /// <summary>
    /// The metadata the client sent when it created the upload, by key, with each value decoded as UTF-8. A key
    /// sent without a value has an empty one. What the server recorded about the upload is not part of it.
    /// </summary>
    /// <remarks>The client chose every key and value: nothing here is verified.</remarks>
    public required IReadOnlyDictionary<string, string> Metadata { get; init; }

    /// <summary>
    /// The file name the client declared in the <c>filename</c> metadata field, or in <c>name</c> when
    /// <c>filename</c> is missing or blank, or <see langword="null"/> when it declared neither.
    /// </summary>
    /// <remarks>The client chose it: show it as a name, never use it as a storage path.</remarks>
    public string? FileName => TusDeclaredMetadata.FileName(Metadata);

    /// <summary>
    /// The content type the client declared in the <c>filetype</c> metadata field, or in <c>type</c> when
    /// <c>filetype</c> is missing or blank, without parameters, or <see langword="null"/> when it declared neither.
    /// </summary>
    /// <remarks>
    /// It is the value the endpoint's <see cref="TusUploadEndpointOptions.AllowedContentTypes"/> rule checks, when
    /// set. The client chose it, and the first-bytes check covers only the formats it knows, so never serve the
    /// content with it unchecked.
    /// </remarks>
    public string? ContentType => TusDeclaredMetadata.ContentType(Metadata);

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
    /// The instant after which the expired-uploads cleanup removes the upload, as it was when the upload was
    /// found, or <see langword="null"/> when nothing removes it.
    /// </summary>
    /// <remarks>
    /// An upload has a deadline when its endpoint set <see cref="TusUploadEndpointOptions.FinishedUploadRetention"/>
    /// before the upload finished and the application has not called <see cref="KeepAsync"/> since.
    /// </remarks>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Opens the upload's content for reading, from its first byte.</summary>
    /// <param name="cancellationToken">Cancels opening the content.</param>
    /// <returns>A stream over the content, which the caller disposes.</returns>
    /// <exception cref="NotSupportedException">The host's upload store cannot return an upload's content.</exception>
    /// <exception cref="InvalidOperationException">The upload is no longer in the store.</exception>
    public Task<Stream> OpenContentAsync(CancellationToken cancellationToken = default)
    {
        return _openContent(cancellationToken);
    }

    /// <summary>
    /// Keeps the upload in the store until something deletes it, by clearing the deadline
    /// <see cref="TusUploadEndpointOptions.FinishedUploadRetention"/> gave it. An application that serves the
    /// content from the upload store calls it once it has recorded the upload as its own.
    /// </summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes once the store no longer holds a deadline for the upload.</returns>
    /// <remarks>
    /// Calling it for an upload with no deadline changes nothing, and so does calling it on a store that cannot
    /// hold one. <see cref="ExpiresAt"/> on this instance keeps the value it was found with.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The upload is no longer in the store, or its deadline passed and the cleanup is already removing it.
    /// </exception>
    /// <exception cref="TusUploadClaimLostException">
    /// The upload was given to a consume callback that no longer holds it. The deadline is unchanged.
    /// </exception>
    public Task KeepAsync(CancellationToken cancellationToken = default)
    {
        return _keep(cancellationToken);
    }

    /// <summary>
    /// Removes the upload from the store. Its client cannot do that once the upload is finished, so an
    /// application that copied the content elsewhere, or no longer needs it, deletes the upload here.
    /// </summary>
    /// <param name="cancellationToken">Cancels the removal until the store starts deleting.</param>
    /// <returns>A task that completes once the store has removed the upload.</returns>
    /// <remarks>
    /// No <see cref="ITusUploadObserver"/> is told: the application is the one removing the upload. On an upload found
    /// with <c>FindAsync</c> it does not wait for a consumer that is processing the upload, which then learns that it
    /// lost the upload.
    /// </remarks>
    /// <exception cref="NotSupportedException">The host's upload store cannot delete an upload.</exception>
    /// <exception cref="TusUploadClaimLostException">
    /// The upload was given to a consume callback that no longer holds it. The upload was left alone.
    /// </exception>
    public Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        return _delete(cancellationToken);
    }
}
