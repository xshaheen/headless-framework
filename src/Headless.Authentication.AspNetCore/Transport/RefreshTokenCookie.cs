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

        var options = _optionsMonitor.Get(_optionsName);
        var cookie = _CreateCookieOptions(options);

        // The browser reads Expires on its own wall clock, which the store clock tracks and a skewed or fake host
        // clock does not. Only the check above uses the host clock.
        cookie.Expires = isPersistent ? session.IdleExpiresAt : null;

        _GetContext().Response.Cookies.Append(options.Name, token, cookie);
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
