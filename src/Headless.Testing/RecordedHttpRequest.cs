// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Testing;

/// <summary>An immutable snapshot of an outgoing HTTP request captured by <see cref="StubHttpMessageHandler"/>.</summary>
/// <param name="Method">The HTTP method sent.</param>
/// <param name="RequestUri">The request URI, if any.</param>
/// <param name="Headers">
/// Case-insensitive snapshot of request and content headers captured when the request was sent.
/// </param>
/// <param name="Body">
/// The eagerly read request body as text, or <see langword="null"/> when the request carried no content.
/// </param>
[PublicAPI]
public sealed record RecordedHttpRequest(
    HttpMethod Method,
    Uri? RequestUri,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Headers,
    string? Body
)
{
    /// <summary>Returns the first value of the named header (case-insensitive), or <see langword="null"/> if absent.</summary>
    public string? GetHeader(string name)
    {
        return Headers.TryGetValue(name, out var values) && values.Count > 0 ? values[0] : null;
    }
}
