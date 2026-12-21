// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Headless.Authentication.AspNetCore;

/// <summary>Reads incoming JWT bearer access tokens from the sources enabled by <see cref="JwtTransportOptions"/>.</summary>
internal static class JwtTokenSourceResolver
{
    private const string _BearerPrefix = "Bearer ";

    /// <summary>
    /// Chains onto <paramref name="events"/>.<see cref="JwtBearerEvents.OnMessageReceived"/> so caller-supplied handlers
    /// keep priority while configured sources apply when no token or result was set.
    /// </summary>
    public static void Attach(JwtBearerEvents events, JwtTransportOptions options)
    {
        // Header-only matches ASP.NET Core JwtBearerHandler's built-in behavior, so leave events untouched.
        if (options.TokenSources == JwtTokenSources.Header)
        {
            return;
        }

        var inner = events.OnMessageReceived;

        events.OnMessageReceived = async context =>
        {
            if (inner is not null)
            {
                await inner(context).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(context.Token) && context.Result is null)
            {
                Apply(context, options);
            }
        };
    }

    public static void Apply(MessageReceivedContext context, JwtTransportOptions options)
    {
        var token = Resolve(context.HttpContext, options);

        if (token is not null)
        {
            context.Token = token;
        }
        else if (!options.TokenSources.HasFlag(JwtTokenSources.Header))
        {
            // Prevent JwtBearerHandler from falling back to the Authorization header when Header is disabled.
            context.NoResult();
        }
    }

    public static string? Resolve(HttpContext context, JwtTransportOptions options)
    {
        var request = context.Request;
        var sources = options.TokenSources;

        if (sources.HasFlag(JwtTokenSources.Header) && _FromHeader(request) is { } headerToken)
        {
            return headerToken;
        }

        if (
            sources.HasFlag(JwtTokenSources.QueryString)
            && _IsQueryPath(request.Path, options.QueryPathPrefixes)
            && request.Query[options.QueryParameterName] is { Count: 1 } query
            && !string.IsNullOrEmpty(query[0])
        )
        {
            return query[0];
        }

        return null;
    }

    private static string? _FromHeader(HttpRequest request)
    {
        string? authorization = request.Headers[HeaderNames.Authorization];

        if (authorization?.StartsWith(_BearerPrefix, StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }

        var token = authorization[_BearerPrefix.Length..].Trim();
        return token.Length == 0 ? null : token;
    }

    private static bool _IsQueryPath(PathString path, List<string> prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
