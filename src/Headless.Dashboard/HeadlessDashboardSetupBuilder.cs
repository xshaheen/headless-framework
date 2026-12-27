// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>
/// Fluent builder passed to the <c>AddHeadlessDashboard</c> delegate: chooses how operators sign in, where the
/// dashboard is served, and which modules it shows.
/// </summary>
/// <remarks>
/// Exactly one of <see cref="WithHostAuthentication()"/>, <see cref="WithBasicAuth"/>, <see cref="WithApiKey"/>, or
/// <see cref="WithNoAuth"/> must be called; without one, <c>AddHeadlessDashboard</c> throws, so a dashboard never ships
/// unauthenticated by omission. Module packages add themselves through their own <c>Add{Module}</c> extensions on this
/// builder, which call <see cref="AddModule{TModule, TOptions}"/>.
/// </remarks>
[PublicAPI]
public sealed partial class HeadlessDashboardSetupBuilder
{
    private static readonly FrozenSet<string> _ReservedModuleIds = FrozenSet.Create(
        StringComparer.Ordinal,
        "api",
        "auth",
        "m",
        // The shell's own pages share the route space with module ids.
        "needs-you",
        "sign-in",
        "shell",
        "trace"
    );

    private readonly List<Action<DashboardContentSecurityPolicy>> _contentSecurityPolicyActions = [];
    private readonly List<Action<ContributionOverrides, IServiceProvider>> _contributionConfigurators = [];
    private readonly List<Action<DashboardForwardingOptions, IServiceProvider>> _forwardingConfigurators = [];
    private string? _basePath;
    private string? _traceLinkTemplate;

    internal HeadlessDashboardSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    /// <summary>
    /// Gets the host's service collection, so a module package's <c>Add{Module}</c> extension registers the module's
    /// own services and options beside it.
    /// </summary>
    public IServiceCollection Services { get; }

    internal DashboardAuthenticationOptions Auth { get; } = new();

    internal bool AuthConfigured { get; private set; }

    internal List<DashboardModuleDescriptor> Modules { get; } = [];

    /// <summary>
    /// Signs operators in through the host application with the host's default policy for viewing and operating. An
    /// operator signs in once, through <c>{base}/sign-in</c> or by posting the host's own credential to
    /// <c>{base}/api/auth/session</c>, and the dashboard then authenticates with its own session cookie alone.
    /// </summary>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">An authentication mode was already chosen on this builder.</exception>
    public HeadlessDashboardSetupBuilder WithHostAuthentication()
    {
        return WithHostAuthentication(static _ => { });
    }

    /// <summary>
    /// Signs operators in through the host application. An operator signs in once, through <c>{base}/sign-in</c> or by
    /// posting the host's own credential to <c>{base}/api/auth/session</c>, and the dashboard then authenticates with
    /// its own session cookie alone.
    /// </summary>
    /// <remarks>
    /// The session cookie is <c>SameSite=Strict</c> and host-only, so the dashboard must be served from the host's own
    /// origin.
    /// </remarks>
    /// <param name="configure">
    /// Sets the shell's view and operate policies, the sign-in challenge scheme, and the session's cookie name and
    /// lifetimes. A module's own policies override the shell's.
    /// </param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">An authentication mode was already chosen on this builder.</exception>
    public HeadlessDashboardSetupBuilder WithHostAuthentication(Action<DashboardHostAuthenticationOptions> configure)
    {
        Argument.IsNotNull(configure);
        _EnsureAuthModeNotConfigured();

        var host = new DashboardHostAuthenticationOptions();
        configure(host);

        Auth.Mode = DashboardAuthenticationMode.Host;
        Auth.Host = host;
        AuthConfigured = true;

        return this;
    }

    /// <summary>
    /// Signs operators in with one user name and password. The sign-in page takes the credential once, and the browser
    /// then holds only the session cookie.
    /// </summary>
    /// <remarks>
    /// The session cookie is protected by the host's Data Protection key ring, so every instance serving the dashboard
    /// must share that key ring. Changing the password ends every session issued under the old one at its next request.
    /// A script may still send the credential as a <c>Basic</c> authorization header on every request.
    /// </remarks>
    /// <param name="username">The user name. Must not contain <c>:</c>.</param>
    /// <param name="password">The password.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="username"/> or <paramref name="password"/> is <see langword="null"/>, empty, or white space,
    /// or <paramref name="username"/> contains <c>:</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">An authentication mode was already chosen on this builder.</exception>
    public HeadlessDashboardSetupBuilder WithBasicAuth(string username, string password)
    {
        Argument.IsNotNullOrWhiteSpace(username);
        Argument.IsNotNullOrWhiteSpace(password);

        if (username.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Basic authentication user names cannot contain ':', because HTTP Basic credentials split at the first colon.",
                nameof(username)
            );
        }

        _EnsureAuthModeNotConfigured();

        Auth.Mode = DashboardAuthenticationMode.Basic;
        Auth.BasicCredentials = $"{username}:{password}".ToBase64();
        AuthConfigured = true;

        return this;
    }

    /// <summary>
    /// Signs operators and scripts in with one API key. The sign-in page takes the key once, and the browser then holds
    /// only the session cookie; a script sends the key as a bearer token.
    /// </summary>
    /// <remarks>
    /// The session cookie is protected by the host's Data Protection key ring, so every instance serving the dashboard
    /// must share that key ring. Changing the key ends every session issued under the old one at its next request.
    /// </remarks>
    /// <param name="apiKey">The API key.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="apiKey"/> is <see langword="null"/>, empty, or white space.</exception>
    /// <exception cref="InvalidOperationException">An authentication mode was already chosen on this builder.</exception>
    public HeadlessDashboardSetupBuilder WithApiKey(string apiKey)
    {
        Argument.IsNotNullOrWhiteSpace(apiKey);
        _EnsureAuthModeNotConfigured();

        Auth.Mode = DashboardAuthenticationMode.ApiKey;
        Auth.ApiKey = apiKey;
        AuthConfigured = true;

        return this;
    }

    /// <summary>
    /// Serves the dashboard without sign-in, to anyone who can reach it. Only suitable for development or a trusted
    /// network.
    /// </summary>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">An authentication mode was already chosen on this builder.</exception>
    public HeadlessDashboardSetupBuilder WithNoAuth()
    {
        _EnsureAuthModeNotConfigured();

        Auth.Mode = DashboardAuthenticationMode.Anonymous;
        AuthConfigured = true;

        return this;
    }

    /// <summary>
    /// Sets the path under the host's <c>PathBase</c> at which the dashboard is served, normalized to start with
    /// <c>/</c> and drop one trailing <c>/</c>. Defaults to <see cref="HeadlessDashboardOptions.DefaultBasePath"/>;
    /// the root, empty segments (<c>//</c>), dot segments (<c>.</c> or <c>..</c>), white space, control characters,
    /// and <c>{</c>, <c>}</c>, <c>?</c>, <c>#</c>, <c>%</c>, or <c>\</c> are refused when the host starts.
    /// </summary>
    /// <param name="basePath">The base path, such as <c>/ops</c>.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="basePath"/> is <see langword="null"/>, empty, or white space.</exception>
    public HeadlessDashboardSetupBuilder SetBasePath(string basePath)
    {
        _basePath = Argument.IsNotNullOrWhiteSpace(basePath);

        return this;
    }

    /// <summary>
    /// Sets the link to the host's tracing tool, so an object that carries a W3C trace id offers <c>Open in tracing tool</c>.
    /// </summary>
    /// <param name="template">
    /// An absolute <c>http</c> or <c>https</c> URL with <c>{traceId}</c> where the trace id goes, such as
    /// <c>https://apm.example/trace/{traceId}</c>.
    /// </param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="template"/> is <see langword="null"/>, empty, or white space.</exception>
    public HeadlessDashboardSetupBuilder SetTraceLinkTemplate(string template)
    {
        _traceLinkTemplate = Argument.IsNotNullOrWhiteSpace(template);

        return this;
    }

    /// <summary>Adds sources to the dashboard's Content Security Policy.</summary>
    /// <param name="configure">Adds the sources.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessDashboardSetupBuilder ConfigureContentSecurityPolicy(
        Action<DashboardContentSecurityPolicy> configure
    )
    {
        Argument.IsNotNull(configure);

        _contentSecurityPolicyActions.Add(configure);

        return this;
    }

    /// <summary>
    /// Binds contribution overrides from the <see cref="ContributionOverrides.SectionPath"/>
    /// (<c>Headless:Dashboard:Contributions</c>) configuration section, with the keys <c>Disable</c> and <c>Order</c>.
    /// Adds to any overrides set in code.
    /// </summary>
    /// <returns>The same builder for chaining.</returns>
    public HeadlessDashboardSetupBuilder Contributions()
    {
        _contributionConfigurators.Add(
            static (overrides, serviceProvider) =>
                serviceProvider
                    .GetRequiredService<IConfiguration>()
                    .GetSection(ContributionOverrides.SectionPath)
                    .Bind(overrides)
        );

        return this;
    }

    /// <summary>Disables or reorders module contributions by id.</summary>
    /// <param name="configure">Sets the overrides, such as <c>c =&gt; c.Disable("messaging.nav.gateway")</c>.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessDashboardSetupBuilder Contributions(Action<ContributionOverrides> configure)
    {
        Argument.IsNotNull(configure);

        _contributionConfigurators.Add((overrides, _) => configure(overrides));

        return this;
    }

    /// <summary>
    /// Binds contribution overrides from configuration, usually the <c>Headless:Dashboard:Contributions</c> section,
    /// with the keys <c>Disable</c> and <c>Order</c>. Adds to any overrides set in code.
    /// </summary>
    /// <param name="configuration">The configuration section.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessDashboardSetupBuilder Contributions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        _contributionConfigurators.Add((overrides, _) => configuration.Bind(overrides));

        return this;
    }

    /// <summary>
    /// Binds node-to-node forwarding settings from the <see cref="DashboardForwardingOptions.SectionPath"/>
    /// (<c>Headless:Dashboard:Forwarding</c>) configuration section.
    /// </summary>
    /// <returns>The same builder for chaining.</returns>
    public HeadlessDashboardSetupBuilder ConfigureForwarding()
    {
        Services.TrackOptionsConfigurationSection<HeadlessDashboardOptions>("Headless:Dashboard");
        _forwardingConfigurators.Add(
            static (forwarding, serviceProvider) =>
                serviceProvider
                    .GetRequiredService<IConfiguration>()
                    .GetSection(DashboardForwardingOptions.SectionPath)
                    .Bind(forwarding)
        );

        return this;
    }

    /// <summary>
    /// Configures how this node calls other discovered nodes and admits their forwarded calls.
    /// </summary>
    /// <param name="configure">Sets the forwarding key or policy, clock skew, access ceiling, and response limit.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessDashboardSetupBuilder ConfigureForwarding(Action<DashboardForwardingOptions> configure)
    {
        Argument.IsNotNull(configure);

        _forwardingConfigurators.Add((forwarding, _) => configure(forwarding));

        return this;
    }

    /// <summary>
    /// Binds node-to-node forwarding settings from configuration, usually the <c>Headless:Dashboard:Forwarding</c> section.
    /// </summary>
    /// <param name="configuration">The configuration section.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessDashboardSetupBuilder ConfigureForwarding(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        _forwardingConfigurators.Add((forwarding, _) => configuration.Bind(forwarding));

        return this;
    }

    /// <summary>
    /// Adds a module to the dashboard. Module packages call this from their own <c>Add{Module}</c> extension; a host
    /// calls that extension instead.
    /// </summary>
    /// <remarks>
    /// The module is resolved from the container as a singleton. Its access policies are read from
    /// <typeparamref name="TOptions"/>, so register and configure those options on <see cref="Services"/> as the
    /// module package's other options are.
    /// </remarks>
    /// <typeparam name="TModule">The module.</typeparam>
    /// <typeparam name="TOptions">The module's options, carrying its view and operate policies.</typeparam>
    /// <param name="id">
    /// The module's id, equal to <see cref="IDashboardModule.Id"/>: a lower-case kebab token such as <c>jobs</c>, used
    /// as a URL segment, so <c>api</c>, <c>auth</c>, <c>m</c>, <c>needs-you</c>, <c>sign-in</c>, <c>shell</c>, and
    /// <c>trace</c> are reserved.
    /// </param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="id"/> is not a lower-case kebab token, or is reserved.
    /// </exception>
    /// <exception cref="InvalidOperationException">A module with the same id is already added.</exception>
    public HeadlessDashboardSetupBuilder AddModule<TModule, TOptions>(string id)
        where TModule : class, IDashboardModule
        where TOptions : DashboardModuleOptions
    {
        Argument.IsNotNullOrWhiteSpace(id);

        if (!_ModuleIdRegex.IsMatch(id))
        {
            throw new ArgumentException(
                $"Dashboard module id '{id}' is not a lower-case kebab token such as 'jobs' or 'audit-log'.",
                nameof(id)
            );
        }

        if (_ReservedModuleIds.Contains(id))
        {
            throw new ArgumentException(
                $"Dashboard module id '{id}' is reserved by the dashboard shell. Reserved ids: "
                    + string.Join(", ", _ReservedModuleIds.Order(StringComparer.Ordinal))
                    + ".",
                nameof(id)
            );
        }

        if (Modules.Exists(module => string.Equals(module.Id, id, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"A dashboard module with the id '{id}' is already added.");
        }

        Services.TryAddSingleton<TModule>();

        Modules.Add(
            new DashboardModuleDescriptor
            {
                Id = id,
                ResolveModule = static services => services.GetRequiredService<TModule>(),
                ResolveOptions = static services => services.GetRequiredService<IOptions<TOptions>>().Value,
            }
        );

        return this;
    }

    private void _EnsureAuthModeNotConfigured()
    {
        if (!AuthConfigured)
        {
            return;
        }

        var existing = Auth.Mode switch
        {
            DashboardAuthenticationMode.Host => nameof(WithHostAuthentication),
            DashboardAuthenticationMode.Basic => nameof(WithBasicAuth),
            DashboardAuthenticationMode.ApiKey => nameof(WithApiKey),
            DashboardAuthenticationMode.Anonymous => nameof(WithNoAuth),
            _ => Auth.Mode.ToString(),
        };

        throw new InvalidOperationException(
            $"Headless dashboard authentication mode was already configured with {existing}. Call only one of "
                + "WithHostAuthentication, WithBasicAuth, WithApiKey, or WithNoAuth."
        );
    }

    /// <summary>Checks that the registration chose an authentication mode.</summary>
    /// <exception cref="InvalidOperationException">No authentication mode was chosen.</exception>
    internal void Validate()
    {
        if (!AuthConfigured)
        {
            throw new InvalidOperationException(
                "Headless dashboard authentication was not configured. Call WithHostAuthentication, WithBasicAuth, or "
                    + "WithApiKey to secure the dashboard, or WithNoAuth to run it unauthenticated (development or "
                    + "trusted-network use only)."
            );
        }
    }

    internal void ApplyTo(HeadlessDashboardOptions options, IServiceProvider serviceProvider)
    {
        options.AuthMode = Auth.Mode;

        if (_basePath is not null)
        {
            options.BasePath = _basePath;
        }

        if (_traceLinkTemplate is not null)
        {
            options.TraceLinkTemplate = _traceLinkTemplate;
        }

        foreach (var configure in _contentSecurityPolicyActions)
        {
            configure(options.ContentSecurityPolicy);
        }

        foreach (var configure in _contributionConfigurators)
        {
            configure(options.Contributions, serviceProvider);
        }

        foreach (var configure in _forwardingConfigurators)
        {
            configure(options.Forwarding, serviceProvider);
        }
    }

    [GeneratedRegex(
        @"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*\z",
        RegexOptions.None,
        matchTimeoutMilliseconds: RegexPatterns.MatchTimeoutMilliseconds
    )]
    private static partial Regex _ModuleIdRegex { get; }
}
