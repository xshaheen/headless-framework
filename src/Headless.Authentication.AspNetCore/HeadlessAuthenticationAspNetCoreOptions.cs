// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Security;

namespace Headless.Authentication.AspNetCore;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>
/// Configures ASP.NET Core JWT bearer validation and session/impersonation liveness behavior.
/// </summary>
[PublicAPI]
public sealed class HeadlessAuthenticationAspNetCoreOptions
{
    /// <summary>Authentication scheme configured for Headless JWT bearer tokens. Defaults to <c>"Bearer"</c>.</summary>
    public string AuthenticationScheme { get; set; } = AuthenticationConstants.Schemas.Bearer;

    /// <summary>
    /// When <see langword="true"/>, automatically checks <see cref="ISessionStore.IsActiveAsync"/> on incoming
    /// requests whose JWT carries an <c>act</c> impersonation claim. Defaults to <see langword="true"/>.
    /// </summary>
    public bool ValidateImpersonationLiveness { get; set; } = true;

    /// <summary>
    /// Opt-in switch to check <c>sid</c> liveness against <see cref="ISessionStore.IsActiveAsync"/> on every
    /// authenticated request, trading stateless validation for immediate revocation on normal tokens. Defaults to
    /// <see langword="false"/> (stateless JWT validation for normal tokens).
    /// </summary>
    public bool ValidateSessionLivenessOnAllRequests { get; set; }
}

internal sealed class HeadlessAuthenticationAspNetCoreOptionsValidator
    : AbstractValidator<HeadlessAuthenticationAspNetCoreOptions>
{
    public HeadlessAuthenticationAspNetCoreOptionsValidator()
    {
        RuleFor(x => x.AuthenticationScheme).NotEmpty().Must(static s => !string.IsNullOrWhiteSpace(s));
    }
}
