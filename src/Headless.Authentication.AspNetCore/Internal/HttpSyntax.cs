// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication.AspNetCore.Internal;

/// <summary>
/// Shared HTTP syntax checks for options validators (RFC 9110 tokens for cookie/header names and bare serialized
/// browser origins).
/// </summary>
internal static class HttpSyntax
{
    /// <summary>
    /// RFC 9110 <c>token</c>: one or more <c>tchar</c> characters (ASCII letters, digits, and
    /// <c>!#$%&amp;'*+-.^_`|~</c>). Header names and RFC 6265 cookie names share this grammar.
    /// </summary>
    public static bool IsToken(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        const string tcharPunctuation = "!#$%&'*+-.^_`|~";

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && !tcharPunctuation.Contains(c, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns why <paramref name="origin"/> is not a bare serialized origin, or <see langword="null"/> when valid.</summary>
    public static string? DescribeOriginProblem(string origin)
    {
        if (origin.AsSpan().Trim().Length != origin.Length)
        {
            return "must not contain leading or trailing whitespace.";
        }

        if (
            !origin.Contains("://", StringComparison.Ordinal)
            || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.Host)
            || string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.Ordinal)
        )
        {
            return "must be an absolute origin with a scheme and host, such as 'https://app.example.com'.";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "must not contain user info.";
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return "must not contain a query or fragment.";
        }

        var authorityStart = origin.IndexOf("://", StringComparison.Ordinal) + 3;

        if (origin.IndexOf('/', authorityStart, StringComparison.Ordinal) >= 0)
        {
            return "must not contain a path or trailing slash.";
        }

        var authority = origin.AsSpan(authorityStart);

        if (uri.IsDefaultPort && authority.LastIndexOf(':') > authority.LastIndexOf(']'))
        {
            return $"must not spell out the default port; write it as '{uri.Scheme}://{uri.Authority}'.";
        }

        return null;
    }
}
