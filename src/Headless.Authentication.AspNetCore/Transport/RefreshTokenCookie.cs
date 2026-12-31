// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.AspNetCore;

internal sealed class RefreshTokenCookie(
    IHttpContextAccessor accessor,
    IOptionsMonitor<RefreshTokenCookieOptions> optionsMonitor,
    TimeProvider timeProvider,
    string optionsName
) : IRefreshTokenCookie
{
    private readonly IHttpContextAccessor _accessor = Argument.IsNotNull(accessor);
    private readonly IOptionsMonitor<RefreshTokenCookieOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly string _optionsName = Argument.IsNotNull(optionsName);

    public void Write(string token, SessionRecord session, bool? persistent = null)
    {
        Argument.IsNotNullOrEmpty(token);
        Argument.IsNotNull(session);

        var isPersistent = persistent ?? (session.LifetimeClass == SessionLifetimeClass.Persistent);

        // A cookie that ends with the browser carries no expiry, so there is nothing to check.
        if (isPersistent && session.ToHostClock(session.IdleExpiresAt) <= _timeProvider.GetUtcNow())
        {
            throw new InvalidOperationException("Cannot write a refresh-token cookie for an already-expired session.");
        }

        // The browser reads Expires on its own wall clock, which the store clock tracks and a skewed or fake host
        // clock does not. Only the check above uses the host clock.
        _Append(token, isPersistent ? session.IdleExpiresAt : null);
    }

    public void Write(string token, DateTimeOffset? expiresAt)
    {
        Argument.IsNotNullOrEmpty(token);

        if (expiresAt <= _timeProvider.GetUtcNow())
        {
            throw new InvalidOperationException(
                "Cannot write a refresh-token cookie whose expiry is not in the future on the host clock. For a session "
                    + "Headless issued, call Write(token, session)."
            );
        }

        _Append(token, expiresAt);
    }

    public string? Read()
    {
        var value = _GetContext().Request.Cookies[_optionsMonitor.Get(_optionsName).Name];
        return string.IsNullOrEmpty(value) ? null : value;
    }

    public void Delete()
    {
        var options = _optionsMonitor.Get(_optionsName);
        _GetContext().Response.Cookies.Delete(options.Name, _CreateCookieOptions(options));
    }

    private void _Append(string token, DateTimeOffset? expiresAt)
    {
        var options = _optionsMonitor.Get(_optionsName);
        var cookie = _CreateCookieOptions(options);
        cookie.Expires = expiresAt;

        _GetContext().Response.Cookies.Append(options.Name, token, cookie);
    }

    // Write and Delete share identical attributes so browsers actually remove path-, domain-, and __Host-scoped cookies.
    private static CookieOptions _CreateCookieOptions(RefreshTokenCookieOptions options) =>
        new()
        {
            Path = options.Path,
            Domain = options.Domain,
            SameSite = options.SameSite,
            Secure = true,
            HttpOnly = true,
            IsEssential = true,
        };

    private HttpContext _GetContext() =>
        _accessor.HttpContext
        ?? throw new InvalidOperationException(
            "No active HttpContext is available. IRefreshTokenCookie can only be used inside an HTTP request."
        );
}
