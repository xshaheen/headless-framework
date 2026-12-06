// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>
/// An application's per-request authorization check on an upload endpoint, for example verifying that the target
/// record named by the route is still writable on every <c>POST</c>, <c>HEAD</c>, <c>PATCH</c>, and <c>DELETE</c>.
/// Name the type on an upload endpoint with <c>AuthorizeWith&lt;T&gt;()</c>.
/// </summary>
/// <remarks>
/// <para>
/// Authorizers run on every tus request except <c>OPTIONS</c>, after the endpoint's own owner, tenant, and upload
/// stamp checks have passed. An endpoint's authorizers run in the order they were declared, and the first refusal
/// ends the request with the tus protocol headers attached.
/// </para>
/// <para>
/// A <c>POST</c> that carries bytes is authorized twice, as <see cref="TusUploadOperation.Create"/> and then as
/// <see cref="TusUploadOperation.Write"/> for the upload it created. When the second check refuses, the response is
/// still <c>201</c>: the upload exists with none of the bytes, and the client's next request meets the refusal.
/// </para>
/// <para>
/// The instance is resolved from the request's services, so it may depend on scoped services. An exception that
/// leaves <see cref="AuthorizeAsync"/> fails the request with a server error; return a refusal to deny access.
/// </para>
/// </remarks>
[PublicAPI]
public interface ITusUploadAuthorizer
{
    /// <summary>Allows the tus request to proceed, or refuses it.</summary>
    /// <param name="request">The tus request being authorized.</param>
    /// <param name="cancellationToken">Cancelled when the client abandons the request.</param>
    /// <returns>
    /// <see cref="TusUploadAuthorizationResult.Allow"/> to proceed, or a refusal whose status and optional message
    /// answer the request.
    /// </returns>
    ValueTask<TusUploadAuthorizationResult> AuthorizeAsync(
        TusUploadAuthorizationRequest request,
        CancellationToken cancellationToken
    );
}
