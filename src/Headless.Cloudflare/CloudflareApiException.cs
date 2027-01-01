// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Primitives;

namespace Headless.Cloudflare;

/// <summary>
/// Thrown when a Cloudflare API call fails: a non-success status, or a success status whose body reports
/// <c>"success": false</c>.
/// </summary>
/// <remarks>
/// A call that splits its input into several requests stops at the first failed request.
/// <see cref="CompletedBatchCount"/> tells how many requests Cloudflare accepted before it. Retrying the whole call
/// purges those again, which is harmless.
/// </remarks>
/// <param name="message">The message that describes the error.</param>
public sealed class CloudflareApiException(string message) : Exception(message), IHasRetryAfter
{
    /// <summary>Gets the HTTP status code Cloudflare returned.</summary>
    public HttpStatusCode StatusCode { get; init; }

    /// <summary>Gets the errors Cloudflare reported, or an empty list when the body carried none.</summary>
    public IReadOnlyList<CloudflareApiError> Errors { get; init; } = [];

    /// <summary>
    /// Gets the <c>CF-Ray</c> response header that identifies the request to Cloudflare support, or
    /// <see langword="null"/> when the response had none. Several values are joined with <c>", "</c>.
    /// </summary>
    public string? CfRay { get; init; }

    /// <summary>
    /// Gets how long Cloudflare asked the caller to wait before the next request, from the <c>Retry-After</c> header,
    /// or <see langword="null"/> when the response had none.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Gets the number of requests of this call that Cloudflare accepted before the failed one.</summary>
    public int CompletedBatchCount { get; init; }

    /// <summary>Gets the number of requests the call split its input into.</summary>
    public int TotalBatchCount { get; init; }
}
