// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;

namespace Headless.Tus;

/// <summary>
/// Gives an application the finished uploads of its upload endpoints. A client finishes an upload, then names the
/// upload's file id in a request of the application's own, and the application asks here for that upload.
/// </summary>
/// <remarks>
/// <para>
/// An upload is finished once every byte of its declared length is stored. No lookup returns an upload that
/// still lacks bytes, one whose length was never declared, or one another request holds at that moment: a write,
/// a status request, or another lookup of the same upload. So the result may be <see langword="null"/> for an
/// upload that is found a moment later.
/// </para>
/// <para>
/// Finding an upload reserves nothing. Use <c>TryConsumeAsync</c> for exclusive processing. An application that
/// records or copies an upload makes that step safe to repeat. The application decides what happens to the
/// upload afterwards. It stays in the store until the application deletes it, unless its endpoint sets
/// <see cref="TusUploadEndpointOptions.FinishedUploadRetention"/>: then the expired-uploads cleanup removes it once
/// <see cref="TusUpload.ExpiresAt"/> passes, and <see cref="TusUpload.KeepAsync"/> keeps it.
/// </para>
/// Custom implementations can implement additional capabilities as needed. New members have defaults.
/// </remarks>
[PublicAPI]
public interface ITusUploads
{
    /// <summary>Consumes the caller's finished upload on the default endpoint without buffering it.</summary>
    /// <inheritdoc cref="TryConsumeAsync(string, Func{TusUpload, Stream, CancellationToken, Task}, TusConsumeOptions, CancellationToken)"/>
    Task<bool> TryConsumeAsync(
        string fileId,
        Func<TusUpload, Stream, CancellationToken, Task> consume,
        CancellationToken cancellationToken
    ) => TryConsumeAsync(fileId, consume, new TusConsumeOptions(), cancellationToken);

    /// <summary>
    /// Checks ownership as <c>FindAsync</c> does and holds the upload lock through processing and deletion.
    /// </summary>
    /// <param name="fileId">The file id from the upload URL.</param>
    /// <param name="consume">
    /// Receives the upload, a stream owned by this call, and the caller's cancellation token. Return normally to
    /// remove the staged content, including after a final validation refusal. Throw to leave it for retry.
    /// Do not keep or delete the upload in the callback.
    /// </param>
    /// <param name="options">The endpoint and stream requirements.</param>
    /// <param name="cancellationToken">Cancels opening and processing. Deletion after a normal return is independent.</param>
    /// <returns>True after removal. False when missing, unfinished, busy, claimed by cleanup, or not the caller's.</returns>
    /// <remarks>
    /// The lock covers one process unless a shared provider is registered. Make external effects idempotent by
    /// file id. A lease loss, crash or failed delete can leave processed content available again.
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required argument or the endpoint name is null.</exception>
    /// <exception cref="InvalidOperationException">No current HTTP request exists or the endpoint is undeclared.</exception>
    /// <exception cref="NotSupportedException">The implementation cannot consume, read or delete uploads.</exception>
    Task<bool> TryConsumeAsync(
        string fileId,
        Func<TusUpload, Stream, CancellationToken, Task> consume,
        TusConsumeOptions options,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("This implementation does not support exclusive upload consumption.");

    /// <summary>
    /// Consumes the caller's finished upload on the default endpoint without buffering it, and returns the
    /// callback's value.
    /// </summary>
    /// <inheritdoc cref="TryConsumeAsync{T}(string, Func{TusUpload, Stream, CancellationToken, Task{TusConsumeDecision{T}}}, TusConsumeOptions, CancellationToken)"/>
    Task<TusConsumeResult<T>> TryConsumeAsync<T>(
        string fileId,
        Func<TusUpload, Stream, CancellationToken, Task<TusConsumeDecision<T>>> consume,
        CancellationToken cancellationToken
    ) => TryConsumeAsync(fileId, consume, new TusConsumeOptions(), cancellationToken);

    /// <summary>
    /// Checks ownership as <c>FindAsync</c> does, holds the upload lock while the callback runs, and removes or
    /// keeps the upload as the callback decides.
    /// </summary>
    /// <typeparam name="T">The type of the callback's value.</typeparam>
    /// <param name="fileId">The file id from the upload URL.</param>
    /// <param name="consume">
    /// Receives the upload, a stream owned by this call, and the caller's cancellation token. Return
    /// <see cref="TusConsumeDecision.Remove{T}"/> to remove the staged content, or
    /// <see cref="TusConsumeDecision.Keep{T}"/> to leave it for a later attempt under the retention deadline it
    /// had. A thrown exception also leaves it, and propagates. Do not keep or delete the upload in the callback.
    /// </param>
    /// <param name="options">The endpoint and stream requirements.</param>
    /// <param name="cancellationToken">
    /// Cancels opening and processing. Once the callback returns, its decision is carried out regardless.
    /// </param>
    /// <returns>
    /// The callback's value with <see cref="TusConsumeOutcome.Removed"/> or <see cref="TusConsumeOutcome.Kept"/>.
    /// <see cref="TusConsumeOutcome.Unavailable"/> when the upload is missing, unfinished, busy, claimed by
    /// cleanup, or not the caller's.
    /// </returns>
    /// <remarks>
    /// The lock covers one process unless a shared provider is registered. Make external effects idempotent by
    /// file id. A lease loss, crash or failed delete can leave processed content available again. When the store
    /// fails to restore the deadline of a kept upload, its exception propagates and the callback's value is lost.
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required argument or the endpoint name is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// No current HTTP request exists, the endpoint is undeclared, or the callback returned a null decision.
    /// </exception>
    /// <exception cref="NotSupportedException">The implementation cannot consume, read or delete uploads.</exception>
    Task<TusConsumeResult<T>> TryConsumeAsync<T>(
        string fileId,
        Func<TusUpload, Stream, CancellationToken, Task<TusConsumeDecision<T>>> consume,
        TusConsumeOptions options,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("This implementation does not support exclusive upload consumption.");

    /// <summary>
    /// Finds a finished upload of the default upload endpoint that belongs to the caller of the current HTTP
    /// request.
    /// </summary>
    /// <param name="fileId">
    /// The upload's file id, the last segment of the upload's URL, as the client sent it.
    /// </param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>
    /// The upload, or <see langword="null"/> when the caller may not use it: the id is unknown, the upload was
    /// created on another endpoint, for another owner, or in another tenant, or it is not finished.
    /// </returns>
    /// <remarks>
    /// The caller is resolved exactly as the upload endpoint resolves it: the owner from the endpoint's
    /// <c>OwnedBy</c> function, or from <c>ICurrentUser</c> when it has none, and the tenant from
    /// <c>ICurrentTenant</c>. A request with no owner is given no upload.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="fileId"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when no default upload endpoint is declared, or when the call is made outside an HTTP request, where
    /// there is no caller to compare with: use <see cref="FindUncheckedAsync(string, CancellationToken)"/> there.
    /// </exception>
    Task<TusUpload?> FindAsync(string fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a finished upload of the upload endpoint declared as <paramref name="endpointName"/> that belongs to
    /// the caller of the current HTTP request.
    /// </summary>
    /// <param name="fileId">
    /// The upload's file id, the last segment of the upload's URL, as the client sent it.
    /// </param>
    /// <param name="endpointName">
    /// The name the upload endpoint was declared with, or empty for the default endpoint.
    /// </param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns><inheritdoc cref="FindAsync(string, CancellationToken)" path="/returns"/></returns>
    /// <remarks><inheritdoc cref="FindAsync(string, CancellationToken)" path="/remarks"/></remarks>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="fileId"/> or <paramref name="endpointName"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when no upload endpoint named <paramref name="endpointName"/> is declared, or when the call is made
    /// outside an HTTP request, where there is no caller to compare with: use
    /// <see cref="FindUncheckedAsync(string, string, CancellationToken)"/> there.
    /// </exception>
    Task<TusUpload?> FindAsync(string fileId, string endpointName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a finished upload by its file id alone, comparing nothing with a caller. It is for trusted server
    /// code that runs outside the request that named the upload, such as a background job.
    /// </summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>
    /// The upload, with the owner, tenant, and endpoint it was created for, or <see langword="null"/> when the id
    /// is unknown, the upload was not created through an upload endpoint, or it is not finished.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Whoever holds a file id reads that upload through this method, whoever created it. Never pass an id a
    /// client sent unless the application has already checked it, for example with
    /// <see cref="FindAsync(string, CancellationToken)"/> in the request that received it, or compares
    /// <see cref="TusUpload.OwnerKey"/> itself.
    /// </para>
    /// <para>
    /// With uploads scoped by tenant the lookup stays inside the ambient tenant: wrap the call in
    /// <c>ICurrentTenant.Change(tenantId)</c> with the tenant the upload belongs to. The returned upload keeps
    /// that tenant, so it is read and deleted in its own tenant after the scope ends.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="fileId"/> is <see langword="null"/>.</exception>
    /// <exception cref="MissingTenantContextException">
    /// Thrown when uploads are scoped by tenant and no tenant is ambient.
    /// </exception>
    Task<TusUpload?> FindUncheckedAsync(string fileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a finished upload of the upload endpoint declared as <paramref name="endpointName"/> by its file id,
    /// comparing nothing with a caller. It is for trusted server code that runs outside the request that named the
    /// upload, such as a background job.
    /// </summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="endpointName">
    /// The name the upload endpoint was declared with, or empty for the default endpoint.
    /// </param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>
    /// The upload, with the owner, tenant, and endpoint it was created for, or <see langword="null"/> when the id
    /// is unknown, the upload was created on another endpoint, or it is not finished.
    /// </returns>
    /// <remarks>
    /// <para>
    /// With uploads scoped by tenant, the lookup stays inside the ambient tenant when one is set. When no tenant is
    /// ambient, an endpoint declared with <c>AllowTenantless()</c> looks up unscoped uploads created without a
    /// tenant; any other endpoint throws <see cref="MissingTenantContextException"/>. The returned upload keeps
    /// the tenant it was found in, so it is read and deleted there whatever tenant is ambient by then.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="fileId"/> or <paramref name="endpointName"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when no upload endpoint named <paramref name="endpointName"/> is declared.
    /// </exception>
    /// <exception cref="MissingTenantContextException">
    /// Thrown when uploads are scoped by tenant, no tenant is ambient, and the endpoint does not allow tenantless
    /// uploads.
    /// </exception>
    Task<TusUpload?> FindUncheckedAsync(
        string fileId,
        string endpointName,
        CancellationToken cancellationToken = default
    );
}
