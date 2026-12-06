// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>
/// Lets an application act on an upload inside the request that stored its last byte, before the client gets the
/// answer: link it to the record it belongs to, copy it, or add a response header that names what it created. Name the
/// type on an upload endpoint with <c>OnFinishWith&lt;T&gt;()</c>.
/// </summary>
/// <remarks>
/// <para>
/// It runs once per upload, in the request that finished it: a <c>PATCH</c>, a creating request that carried every
/// byte, or a creating request for an empty upload. It cannot refuse the upload: the bytes are already stored.
/// </para>
/// <para>
/// Delivery is at most once. An exception that leaves <see cref="OnFinishedAsync"/> answers the request with a server
/// error, and the upload stays finished. The client's retry then finds it complete and sends nothing, so the handler
/// is not called again. Keep the application's own claim of a finished upload, through <see cref="ITusUploads"/>, as
/// the path that recovers from that.
/// </para>
/// <para>
/// The instance is resolved from a service scope created for the call, and it runs with the upload's tenant as the
/// ambient one.
/// </para>
/// <para>
/// The interface grows only through new members with a default implementation, so an existing handler keeps
/// compiling.
/// </para>
/// </remarks>
[PublicAPI]
public interface ITusUploadFinishHandler
{
    /// <summary>Called once the upload's last byte is stored, before the response is written.</summary>
    /// <param name="finished">The upload and the request that finished it.</param>
    /// <param name="cancellationToken">
    /// Not tied to the request: the upload is finished whether or not its client is still there.
    /// </param>
    /// <returns>A task that completes once the handler is done.</returns>
    ValueTask OnFinishedAsync(TusFinishedUpload finished, CancellationToken cancellationToken);
}
