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
public interface IRefreshTokenCookie
{
    /// <summary>Writes the refresh token of <paramref name="session"/> to the response cookie.</summary>
    /// <remarks>
    /// Use this overload for every session Headless issued or refreshed. The PostgreSQL and SQL Server stores stamp the
    /// session's expiry on the database clock, and this overload checks it correctly when that clock and the host's
    /// <see cref="TimeProvider"/> differ. The expiry of a session from a custom <see cref="ISessionStore"/> is compared
    /// with the host's clock as it is.
    /// </remarks>
    /// <param name="token">The refresh token to store.</param>
    /// <param name="session">The live session that owns <paramref name="token"/>, as sign-in or refresh returned it.</param>
    /// <param name="persistent">
    /// <see langword="true"/> for a cookie that expires at <see cref="SessionRecord.IdleExpiresAt"/>, or
    /// <see langword="false"/> for a cookie that ends with the browser: it carries neither <c>Expires</c> nor
    /// <c>Max-Age</c>. Pass the same choice on every rotation, because each write replaces the cookie's lifetime.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="token"/> or <paramref name="session"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="token"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="persistent"/> is <see langword="true"/> and <paramref name="session"/> has expired, or there is no
    /// active HTTP request.
    /// </exception>
    void Write(string token, SessionRecord session, bool persistent);

    /// <summary>Writes <paramref name="token"/> to the response cookie with an expiry the caller chose.</summary>
    /// <remarks>
    /// <paramref name="expiresAt"/> is compared with the host's <see cref="TimeProvider"/>. Never pass
    /// <see cref="SessionRecord.IdleExpiresAt"/> or <see cref="SessionRecord.AbsoluteExpiresAt"/>, which follow the
    /// session store's clock: use <see cref="Write(string, SessionRecord, bool)"/>.
    /// </remarks>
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
