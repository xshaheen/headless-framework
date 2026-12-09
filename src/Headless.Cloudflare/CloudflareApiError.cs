// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

/// <summary>One entry of the <c>errors</c> array a Cloudflare API v4 response returns.</summary>
[PublicAPI]
public sealed record CloudflareApiError
{
    /// <summary>Gets Cloudflare's numeric error code, such as <c>1134</c> for an invalid purge URL.</summary>
    public required int Code { get; init; }

    /// <summary>Gets Cloudflare's human-readable message for <see cref="Code"/>.</summary>
    public required string Message { get; init; }
}
