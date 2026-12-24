// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Writes, reads, and deletes the <c>HttpOnly</c> + <c>Secure</c> browser cookie carrying a Headless refresh token on
/// the current HTTP request/response.
/// </summary>
/// <remarks>
/// Inject it plainly for the default cookie. A cookie registered for a realm resolves by its realm name:
/// <c>[FromKeyedServices("admin")] IRefreshTokenCookie</c>.
/// </remarks>
[PublicAPI]
public interface IRefreshTokenCookie
{
    /// <summary>Writes <paramref name="token"/> to the response cookie.</summary>
    /// <param name="token">The refresh token to store.</param>
    /// <param name="expiresAt">
    /// When the browser drops the cookie, or <see langword="null"/> for a cookie that ends with the browser: it carries
    /// neither <c>Expires</c> nor <c>Max-Age</c>. Pass the same choice on every rotation, because each write replaces
    /// the cookie's lifetime. A browser that restores its previous session on startup can also restore this cookie, so
    /// the server-side session limits still decide when the token stops working.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="token"/> is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="expiresAt"/> is set and not in the future.</exception>
    void Write(string token, DateTimeOffset? expiresAt);

    /// <summary>Reads the refresh token from the current request's cookies, or returns <see langword="null"/> if absent or empty.</summary>
    string? Read();

    /// <summary>Deletes the refresh-token cookie using matching path, domain, and <c>Secure</c> attributes.</summary>
    void Delete();
}
