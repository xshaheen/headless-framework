// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Validators;
using Microsoft.AspNetCore.Http;

namespace Headless.Authentication.AspNetCore;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures the cookie managed by <see cref="IRefreshTokenCookie"/>.</summary>
/// <remarks>
/// <c>Secure</c>, <c>HttpOnly</c>, and <c>IsEssential</c> are always enabled and cannot be turned off: a refresh token
/// must never travel over plain HTTP, be readable from browser script, or be suppressed by consent middleware.
/// </remarks>
public sealed class RefreshTokenCookieOptions
{
    /// <summary>The prefix that locks a cookie to the exact host that set it, with path <c>/</c> and no domain.</summary>
    public const string HostPrefix = "__Host-";

    /// <summary>
    /// Cookie name. Defaults to <c>__Host-headless_session</c>, enforcing <see cref="Path"/> <c>"/"</c> and no
    /// <see cref="Domain"/>. Drop the <c>__Host-</c> prefix (or use <c>__Secure-</c>) if narrowing <see cref="Path"/>
    /// to a dedicated refresh route. Each registered refresh-token cookie needs its own name, compared without case.
    /// </summary>
    public string Name { get; set; } = HostPrefix + "headless_session";

    /// <summary>Cookie path. Must start with <c>/</c>. Defaults to <c>"/"</c>.</summary>
    public string Path { get; set; } = "/";

    /// <summary>
    /// Optional cookie domain. Defaults to <see langword="null"/> (host-only). Must stay <see langword="null"/> when
    /// <see cref="Name"/> starts with <see cref="HostPrefix"/>.
    /// </summary>
    public string? Domain { get; set; }

    /// <summary>
    /// Cookie <c>SameSite</c> mode: <see cref="SameSiteMode.Strict"/> (default) or <see cref="SameSiteMode.Lax"/>.
    /// <see cref="SameSiteMode.None"/> is refused because refresh-token cookies must not be sent cross-site.
    /// </summary>
    public SameSiteMode SameSite { get; set; } = SameSiteMode.Strict;
}

internal sealed class RefreshTokenCookieOptionsValidator : AbstractValidator<RefreshTokenCookieOptions>
{
    public RefreshTokenCookieOptionsValidator()
    {
        RuleFor(x => x.Name)
            .Must(HttpTokenValidator.IsValid)
            .WithMessage(
                "The refresh-token cookie Name must be a valid HTTP token: only ASCII letters, digits, and !#$%&'*+-.^_`|~ are allowed."
            );

        RuleFor(x => x.Path)
            .Must(static path => path?.StartsWith('/', StringComparison.Ordinal) == true)
            .WithMessage("The refresh-token cookie Path must start with '/'.");

        RuleFor(x => x.Domain).NotEmpty().When(static x => x.Domain is not null);

        // Browsers silently discard a __Host- cookie (matched case-insensitively per RFC 6265bis) that sets any
        // Domain or a Path other than '/'.
        When(
            static x =>
                x.Name?.StartsWith(RefreshTokenCookieOptions.HostPrefix, StringComparison.OrdinalIgnoreCase) == true,
            () =>
            {
                RuleFor(x => x.Path).Equal("/").WithMessage("A cookie named with the __Host- prefix needs Path '/'.");
                RuleFor(x => x.Domain)
                    .Null()
                    .WithMessage("A cookie named with the __Host- prefix must not set a Domain.");
            }
        );

        RuleFor(x => x.SameSite)
            .Must(static mode => mode is SameSiteMode.Strict or SameSiteMode.Lax)
            .WithMessage("The refresh-token cookie SameSite must be Strict or Lax.");
    }
}
