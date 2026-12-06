// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Tus;

/// <summary>An upload that has just finished, as an <see cref="ITusUploadFinishHandler"/> sees it.</summary>
[PublicAPI]
public sealed class TusFinishedUpload
{
    /// <summary>
    /// The upload, as <see cref="ITusUploads"/> gives it: read its content, keep it past its retention, or delete it
    /// once the application copied it elsewhere.
    /// </summary>
    public required TusUpload Upload { get; init; }

    /// <summary>
    /// The request that stored the upload's last byte. Add a header to its response to hand the client what the
    /// handler created; tusdotnet writes its own headers beside it.
    /// </summary>
    /// <remarks>
    /// Do not write the response body or change its status code: tusdotnet answers the request after the handler
    /// returns.
    /// </remarks>
    public required HttpContext HttpContext { get; init; }
}
