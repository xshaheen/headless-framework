// Copyright (c) Mahmoud Shaheen. All rights reserved.

using tusdotnet.Interfaces;

namespace Headless.Tus;

/// <summary>
/// What an upload store adds to tusdotnet's <see cref="ITusExpirationStore"/> so that a finished upload can carry
/// a removal deadline and so that the expired-uploads cleanup can announce an upload before it deletes it.
/// <c>TusS3Store</c> and <c>TusAzureStore</c> implement it. A custom store implements it beside
/// <see cref="ITusExpirationStore"/> to support <see cref="TusUploadEndpointOptions.FinishedUploadRetention"/> and
/// to have <see cref="ITusUploadObserver"/> told about the uploads it expires.
/// </summary>
/// <remarks>
/// <para>
/// The members that take a file id name an upload the way every tusdotnet store member does, so a store that keeps uploads
/// per tenant resolves the location exactly as it does for <c>GetUploadLengthAsync</c>.
/// <see cref="RemoveExpiredUploadsAsync"/> runs with no tenant named and covers every location itself.
/// </para>
/// <para>
/// The interface grows only through new members with a default implementation or through a further capability
/// interface, so an existing store keeps compiling.
/// </para>
/// </remarks>
[PublicAPI]
public interface ITusUploadLifecycleStore
{
    /// <summary>
    /// Records the instant after which <see cref="RemoveExpiredUploadsAsync"/> removes a finished upload, or clears
    /// it so the upload is kept until something deletes it.
    /// </summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="expiresAt">The removal deadline, or <see langword="null"/> to clear it.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// <see langword="true"/> when the store holds the new value. <see langword="false"/> when the upload does not
    /// exist, is not finished, or is already being removed by a cleanup pass, so nothing was written.
    /// </returns>
    /// <remarks>
    /// The write must not lose to a cleanup pass that is removing the upload: once this returns
    /// <see langword="true"/> for a <see langword="null"/> deadline, no pass that read the old deadline may delete
    /// the upload.
    /// </remarks>
    Task<bool> SetFinishedUploadExpirationAsync(
        string fileId,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken
    );

    /// <summary>The removal deadline of a finished upload.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The deadline, or <see langword="null"/> when the upload has none, is not finished, or does not exist.
    /// </returns>
    Task<DateTimeOffset?> GetFinishedUploadExpirationAsync(string fileId, CancellationToken cancellationToken);

    /// <summary>
    /// Removes every unfinished upload that expired and every finished upload whose removal deadline passed, in
    /// every tenant's location, and calls <paramref name="beforeRemove"/> before it deletes each one.
    /// </summary>
    /// <param name="beforeRemove">
    /// Called once per upload after the store decided to remove it and before it deletes anything the upload owns.
    /// When it throws, the store keeps the upload, goes on with the next one, and offers the upload again on a
    /// later pass.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the search for uploads. It is also the token <paramref name="beforeRemove"/> is given.
    /// </param>
    /// <returns>The number of uploads removed.</returns>
    /// <remarks>
    /// The pass holds no tusdotnet file lock, so the store itself must not delete an upload a request changed after
    /// the pass judged it, as its <see cref="ITusExpirationStore.RemoveExpiredFilesAsync"/> already must. One
    /// upload's failure must not stop the pass.
    /// </remarks>
    Task<int> RemoveExpiredUploadsAsync(
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    );
}
