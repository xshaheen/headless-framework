// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;

namespace Headless.Authentication.AspNetCore.Internal;

/// <summary>
/// Shared HTTP syntax checks for options validators (bare serialized browser origins).
/// </summary>
internal static class HttpSyntax
{
    private static readonly SearchValues<char> _AuthorityDelimiters = SearchValues.Create(['/', '\\', '?', '#']);

    /// <summary>Returns why <paramref name="origin"/> is not a bare serialized origin, or <see langword="null"/> when valid.</summary>
    public static string? DescribeOriginProblem(string origin)
    {
        if (origin.AsSpan().Trim().Length != origin.Length)
        {
            return "must not contain leading or trailing whitespace.";
        }

        // Require '://' immediately after the scheme so backslash-normalized inputs such as
        // 'https:\\app.example.com/://foo' cannot smuggle a later '://' as the authority boundary.
        var separatorIndex = origin.IndexOf("://", StringComparison.Ordinal);

        if (
            separatorIndex < 0
            || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || separatorIndex != uri.Scheme.Length
            || string.IsNullOrEmpty(uri.Host)
            || string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.Ordinal)
        )
        {
            return "must be an absolute origin with a scheme and host, such as 'https://app.example.com'.";
        }

        var afterScheme = origin.AsSpan(separatorIndex + 3);
        var delimiterIndex = afterScheme.IndexOfAny(_AuthorityDelimiters);
        var authority = delimiterIndex >= 0 ? afterScheme[..delimiterIndex] : afterScheme;

        // Uri.UserInfo is empty for a bare '@' ('https://@app.example.com'), so check the raw authority too.
        if (!string.IsNullOrEmpty(uri.UserInfo) || authority.Contains('@'))
        {
            return "must not contain user info.";
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return "must not contain a query or fragment.";
        }

        // Uri normalizes an empty path and backslashes to '/', so read the raw string: 'https://a.com/',
        // 'https://a.com/x', and backslash paths fail, since the browser's Origin header never carries a path.
        if (delimiterIndex >= 0)
        {
            return "must not contain a path or trailing slash.";
        }

        if (uri.IsDefaultPort && authority.LastIndexOf(':') > authority.LastIndexOf(']'))
        {
            return $"must not spell out the default port; write it as '{uri.Scheme}://{uri.Authority}'.";
        }

        return null;
    }
}
