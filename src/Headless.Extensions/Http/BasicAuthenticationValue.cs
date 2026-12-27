// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Http.Headers;
using Headless.Checks;

namespace Headless.Http;

/// <summary>An <see cref="AuthenticationHeaderValue"/> specialized for the HTTP <c>Basic</c> authentication scheme.</summary>
[PublicAPI]
public sealed class BasicAuthenticationValue : AuthenticationHeaderValue
{
    /// <summary>The HTTP authentication scheme name (<c>Basic</c>) used by this header value.</summary>
    public const string BasicScheme = "Basic";

    /// <summary>Initializes a <c>Basic</c> authentication header with no credential parameter.</summary>
    public BasicAuthenticationValue()
        : base(BasicScheme) { }

    /// <summary>Initializes a <c>Basic</c> authentication header from a Base64-encoded <c>userName:password</c> pair.</summary>
    /// <param name="userName">The user name credential. Must not contain <c>':'</c> (RFC 7617).</param>
    /// <param name="password">The password credential.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="userName"/> or <paramref name="password"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="userName"/> is empty, white space, or contains <c>':'</c>.
    /// </exception>
    public BasicAuthenticationValue(string userName, string password)
        : base(BasicScheme, parameter: _EncodeCredentials(userName, password)) { }

    /// <summary>
    /// Initializes a <c>Basic</c> authentication header by Base64-encoding an already-formatted credential value.
    /// Pass <c>":password"</c> through this overload when a server expects an empty user name.
    /// </summary>
    /// <param name="value">The raw credential string (typically <c>userName:password</c>) to encode.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is empty or white space.</exception>
    public BasicAuthenticationValue(string value)
        : base(BasicScheme, parameter: _EncodeValue(value)) { }

    private static string _EncodeCredentials(string userName, string password)
    {
        Argument.IsNotNullOrWhiteSpace(userName);
        Argument.IsFalse(
            userName.Contains(':', StringComparison.Ordinal),
            "User name cannot contain a colon (':').",
            nameof(userName)
        );
        Argument.IsNotNull(password);

        return $"{userName}:{password}".ToBase64();
    }

    private static string _EncodeValue(string value)
    {
        Argument.IsNotNullOrWhiteSpace(value);

        return value.ToBase64();
    }
}
