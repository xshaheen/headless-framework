// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Writes, reads, and deletes the <c>HttpOnly</c> + <c>Secure</c> browser cookie carrying a Headless refresh token on
/// the current HTTP request/response.
/// </summary>
[PublicAPI]
public interface IRefreshTokenCookie
{
    /// <summary>Writes <paramref name="token"/> to the response cookie expiring at <paramref name="expiresAt"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="token"/> is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="expiresAt"/> is not in the future.</exception>
    void Write(string token, DateTimeOffset expiresAt);

    /// <summary>Reads the refresh token from the current request's cookies, or returns <see langword="null"/> if absent or empty.</summary>
    string? Read();

    /// <summary>Deletes the refresh-token cookie using matching path, domain, and <c>Secure</c> attributes.</summary>
    void Delete();
}
