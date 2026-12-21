// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Authentication.AspNetCore;

#pragma warning disable MA0048 // Enum and validator live alongside JwtTransportOptions by repository convention.

/// <summary>Where a Headless JWT bearer scheme reads incoming access tokens.</summary>
[PublicAPI]
[Flags]
public enum JwtTokenSources
{
    /// <summary>No source; invalid when configured.</summary>
    None = 0,

    /// <summary>The <c>Authorization: Bearer</c> request header.</summary>
    Header = 1,

    /// <summary>
    /// The query-string parameter named by <see cref="JwtTransportOptions.QueryParameterName"/>, restricted to paths
    /// matching <see cref="JwtTransportOptions.QueryPathPrefixes"/> (for WebSocket / SignalR / SSE handshakes that
    /// cannot send custom headers).
    /// </summary>
    QueryString = 2,
}

/// <summary>Configures where a Headless JWT bearer scheme extracts incoming access tokens.</summary>
[PublicAPI]
public sealed class JwtTransportOptions
{
    /// <summary>
    /// Token sources tried in order: header, then path-scoped query string. Defaults to
    /// <see cref="JwtTokenSources.Header"/>.
    /// </summary>
    public JwtTokenSources TokenSources { get; set; } = JwtTokenSources.Header;

    /// <summary>Query parameter name read when <see cref="JwtTokenSources.QueryString"/> is enabled. Defaults to <c>"access_token"</c>.</summary>
    public string QueryParameterName { get; set; } = "access_token";

    /// <summary>
    /// Request path prefixes (such as <c>"/hubs"</c>) where query-string token extraction is permitted. Tokens in URLs
    /// can appear in access logs and proxies, so extraction is refused everywhere else. Required when
    /// <see cref="TokenSources"/> includes <see cref="JwtTokenSources.QueryString"/>.
    /// </summary>
    public List<string> QueryPathPrefixes { get; set; } = [];

    internal JwtTransportOptions Clone() =>
        new()
        {
            TokenSources = TokenSources,
            QueryParameterName = QueryParameterName,
            QueryPathPrefixes = [.. QueryPathPrefixes],
        };
}

internal sealed class JwtTransportOptionsValidator : AbstractValidator<JwtTransportOptions>
{
    private const JwtTokenSources _AllSources = JwtTokenSources.Header | JwtTokenSources.QueryString;

    public JwtTransportOptionsValidator()
    {
        RuleFor(x => x.TokenSources)
            .Must(static sources => sources != JwtTokenSources.None && (sources & ~_AllSources) == JwtTokenSources.None)
            .WithMessage("JwtTransportOptions.TokenSources must include at least one of Header or QueryString.");

        When(
            static x => x.TokenSources.HasFlag(JwtTokenSources.QueryString),
            () =>
            {
                RuleFor(x => x.QueryParameterName).NotEmpty();
                RuleFor(x => x.QueryPathPrefixes)
                    .NotEmpty()
                    .WithMessage(
                        "JwtTransportOptions.QueryPathPrefixes requires at least one path prefix (such as '/hubs') when QueryString is enabled."
                    );
            }
        );

        RuleForEach(x => x.QueryPathPrefixes)
            .Must(static prefix => prefix is { Length: > 1 } && prefix[0] == '/')
            .WithMessage(static (_, prefix) => $"Query path prefix '{prefix}' must start with '/' and name a path.");
    }
}
