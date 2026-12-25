// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Idempotency;

/// <summary>
/// The stored response a retry is about to replay, as <see cref="HttpIdempotencyOptions.TransformReplayedResponse" />
/// receives and returns it. Return it unchanged to replay it verbatim, or a copy made with a <c>with</c> expression.
/// </summary>
[PublicAPI]
public sealed record HttpIdempotencyReplayedResponse
{
    /// <summary>Gets the HTTP status code to replay. Must be between 100 and 599.</summary>
    public required int StatusCode { get; init; }

    /// <summary>
    /// Gets the response headers to replay. The headers the callback receives are looked up case-insensitively. Replay
    /// writes only those in <see cref="HttpIdempotencyOptions.ReplayHeaderAllowlist" />, so a header added here that the
    /// allowlist does not hold is dropped.
    /// </summary>
    public required IReadOnlyDictionary<string, string[]> Headers { get; init; }

    /// <summary>
    /// Gets the response body bytes to replay. Replay computes <c>Content-Length</c> from them. The bytes the callback
    /// receives belong to the stored record: read them during the call, and return new bytes instead of changing them.
    /// </summary>
    public ReadOnlyMemory<byte> Body { get; init; }
}
