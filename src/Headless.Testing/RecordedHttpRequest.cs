// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Testing;

/// <summary>An immutable snapshot of an outgoing HTTP request captured by <see cref="StubHttpMessageHandler"/>.</summary>
/// <param name="Method">The HTTP method sent.</param>
/// <param name="RequestUri">The request URI, if any.</param>
/// <param name="Headers">
/// Case-insensitive snapshot of request and content headers captured when the request was sent.
/// </param>
/// <param name="Body">
/// The eagerly read request body decoded as text (falling back to UTF-8 when the Content-Type charset is unknown), or
/// <see langword="null"/> when the request carried no content. For binary payloads, read <see cref="BodyBytes"/>.
/// </param>
public sealed record RecordedHttpRequest(
    HttpMethod Method,
    Uri? RequestUri,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Headers,
    string? Body
)
{
    /// <summary>The exact raw request body bytes, or <see langword="null"/> when the request carried no content.</summary>
    public ReadOnlyMemory<byte>? BodyBytes { get; init; }

    /// <summary>Returns the first value of the named header (case-insensitive), or <see langword="null"/> if absent.</summary>
    public string? GetHeader(string name)
    {
        return Headers.TryGetValue(name, out var values) && values.Count > 0 ? values[0] : null;
    }
}
