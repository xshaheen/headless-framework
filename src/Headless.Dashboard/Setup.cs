// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>Registers the Headless dashboard and mounts it on the host's endpoints.</summary>
public static class SetupDashboard
{
    /// <summary>
    /// The shell's authentication name: the name of its <see cref="DashboardAuthenticationOptions"/> options instance,
    /// its keyed <see cref="IAuthService"/>, and its authentication scheme and policies.
    /// </summary>
    internal const string AuthenticationName = "Headless.Dashboard";

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the Headless dashboard: one shell that serves every module added inside
        /// <paramref name="configure"/> under one base path, one sign-in, and one session.
        /// </summary>
        /// <remarks>
        /// Mount it with <see cref="MapHeadlessDashboard"/>; a host that registers the dashboard without mapping it
        /// fails to start. Startup reads only the modules' embedded manifests and fails when a contribution override
        /// names an id no module declares.
        /// </remarks>
        /// <param name="configure">
        /// Chooses the authentication mode, which is required, sets the base path and other shell settings, and adds
        /// modules through their <c>Add{Module}</c> extensions.
        /// </param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="configure"/> chose no authentication mode, or more than one, or the dashboard is already
        /// registered.
        /// </exception>
        public IServiceCollection AddHeadlessDashboard(Action<HeadlessDashboardSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            if (services.Any(static descriptor => descriptor.ServiceType == typeof(DashboardRegistration)))
            {
                throw new InvalidOperationException(
                    "AddHeadlessDashboard(...) was already called for this host. Register every module in one call."
                );
            }

            var setup = new HeadlessDashboardSetupBuilder(services);
            configure(setup);
            setup.Validate();

            var registration = new DashboardRegistration([.. setup.Modules]);
            registration.EndpointMappers.Add(DashboardAuthEndpoints.MapShell);
            registration.EndpointMappers.Add(_MapModules);
            registration.EndpointMappers.Add(DashboardAggregationSetup.MapAggregation);
            registration.EndpointMappers.Add(DashboardCommandsSetup.MapCommands);
            registration.EndpointMappers.Add(DashboardStreamingSetup.MapStreaming);
            // Mapped last: its catch-all serves the document for every path no other endpoint claims.
            registration.EndpointMappers.Add(DashboardServing.MapServingEndpoints);
            services.AddSingleton(registration);

            // The builder has materialized the shell's DashboardAuthenticationOptions; copy it into the shell's named
            // options so the shared name-keyed sign-in code serves the shell like any other dashboard.
            services.AddDashboardAuthentication(AuthenticationName, auth =>
            {
                auth.Mode = setup.Auth.Mode;
                auth.BasicCredentials = setup.Auth.BasicCredentials;
                auth.ApiKey = setup.Auth.ApiKey;
                auth.Host = setup.Auth.Host;
            });

            // Every application on one host name gets its own session cookie: a browser keeps one cookie per name for
            // the whole host, so a shared name would let two applications overwrite each other's session.
            services
                .AddOptions<CookieAuthenticationOptions>(DashboardHostSession.SchemeName(AuthenticationName))
                .PostConfigure<IServiceProvider>(
                    (cookie, provider) =>
                    {
                        var host = provider
                            .GetRequiredService<IOptionsMonitor<DashboardAuthenticationOptions>>()
                            .Get(AuthenticationName)
                            .Host;

                        if (string.IsNullOrEmpty(host.SessionCookieName))
                        {
                            cookie.Cookie.Name = DashboardHostSession.ShellCookieName(
                                provider.GetService<IHostEnvironment>()?.ApplicationName
                            );
                        }
                    }
                );

            services.TryAddSingleton<DashboardPermissions>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorizationHandler, DashboardAccessHandler>());

            services.Configure<HeadlessDashboardOptions, HeadlessDashboardOptionsValidator>(setup.ApplyTo);
            services.PostConfigure<HeadlessDashboardOptions>(static options =>
            {
                if (!string.IsNullOrEmpty(options.BasePath))
                {
                    options.BasePath = DashboardSpaHelper.NormalizeBasePath(options.BasePath);
                }
            });

            services.TryAddSingleton<DashboardModuleCatalog>();
            DashboardForwardingSetup.AddForwarding(services);
            DashboardAggregationSetup.AddAggregation(services);
            DashboardCommandsSetup.AddCommands(services);
            DashboardStreamingSetup.AddStreaming(services);
            DashboardServing.AddServingServices(services);
            services.TryAddSingleton<DashboardManifestProvider>();
            services.AddStartupValidator<ContributionOverrideValidator>();
            services.AddStartupValidator<DashboardShellPolicyStartupValidator>();
            services.AddTransient<IStartupFilter>(_ => new DashboardStartupFilter(registration));

            return services;
        }
    }

    /// <summary>
    /// Mounts the dashboard registered by <c>AddHeadlessDashboard(...)</c> on the host's endpoint routing, under its
    /// base path. This is the only way the dashboard is served: a host that registers it and never calls this method
    /// fails to start.
    /// </summary>
    /// <remarks>
    /// The <c>Headless</c> prefix marks the Headless-owned dashboard, as <c>AddHeadlessDashboard</c> does.
    /// Host-specific conventions for every dashboard endpoint, such as rate limiting, go on the returned builder.
    /// Do not call this method on a prefixed route group such as <c>app.MapGroup("/admin")</c>: route groups do not set
    /// <c>HttpRequest.PathBase</c>, so startup fails with <see cref="InvalidOperationException"/>; use
    /// <see cref="HeadlessDashboardSetupBuilder.SetBasePath"/> or <c>UsePathBase</c> instead.
    /// </remarks>
    /// <param name="endpoints">The host's endpoint route builder, such as the <c>WebApplication</c>.</param>
    /// <returns>A builder for conventions that apply to every dashboard endpoint.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The dashboard is not registered through <c>AddHeadlessDashboard(...)</c>, is already mapped, or its base path is
    /// the root. Startup also throws <see cref="InvalidOperationException"/> if the dashboard is mapped on a prefixed
    /// route group.
    /// </exception>
    public static IEndpointConventionBuilder MapHeadlessDashboard(this IEndpointRouteBuilder endpoints)
    {
        Argument.IsNotNull(endpoints);

        var registration = endpoints.ServiceProvider.GetService<DashboardRegistration>()
            ?? throw new InvalidOperationException(
                "The Headless dashboard is not registered. Call services.AddHeadlessDashboard(...) before "
                    + "MapHeadlessDashboard()."
            );

        if (registration.Group is not null)
        {
            throw new InvalidOperationException("MapHeadlessDashboard() was already called for this host.");
        }

        var options = endpoints.ServiceProvider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;
        var basePath = DashboardSpaHelper.NormalizeMountBasePath(options.BasePath, nameof(MapHeadlessDashboard));

        var group = endpoints.MapGroup(basePath).WithMetadata(new DashboardModeMetadata(AuthenticationName));
        registration.Group = group;
        registration.BasePath = basePath;
        registration.MountedOnRouteGroup = endpoints is RouteGroupBuilder;

        foreach (var mapEndpoints in registration.EndpointMappers)
        {
            mapEndpoints(group);
        }

        return group;
    }

    // Each module's own API sits at {base}/api/{id} behind that module's view policy, and an endpoint the module marks
    // with RequireOperate also needs its operate policy. A module refused for its SDK version maps nothing, so the
    // server withholds what the page cannot show. State-changing requests need X-Requested-With, as every
    // cookie-authenticated dashboard endpoint does.
    private static void _MapModules(RouteGroupBuilder dashboard)
    {
        var manifest = ((IEndpointRouteBuilder)dashboard)
            .ServiceProvider.GetRequiredService<DashboardManifestProvider>()
            .Manifest;

        foreach (var module in manifest.Modules)
        {
            if (module.IsRefused)
            {
                continue;
            }

            var api = dashboard
                .MapGroup("/api/" + module.Id)
                .RequireDashboardShellAccess(module.Id)
                .RequireDashboardRequestIntegrity();

            module.Module.MapEndpoints(new DashboardModuleEndpoints(module.Id, api));
        }
    }
}

/// <summary>
/// The dashboard's registration: its modules, and the route group <c>MapHeadlessDashboard()</c> created. The shell's
/// own endpoints are added through <see cref="EndpointMappers"/>, which the map call runs on that group.
/// </summary>
internal sealed class DashboardRegistration(IReadOnlyList<DashboardModuleDescriptor> modules)
{
    public IReadOnlyList<DashboardModuleDescriptor> Modules { get; } = modules;

    /// <summary>The shell's endpoint mappers, run in order on the dashboard's route group when it is mapped.</summary>
    public List<Action<RouteGroupBuilder>> EndpointMappers { get; } = [];

    /// <summary>The dashboard's route group at its base path; <see langword="null"/> until the dashboard is mapped.</summary>
    public RouteGroupBuilder? Group { get; set; }

    /// <summary>The normalized base path passed to <c>MapGroup</c> when the dashboard was mapped.</summary>
    public string? BasePath { get; set; }

    /// <summary>Whether <c>MapHeadlessDashboard()</c> was called on a <see cref="RouteGroupBuilder"/>.</summary>
    public bool MountedOnRouteGroup { get; set; }
}

/// <summary>
/// Fails the host's start when the dashboard is registered but never mapped, or when it is mapped on a prefixed route
/// group, so a misconfigured mount is not a dashboard that silently answers 404.
/// </summary>
internal sealed class DashboardStartupFilter(DashboardRegistration registration) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            next(app);

            // The host has mapped its endpoints by now: WebApplication maps them before it builds the pipeline, and a
            // Startup class maps them inside next(app).
            if (registration.Group is null)
            {
                throw new InvalidOperationException(
                    "The Headless dashboard is registered through AddHeadlessDashboard(...) but not mapped. Call "
                        + "app.MapHeadlessDashboard() on the host's endpoints."
                );
            }

            if (registration.MountedOnRouteGroup && registration.BasePath is { } basePath)
            {
                _EnsureNotOnPrefixedRouteGroup(app, basePath);
            }
        };
    }

    private static void _EnsureNotOnPrefixedRouteGroup(IApplicationBuilder app, string basePath)
    {
        var endpointDataSource = app.ApplicationServices.GetService<EndpointDataSource>();

        if (endpointDataSource is null)
        {
            return;
        }

        var documentEndpoint = endpointDataSource
            .Endpoints.OfType<RouteEndpoint>()
            .FirstOrDefault(static endpoint =>
                endpoint.Metadata.GetMetadata<DashboardDocumentEndpointMetadata>() is not null
            );

        if (documentEndpoint is null)
        {
            return;
        }

        var expectedPattern = RoutePatternFactory.Parse(basePath + DashboardServing.DocumentRoutePattern);
        var actualSegments = documentEndpoint.RoutePattern.PathSegments;
        var extraSegmentCount = actualSegments.Count - expectedPattern.PathSegments.Count;

        if (extraSegmentCount <= 0)
        {
            return;
        }

        var examplePrefix = _BuildExamplePrefix(actualSegments, extraSegmentCount);

        throw new InvalidOperationException(
            $"MapHeadlessDashboard() was called on a route group with a prefix (the document endpoint mapped to "
                + $"'{documentEndpoint.RoutePattern.RawText}' instead of '{expectedPattern.RawText}'). Route group "
                + $"prefixes do not set HttpRequest.PathBase, so dashboard asset and API URLs would answer 404. Mount "
                + $"MapHeadlessDashboard() without a route-group prefix and use "
                + $"SetBasePath(\"{examplePrefix}{basePath}\") or UsePathBase(\"{examplePrefix}\") for the whole host."
        );
    }

    private static string _BuildExamplePrefix(IReadOnlyList<RoutePatternPathSegment> segments, int count)
    {
        var builder = new StringBuilder();

        for (var i = 0; i < count; i++)
        {
            if (segments[i].Parts is not [RoutePatternLiteralPart literal])
            {
                return "/admin";
            }

            builder.Append('/').Append(literal.Content);
        }

        var candidate = builder.ToString();

        return HeadlessDashboardOptionsValidator.IsValidBasePath(candidate) ? candidate : "/admin";
    }
}

/// <summary>
/// Fails host startup when a shell module configures a ViewPolicy, OperatePolicy, PayloadPolicy, or PeerPolicy that
/// the host does not register.
/// </summary>
internal sealed class DashboardShellPolicyStartupValidator(
    IOptionsMonitor<DashboardAuthenticationOptions> auth,
    DashboardRegistration registration,
    DashboardManifestProvider manifestProvider,
    IServiceProvider services
) : IHeadlessStartupValidator
{
    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        var policies = services.GetService<IAuthorizationPolicyProvider>();
        if (policies is null)
        {
            return;
        }

        var config = auth.Get(SetupDashboard.AuthenticationName);

        if (config.Mode == DashboardAuthenticationMode.Host)
        {
            foreach (var descriptor in registration.Modules)
            {
                var moduleOptions = descriptor.ResolveOptions(services);
                await _EnsureModulePolicyAsync(policies, descriptor.Id, moduleOptions.ViewPolicy, "ViewPolicy")
                    .ConfigureAwait(false);
                await _EnsureModulePolicyAsync(policies, descriptor.Id, moduleOptions.OperatePolicy, "OperatePolicy")
                    .ConfigureAwait(false);

                if (moduleOptions is IDashboardPayloadPolicyOptions payload)
                {
                    await _EnsureModulePolicyAsync(policies, descriptor.Id, payload.PayloadPolicy, "PayloadPolicy")
                        .ConfigureAwait(false);
                }
            }
        }

        if (config.Mode != DashboardAuthenticationMode.Anonymous)
        {
            foreach (var module in manifestProvider.Manifest.Modules)
            {
                if (module.IsRefused || module.Module is not IDashboardPeerAccess peer)
                {
                    continue;
                }

                if (
                    string.IsNullOrEmpty(peer.PeerPolicy)
                    || await policies.GetPolicyAsync(peer.PeerPolicy).ConfigureAwait(false) is null
                )
                {
                    throw new InvalidOperationException(
                        $"Dashboard module '{module.Id}' admits peer calls under the authorization policy "
                            + $"'{peer.PeerPolicy}', which the host does not register."
                    );
                }
            }
        }
    }

    private static async Task _EnsureModulePolicyAsync(
        IAuthorizationPolicyProvider policies,
        string moduleId,
        string? policyName,
        string optionName
    )
    {
        if (string.IsNullOrEmpty(policyName))
        {
            return;
        }

        if (await policies.GetPolicyAsync(policyName).ConfigureAwait(false) is null)
        {
            throw new InvalidOperationException(
                $"Dashboard module '{moduleId}' sets {optionName} to '{policyName}', which the host does not register."
            );
        }
    }
}
