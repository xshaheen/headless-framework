// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Headless.Api;

/// <summary>Adds request header names to a response's <c>Vary</c> header without listing any name twice.</summary>
internal static class ResponseVary
{
    /// <summary>
    /// Appends <paramref name="headerName"/> to <paramref name="response"/>'s <c>Vary</c> header unless it is already
    /// listed, as its own entry or inside a comma-joined line (header names are case-insensitive).
    /// </summary>
    public static void Append(HttpResponse response, string headerName)
    {
        // Headers are frozen once the response has started; a response that late cannot vary anyway.
        if (response.HasStarted)
        {
            return;
        }

        var headers = response.Headers;

        if (!_ContainsToken(headers.Vary, headerName))
        {
            headers.Append(HeaderNames.Vary, headerName);
        }
    }

    /// <summary>
    /// Appends <paramref name="headerName"/> just before <paramref name="response"/> sends its headers, so a handler that
    /// later assigns <c>Vary</c> outright cannot drop it.
    /// </summary>
    public static void AppendOnStarting(HttpResponse response, string headerName)
    {
        response.OnStarting(
            static state =>
            {
                var (target, name) = ((HttpResponse, string))state;
                Append(target, name);
                return Task.CompletedTask;
            },
            (response, headerName)
        );
    }

    private static bool _ContainsToken(StringValues vary, string token)
    {
        foreach (var entry in vary)
        {
            if (entry is null)
            {
                continue;
            }

            var span = entry.AsSpan();

            foreach (var range in span.Split(','))
            {
                if (span[range].Trim().Equals(token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
