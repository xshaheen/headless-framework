// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// The client's text of the headers whose rewritten value cannot be read again, for the endpoint an error page
/// re-executes.
/// </summary>
internal sealed class SentHeaders
{
    private readonly Dictionary<string, (StringValues Sent, StringValues Rewritten)> _headers =
    [
        with(StringComparer.OrdinalIgnoreCase),
    ];

    public void Set(string name, StringValues sent, StringValues rewritten) => _headers[name] = (sent, rewritten);

    /// <summary>Finds what the client sent, unless something else wrote <paramref name="current"/> since.</summary>
    public bool TryGet(string name, StringValues current, out StringValues sent)
    {
        var found = _headers.TryGetValue(name, out var header) && header.Rewritten == current;
        sent = found ? header.Sent : default;

        return found;
    }
}
