// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Security;

namespace Headless.Authentication.AspNetCore;

#pragma warning disable MA0048 // Validator and enum live alongside options by repository convention.

/// <summary>Controls how <see cref="StepUpAuthorizationHandler"/> sources factor proofs.</summary>
[PublicAPI]
public enum StepUpValidationMode
{
    /// <summary>
    /// Reads authoritative per-factor proof timestamps from <see cref="ISessionStore"/> when registered and a
    /// <c>sid</c> claim is present, falling back to token claims otherwise.
    /// </summary>
    StoreWhenAvailable = 0,

    /// <summary>
    /// Evaluates step-up requirements solely from JWT claims (<c>amr</c>, <c>acr</c>, <c>auth_time</c>) without
    /// querying <see cref="ISessionStore"/>.
    /// </summary>
    StatelessClaimsOnly = 1,
}

/// <summary>
/// Configures ASP.NET Core JWT bearer validation and session/impersonation liveness behavior.
/// </summary>
[PublicAPI]
public sealed class HeadlessAuthenticationAspNetCoreOptions
{
    /// <summary>Default authentication scheme configured for Headless JWT bearer tokens. Defaults to <c>"Bearer"</c>.</summary>
    public string AuthenticationScheme { get; set; } = AuthenticationConstants.Schemes.Bearer;

    /// <summary>Optional default JWT realm name registered via <c>AddJwtRealm</c>. <see langword="null"/> uses the default realm.</summary>
    public string? Realm { get; set; }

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

    /// <summary>
    /// When <see langword="true"/>, appends a <c>Token-Expired: true</c> response header whenever JWT bearer
    /// authentication fails with <c>SecurityTokenExpiredException</c>. Defaults to <see langword="false"/>.
    /// </summary>
    public bool WriteTokenExpiredHeader { get; set; }

    /// <summary>
    /// Controls whether step-up authorization queries <see cref="ISessionStore"/> or evaluates token claims only.
    /// Defaults to <see cref="StepUpValidationMode.StoreWhenAvailable"/>.
    /// </summary>
    public StepUpValidationMode StepUpValidationMode { get; set; } = StepUpValidationMode.StoreWhenAvailable;

    /// <summary>Claim type mapped to <c>ClaimsIdentity.Name</c>. Defaults to <see cref="UserClaimTypes.Name"/>.</summary>
    public string NameClaimType { get; set; } = UserClaimTypes.Name;

    /// <summary>
    /// Configures where incoming JWT access tokens are extracted (header and/or path-prefix-scoped query string for
    /// WebSocket/SignalR/SSE endpoints). Defaults to <see cref="JwtTokenSources.Header"/>.
    /// </summary>
    public JwtTransportOptions Transport { get; set; } = new();

    internal HeadlessAuthenticationAspNetCoreOptions Clone() =>
        new()
        {
            AuthenticationScheme = AuthenticationScheme,
            Realm = Realm,
            ValidateImpersonationLiveness = ValidateImpersonationLiveness,
            ValidateSessionLivenessOnAllRequests = ValidateSessionLivenessOnAllRequests,
            WriteTokenExpiredHeader = WriteTokenExpiredHeader,
            StepUpValidationMode = StepUpValidationMode,
            NameClaimType = NameClaimType,
            Transport = Transport.Clone(),
        };
}

internal sealed class HeadlessAuthenticationAspNetCoreOptionsValidator
    : AbstractValidator<HeadlessAuthenticationAspNetCoreOptions>
{
    public HeadlessAuthenticationAspNetCoreOptionsValidator()
    {
        RuleFor(x => x.AuthenticationScheme).NotEmpty().Must(static s => !string.IsNullOrWhiteSpace(s));
        RuleFor(x => x.NameClaimType).NotEmpty().Must(static s => !string.IsNullOrWhiteSpace(s));
        RuleFor(x => x.Transport).NotNull().SetValidator(new JwtTransportOptionsValidator());
    }
}
