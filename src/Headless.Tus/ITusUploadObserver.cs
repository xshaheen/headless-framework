// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>
/// Tells an application that an upload is about to be removed without the application asking for it, so it can
/// drop what it recorded about the upload, such as a pending row or a reserved quota. Name the type on an upload
/// endpoint with <c>ObserveWith&lt;T&gt;()</c>.
/// </summary>
/// <remarks>
/// <para>
/// The observer is called before the upload is deleted, and the upload is deleted only once every observer of its
/// endpoint has returned. An exception that leaves <see cref="OnRemovingAsync"/> keeps the upload: a client's
/// <c>DELETE</c> fails with a server error, a refused upload stays until it expires, and an expired upload is tried
/// again on the next cleanup pass.
/// </para>
/// <para>
/// Delivery is at least once. The delete can fail after the observer returned, in which case a later removal calls
/// it again, and a store that deletes an expired upload only if it is unchanged skips one its client resumed in the
/// same instant, in which case the upload lives on after the call. Make the observer idempotent, and do not treat
/// the call as proof that the upload is gone.
/// </para>
/// <para>
/// An upload the application deletes itself through <see cref="TusUpload.DeleteAsync"/> raises no call. Neither does
/// an upload whose endpoint is no longer declared.
/// </para>
/// <para>
/// The instance is resolved from a service scope created for the call, so it may depend on scoped services, and it
/// runs with the upload's tenant as the ambient one whatever tenant the caller had.
/// </para>
/// <para>
/// The interface grows only through new members with a default implementation, so an existing observer keeps
/// compiling.
/// </para>
/// </remarks>
[PublicAPI]
public interface ITusUploadObserver
{
    /// <summary>Called before an upload is removed.</summary>
    /// <param name="removal">The upload and the reason it is being removed.</param>
    /// <param name="cancellationToken">
    /// Cancelled when the host shuts down during a cleanup pass. A removal an upload endpoint decided is not
    /// cancelled when its client disconnects.
    /// </param>
    /// <returns>A task that completes once the application has handled the removal.</returns>
    ValueTask OnRemovingAsync(TusUploadRemoval removal, CancellationToken cancellationToken);
}
