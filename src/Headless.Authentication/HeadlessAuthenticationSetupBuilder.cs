// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Authentication;

/// <summary>
/// Configures Headless authentication capabilities during <c>AddHeadlessAuthentication(auth =&gt; …)</c>. Capabilities
/// are opt-in: an OpenIddict host can enable only <c>AddChallenges</c> and verifiers without registering Headless
/// sessions or JWT issuance.
/// </summary>
public sealed class HeadlessAuthenticationSetupBuilder
{
    internal HeadlessAuthenticationSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal bool ChallengesEnabled { get; private set; }
    internal bool SessionsEnabled { get; private set; }
    internal bool JwtTokensEnabled { get; private set; }
    internal bool FlowPolicyEnabled { get; private set; }
    internal bool TotpEnabled { get; private set; }

    internal IConfiguration? ChallengeConfiguration { get; private set; }
    internal Action<ChallengeOptions>? ChallengeConfigurator { get; private set; }

    internal IConfiguration? SessionConfiguration { get; private set; }
    internal Action<SessionOptions>? SessionConfigurator { get; private set; }

    internal IConfiguration? JwtConfiguration { get; private set; }
    internal Action<JwtTokenOptions>? JwtConfigurator { get; private set; }

    internal IConfiguration? FlowPolicyConfiguration { get; private set; }
    internal Action<SignInFlowPolicyOptions>? FlowPolicyConfigurator { get; private set; }

    internal IConfiguration? TotpConfiguration { get; private set; }
    internal Action<TotpOptions>? TotpConfigurator { get; private set; }

    internal List<(
        string Realm,
        IConfiguration? Configuration,
        Action<JwtTokenOptions>? Configure
    )> JwtRealms { get; } = [];

    internal IList<IAuthenticationProviderOptionsExtension> StorageExtensions { get; } = [];
    internal IList<IAuthenticationProviderOptionsExtension> FeatureExtensions { get; } = [];

    /// <summary>
    /// Enables purpose-bound hashed challenges with the options configured elsewhere, or their defaults.
    /// </summary>
    /// <remarks><see cref="ChallengeOptions.Pepper"/> has no default, so set it through the options pipeline.</remarks>
    public HeadlessAuthenticationSetupBuilder AddChallenges() => AddChallenges(static _ => { });

    /// <summary>
    /// Enables purpose-bound hashed challenges (<see cref="IChallengeService"/>) and the built-in OTP and magic-link
    /// credential verifiers.
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddChallenges(Action<ChallengeOptions> configure)
    {
        Argument.IsNotNull(configure);
        ChallengesEnabled = true;

        var previous = ChallengeConfigurator;
        ChallengeConfigurator = previous is null
            ? configure
            : options =>
            {
                previous(options);
                configure(options);
            };

        return this;
    }

    /// <summary>
    /// Enables purpose-bound hashed challenges bound from <paramref name="configuration"/>.
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddChallenges(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);
        ChallengesEnabled = true;
        ChallengeConfiguration = configuration;
        return this;
    }

    /// <summary>
    /// Enables single-row rotating sessions with the options configured elsewhere, or their defaults.
    /// </summary>
    /// <remarks><see cref="SessionOptions.Pepper"/> has no default, so set it through the options pipeline.</remarks>
    public HeadlessAuthenticationSetupBuilder AddSessions() => AddSessions(static _ => { });

    /// <summary>
    /// Enables single-row rotating sessions (<see cref="ISessionManager"/>), impersonation
    /// (<see cref="IImpersonationManager"/>), and flow evaluation (<see cref="IAuthenticationFlowEvaluator"/>).
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddSessions(Action<SessionOptions> configure)
    {
        Argument.IsNotNull(configure);
        SessionsEnabled = true;

        var previous = SessionConfigurator;
        SessionConfigurator = previous is null
            ? configure
            : options =>
            {
                previous(options);
                configure(options);
            };

        return this;
    }

    /// <summary>
    /// Enables single-row rotating sessions bound from <paramref name="configuration"/>.
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddSessions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);
        SessionsEnabled = true;
        SessionConfiguration = configuration;
        return this;
    }

    /// <summary>
    /// Enables Headless JWT access-token issuance and JWKS exposure with the options configured elsewhere, or their
    /// defaults.
    /// </summary>
    /// <remarks>
    /// The issuer, audiences, and signing keys have no default, so set them through the options pipeline.
    /// </remarks>
    public HeadlessAuthenticationSetupBuilder AddJwtTokens() => AddJwtTokens(static _ => { });

    /// <summary>
    /// Enables Headless JWT access-token issuance (<see cref="IAccessTokenIssuer"/>) and public JWKS exposure
    /// (<see cref="IJwksProvider"/>).
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddJwtTokens(Action<JwtTokenOptions> configure)
    {
        Argument.IsNotNull(configure);
        JwtTokensEnabled = true;

        var previous = JwtConfigurator;
        JwtConfigurator = previous is null
            ? configure
            : options =>
            {
                previous(options);
                configure(options);
            };

        return this;
    }

    /// <summary>
    /// Enables Headless JWT access-token issuance and JWKS exposure bound from <paramref name="configuration"/>.
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddJwtTokens(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);
        JwtTokensEnabled = true;
        JwtConfiguration = configuration;
        return this;
    }

    /// <summary>
    /// Registers an isolated named JWT realm (e.g., <c>"admin"</c> alongside the default tenant realm) with its own
    /// issuer, audiences, signing keys, and JWKS endpoint.
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddJwtRealm(string realm, Action<JwtTokenOptions> configure)
    {
        Argument.IsNotNullOrWhiteSpace(realm);
        Argument.IsNotNull(configure);
        JwtTokensEnabled = true;
        JwtRealms.Add((realm, null, configure));
        return this;
    }

    /// <summary>Registers an isolated named JWT realm bound from <paramref name="configuration"/>.</summary>
    public HeadlessAuthenticationSetupBuilder AddJwtRealm(string realm, IConfiguration configuration)
    {
        Argument.IsNotNullOrWhiteSpace(realm);
        Argument.IsNotNull(configuration);
        JwtTokensEnabled = true;
        JwtRealms.Add((realm, configuration, null));
        return this;
    }

    /// <summary>
    /// Enables the built-in sign-in and step-up flow policy rules with the options configured elsewhere, or their
    /// defaults.
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddFlowPolicy() => AddFlowPolicy(static _ => { });

    /// <summary>Configures built-in sign-in and step-up flow policy rules.</summary>
    public HeadlessAuthenticationSetupBuilder AddFlowPolicy(Action<SignInFlowPolicyOptions> configure)
    {
        Argument.IsNotNull(configure);
        FlowPolicyEnabled = true;

        var previous = FlowPolicyConfigurator;
        FlowPolicyConfigurator = previous is null
            ? configure
            : options =>
            {
                previous(options);
                configure(options);
            };

        return this;
    }

    /// <summary>Configures built-in sign-in and step-up flow policy rules bound from <paramref name="configuration"/>.</summary>
    public HeadlessAuthenticationSetupBuilder AddFlowPolicy(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);
        FlowPolicyEnabled = true;
        FlowPolicyConfiguration = configuration;
        return this;
    }

    /// <summary>
    /// Enables encrypted RFC 6238 TOTP authenticators (<see cref="ITotpService"/>), monotonic-step
    /// <see cref="ICredentialVerifier{T}"/> for <see cref="TotpCredential"/>, and hashed single-use recovery codes for
    /// <see cref="RecoveryCodeCredential"/>. Requires <c>IFieldEncryptor</c> (<c>Headless.Encryption</c>) and a storage
    /// provider.
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddTotp(Action<TotpOptions>? configure = null)
    {
        TotpEnabled = true;

        if (configure is not null)
        {
            var previous = TotpConfigurator;
            TotpConfigurator = previous is null
                ? configure
                : options =>
                {
                    previous(options);
                    configure(options);
                };
        }

        return this;
    }

    /// <summary>
    /// Enables encrypted RFC 6238 TOTP authenticators and single-use recovery codes bound from
    /// <paramref name="configuration"/>.
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddTotp(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);
        TotpEnabled = true;
        TotpConfiguration = configuration;
        return this;
    }

    /// <summary>Registers a custom credential verifier feeding the common <see cref="ICredentialVerifier{TCredential}"/> contract.</summary>
    public HeadlessAuthenticationSetupBuilder AddVerifier<
        TCredential,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TVerifier
    >()
        where TVerifier : class, ICredentialVerifier<TCredential>
    {
        Services.TryAddScoped<ICredentialVerifier<TCredential>, TVerifier>();
        return this;
    }

    /// <summary>Registers a scoped <see cref="IClaimsEnricher"/> invoked on session issuance and refresh.</summary>
    public HeadlessAuthenticationSetupBuilder AddClaimsEnricher<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TEnricher
    >()
        where TEnricher : class, IClaimsEnricher
    {
        Services.TryAddEnumerable(ServiceDescriptor.Scoped<IClaimsEnricher, TEnricher>());
        return this;
    }

    /// <summary>Registers a scoped <see cref="ISignInFlowPolicy"/> evaluated alongside built-in rules.</summary>
    public HeadlessAuthenticationSetupBuilder AddFlowPolicy<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPolicy
    >()
        where TPolicy : class, ISignInFlowPolicy
    {
        FlowPolicyEnabled = true;
        Services.TryAddEnumerable(ServiceDescriptor.Scoped<ISignInFlowPolicy, TPolicy>());
        return this;
    }

    /// <summary>
    /// Registers a scoped <see cref="ISessionRefreshValidator"/> evaluated after HMAC verification and before rotation
    /// commits.
    /// </summary>
    public HeadlessAuthenticationSetupBuilder AddRefreshValidator<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TValidator
    >()
        where TValidator : class, ISessionRefreshValidator
    {
        Services.TryAddEnumerable(ServiceDescriptor.Scoped<ISessionRefreshValidator, TValidator>());
        return this;
    }

    /// <summary>Registers a scoped <see cref="ISessionLifecycleHook"/> notified on session transitions.</summary>
    public HeadlessAuthenticationSetupBuilder AddLifecycleHook<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THook
    >()
        where THook : class, ISessionLifecycleHook
    {
        Services.TryAddEnumerable(ServiceDescriptor.Scoped<ISessionLifecycleHook, THook>());
        return this;
    }

    /// <summary>
    /// Registers a storage provider extension (called by <c>UseInMemory</c>, <c>UsePostgreSql</c>, or
    /// <c>UseSqlServer</c>).
    /// </summary>
    public void RegisterStorageExtension(IAuthenticationProviderOptionsExtension extension)
    {
        Argument.IsNotNull(extension);
        StorageExtensions.Add(extension);
    }

    /// <summary>
    /// Registers an integration capability extension (called by <c>AddIdentityVerifiers</c> or <c>AddAspNetCore</c>).
    /// </summary>
    public void RegisterFeatureExtension(IAuthenticationProviderOptionsExtension extension)
    {
        Argument.IsNotNull(extension);
        FeatureExtensions.Add(extension);
    }
}
