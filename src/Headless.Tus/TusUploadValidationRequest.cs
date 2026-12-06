// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;

namespace Headless.Tus;

/// <summary>The upload a client asks an upload endpoint to create, as an <see cref="ITusUploadValidator"/> sees it.</summary>
[PublicAPI]
public sealed class TusUploadValidationRequest
{
    /// <summary>
    /// The length the client declares for the upload, in bytes, or <see langword="null"/> when the client defers
    /// the length until it has sent the content.
    /// </summary>
    /// <remarks>The endpoint has already refused a declared length above its maximum size.</remarks>
    public required long? Length { get; init; }

    /// <summary>
    /// The metadata the client sent with the request, by key, with each value decoded as UTF-8. A key sent
    /// without a value has an empty one.
    /// </summary>
    /// <remarks>The client chooses every key and value: nothing here is verified.</remarks>
    public required IReadOnlyDictionary<string, string> Metadata { get; init; }

    /// <summary>
    /// The file name the client declares in the <c>filename</c> metadata field, or in <c>name</c> when
    /// <c>filename</c> is missing or blank, or <see langword="null"/> when it declares neither.
    /// </summary>
    /// <remarks>The client chooses it: nothing here is verified.</remarks>
    public string? FileName => TusDeclaredMetadata.FileName(Metadata);

    /// <summary>
    /// The content type the client declares in the <c>filetype</c> metadata field, or in <c>type</c> when
    /// <c>filetype</c> is missing or blank, without parameters, or <see langword="null"/> when it declares neither.
    /// </summary>
    /// <remarks>
    /// When the endpoint sets <see cref="TusUploadEndpointOptions.AllowedContentTypes"/>, that rule has already
    /// accepted it. The upload's first bytes are checked against it only after validators run.
    /// </remarks>
    public string? ContentType => TusDeclaredMetadata.ContentType(Metadata);

    /// <summary>The tenant the request runs in, or <see langword="null"/> when it runs in none.</summary>
    public required string? TenantId { get; init; }

    /// <summary>
    /// The owner the upload is created for: the key the endpoint's <c>OwnedBy</c> function returned, or the
    /// signed-in user's id when the endpoint has no such function.
    /// </summary>
    public required string OwnerKey { get; init; }

    /// <summary>The creating request.</summary>
    public required HttpContext HttpContext { get; init; }
}
