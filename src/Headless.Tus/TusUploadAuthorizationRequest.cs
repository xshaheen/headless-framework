// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Tus;

/// <summary>The request an upload endpoint asks an <see cref="ITusUploadAuthorizer"/> to authorize.</summary>
[PublicAPI]
public sealed class TusUploadAuthorizationRequest
{
    /// <summary>The tus operation the request asks to perform.</summary>
    public required TusUploadOperation Operation { get; init; }

    /// <summary>
    /// The upload's file id, or <see langword="null"/> when <see cref="Operation"/> is
    /// <see cref="TusUploadOperation.Create"/>.
    /// </summary>
    public required string? FileId { get; init; }

    /// <summary>The name of the upload endpoint, or empty for the default endpoint.</summary>
    public required string EndpointName { get; init; }

    /// <summary>The tenant the request runs in, or <see langword="null"/> when it runs in none.</summary>
    public required string? TenantId { get; init; }

    /// <summary>
    /// The owner resolved for the request: the key the endpoint's <c>OwnedBy</c> function returned, or the
    /// signed-in user's id when the endpoint has no such function.
    /// </summary>
    public required string OwnerKey { get; init; }

    /// <summary>The current HTTP request.</summary>
    public required HttpContext HttpContext { get; init; }
}
