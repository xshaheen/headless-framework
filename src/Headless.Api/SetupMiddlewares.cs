// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Context;
using Headless.MultiTenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Api;

[PublicAPI]
public static class SetupMiddlewares
{
    // UseAuthorization() sets this builder property before adding its middleware
    // (Microsoft.AspNetCore.Builder.AuthorizationAppBuilderExtensions); ASP.NET Core keeps the constant
    // internal, so its value is mirrored here. Its presence when the rewriter is added means authorization
    // already sits ahead of it in the pipeline.
    private const string _AuthorizationMiddlewareSetKey = "__AuthorizationMiddlewareSet";

    /// <summary>
    /// Adds the no-cache headers middleware to the pipeline. When the response completes without
    /// an explicit <c>Cache-Control</c> header, the middleware injects
    /// <c>Cache-Control: no-cache,no-store,must-revalidate</c>.
    /// </summary>
    /// <param name="application">The application builder.</param>
    /// <returns>The same application builder.</returns>
    public static IApplicationBuilder UseNoCacheWhenMissingCacheHeaders(this IApplicationBuilder application)
    {
        return application.UseMiddleware<NoCacheHeadersMiddleware>();
    }

    /// <summary>
    /// Registers <c>StatusCodesRewriterMiddleware</c> as a singleton in the DI container.
    /// Call <see cref="UseStatusCodesRewriter"/> after this to add it to the pipeline.
    /// </summary>
    /// <remarks>
    /// Also decorates the registered <see cref="IPolicyEvaluator"/>: when authorization forbids a request and its
    /// handlers called <c>Fail(new AuthorizationFailureReason(...))</c>, the 403 problem response carries the reasons'
    /// messages as its <c>detail</c>. Those messages reach the caller, so keep internal detail out of them. A handler
    /// that set its own rejection keeps it, and a challenge (401) is unchanged. A custom
    /// <see cref="IAuthorizationMiddlewareResultHandler"/> keeps the detail whether it is registered before or after
    /// this call. An <see cref="IPolicyEvaluator"/> registered after this call replaces the decorator.
    /// </remarks>
    /// <param name="services">The service collection to register into.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddStatusCodesRewriterMiddleware(this IServiceCollection services)
    {
        services.TryAddSingleton<StatusCodesRewriterMiddleware>();

        // The rewriter writes the 403 with the authorization failure reasons as its detail; the policy-evaluator
        // decorator is what hands it that rejection. AddAuthorization registers the default evaluator with TryAdd, so
        // registering it first keeps one registration whichever call runs first and gives the decorator something to
        // wrap. The marker keeps a repeated call from wrapping twice.
        if (!services.IsAdded<AuthorizationFailureReasonMarker>())
        {
            services.AddSingleton(new AuthorizationFailureReasonMarker());
            services.TryAddTransient<IPolicyEvaluator, PolicyEvaluator>();
            services.TryDecorateWith<IPolicyEvaluator, AuthorizationFailureReasonPolicyEvaluator>();
        }

        return services;
    }

    private sealed class AuthorizationFailureReasonMarker;

    /// <summary>
    /// Adds the status-codes rewriter middleware to the ASP.NET Core request pipeline.
    /// It intercepts bare 400, 401, 403, 404, and 413 responses (without an existing body) and rewrites them
    /// as structured <c>application/problem+json</c> responses via <see cref="IProblemDetailsCreator"/>.
    /// A request carrying an <see cref="IStatusCodeRejectionFeature"/> is offered to that feature first,
    /// so the handler that failed the request (for example the tenant requirement's
    /// <c>g:tenant_required</c> rejection) writes its own response.
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <remarks>
    /// <para>
    /// Call this before <c>UseAuthorization()</c> so it wraps authorization: a failed evaluation
    /// short-circuits, so a rewriter added after authorization never sees the rejection it should write.
    /// </para>
    /// <para>
    /// Notifies any registered <see cref="IStatusCodesRewriterCalledNotifier"/> (e.g.,
    /// <c>HeadlessServiceDefaultsStartupValidator</c>) synchronously before adding the middleware,
    /// and records the placement on an already-configured tenant catalog seam —
    /// <see cref="TenantCatalogPosture.StatusCodesRewriterRuntimeMarker"/> when authorization has not been
    /// added yet, <see cref="TenantCatalogPosture.StatusCodesRewriterAfterAuthorizationRuntimeMarker"/> when
    /// it has — so <c>TenantCatalogPostureValidator</c> can fail a catalog-resolution host whose mismatch
    /// rejection would otherwise stay distinguishable from the unknown-tenant rejection. Authorization that
    /// <c>WebApplication</c> adds implicitly, or that runs inside a <c>UseWhen</c> branch, is not visible
    /// here.
    /// </para>
    /// </remarks>
    /// <returns>The same application builder.</returns>
    public static IApplicationBuilder UseStatusCodesRewriter(this IApplicationBuilder app)
    {
        // Notify any registered observer (e.g. HeadlessServiceDefaultsStartupValidator) that the middleware was wired.
        if (
            app.ApplicationServices.GetService(typeof(IStatusCodesRewriterCalledNotifier))
            is IStatusCodesRewriterCalledNotifier notifier
        )
        {
            notifier.OnCalled();
        }

        // The notifier above is implemented by Headless.Api.ServiceDefaults, which a plain Headless.Api
        // catalog host does not reference; the posture manifest is the channel Headless.MultiTenancy's startup
        // validator can actually observe, and it is the same one UseHeadlessTenantCatalogResolution() writes
        // its pipeline marker to. Gated on an already-recorded seam so a host with no catalog does not
        // materialize an empty Catalog seam in the manifest — AddHeadlessTenancy(...) always runs before the
        // pipeline is composed, so a configured catalog is recorded by this point.
        if (
            app.ApplicationServices.GetService<TenantPostureManifest>() is { } manifest
            && manifest.IsConfigured(TenantCatalogPosture.Seam)
        )
        {
            manifest.MarkRuntimeApplied(
                TenantCatalogPosture.Seam,
                app.Properties.ContainsKey(_AuthorizationMiddlewareSetKey)
                    ? TenantCatalogPosture.StatusCodesRewriterAfterAuthorizationRuntimeMarker
                    : TenantCatalogPosture.StatusCodesRewriterRuntimeMarker
            );
        }

        return app.UseMiddleware<StatusCodesRewriterMiddleware>();
    }

    /// <summary>
    /// Registers <c>TenantResolutionMiddleware</c> as a singleton in the DI container.
    /// Call <see cref="UseTenantResolution"/> (or <see cref="SetupApiTenancy.UseHeadlessTenancy"/>)
    /// after this to add it to the pipeline.
    /// </summary>
    /// <param name="services">The service collection to register into.</param>
    /// <returns>The same service collection.</returns>
    internal static IServiceCollection AddTenantResolution(this IServiceCollection services)
    {
        services.TryAddSingleton<TenantResolutionMiddleware>();
        return services;
    }

    /// <summary>
    /// Adds <c>TenantResolutionMiddleware</c> to the pipeline. It reads the configured tenant claim
    /// from the authenticated principal and sets <see cref="Headless.MultiTenancy.ICurrentTenant"/>
    /// for the duration of the request. Endpoints decorated with <see cref="SkipTenantResolutionAttribute"/>
    /// are bypassed entirely. Unauthenticated requests are passed through without setting a tenant.
    /// </summary>
    /// <param name="application">The application builder.</param>
    /// <returns>The same application builder.</returns>
    /// <remarks>
    /// Place this after <c>UseAuthentication()</c> and before <c>UseAuthorization()</c>.
    /// A one-time process-level warning is emitted when the middleware observes a request that
    /// has not been processed by <c>AuthenticationMiddleware</c> (likely ordering misconfiguration).
    /// Prefer <see cref="SetupApiTenancy.UseHeadlessTenancy"/> when HTTP tenancy was configured
    /// through the tenancy builder — it guards against double-registration and validates the setup.
    /// </remarks>
    internal static IApplicationBuilder UseTenantResolution(this IApplicationBuilder application)
    {
        return application.UseMiddleware<TenantResolutionMiddleware>();
    }

    /// <summary>
    /// Registers <c>TenantCatalogResolutionMiddleware</c> as a singleton in the DI container, together
    /// with the services its rejection and integrity paths depend on.
    /// Call <see cref="UseTenantCatalogResolution"/> (or
    /// <see cref="SetupApiTenancy.UseHeadlessTenantCatalogResolution"/>) after this to add it to the
    /// pipeline.
    /// </summary>
    /// <param name="services">The service collection to register into.</param>
    /// <returns>The same service collection.</returns>
    /// <remarks>
    /// Also registers the post-authorization mapping-integrity handler
    /// (<c>TenantIdentifierIntegrityHandler</c>) and
    /// <see cref="Microsoft.AspNetCore.Http.IHttpContextAccessor"/>, so cross-tenant integrity
    /// enforcement is inseparable from the middleware — a host wiring this low-level pair directly would
    /// otherwise get identifier resolution and ambient tenant assignment with tier-2 enforcement
    /// silently absent. <see cref="IProblemDetailsCreator"/> and its dependencies are registered for the
    /// same reason: every rejection path resolves it from request services.
    /// </remarks>
    internal static IServiceCollection AddTenantCatalogResolution(this IServiceCollection services)
    {
        // Every rejection path of this middleware (unknown/disabled/invalid outcomes, the claim
        // mismatch, and TenantResolutionMiddleware's claim-vs-feature fast path) resolves
        // IProblemDetailsCreator from request services. That must not depend on the host also calling
        // AddHeadlessProblemDetails(), or a catalog host turns every rejection into a runtime 500 while
        // startup validation stays green. TryAdd keeps AddHeadlessProblemDetails() and consumer
        // replacements authoritative; ProblemDetailsCreator's own dependencies are registered the same
        // way so the write path is resolvable in a host that registers nothing else.
        services.TryAddSingleton<IProblemDetailsCreator, ProblemDetailsCreator>();
        services.TryAddSingleton<IErrorDescriptionLocalizer>(NullErrorDescriptionLocalizer.Instance);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();

        // TenantIdentifierIntegrityHandler needs a fallback route to the request when authorization does
        // not pass the HttpContext as the resource (the AppContext switch
        // Microsoft.AspNetCore.Authorization.SuppressUseHttpContextAsAuthorizationResource passes the
        // Endpoint instead).
        services.AddHttpContextAccessor();

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAuthorizationHandler, TenantIdentifierIntegrityHandler>()
        );

        // A source can select the tenant from outside the URL (a header, a cookie), which output caching never keys
        // on, so the resolved tenant joins every output-cache key. Inert unless the host calls AddOutputCache().
        services.TryAddSingleton<TenantOutputCachePolicy>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConfigureOptions<OutputCacheOptions>, TenantOutputCacheOptionsSetup>()
        );

        return services;
    }

    /// <summary>
    /// Adds <c>TenantCatalogResolutionMiddleware</c> to the pipeline. It consults registered
    /// <c>ITenantIdentifierSource</c>s in registration order and resolves the first found
    /// identifier through the tenant catalog, setting <see cref="Headless.MultiTenancy.ICurrentTenant"/>
    /// on a match or short-circuiting with a fail-closed ProblemDetails response. Endpoints decorated
    /// with <see cref="SkipTenantResolutionAttribute"/> are bypassed entirely.
    /// </summary>
    /// <param name="application">The application builder.</param>
    /// <returns>The same application builder.</returns>
    /// <remarks>
    /// Place this after <c>UseRouting()</c> and before <c>UseAuthentication()</c> — separate from
    /// <see cref="UseTenantResolution"/>'s post-authentication claim placement. A one-time
    /// process-level warning is emitted when the middleware observes a request with no resolved
    /// endpoint (likely ordering misconfiguration). Prefer
    /// <see cref="SetupApiTenancy.UseHeadlessTenantCatalogResolution"/> when catalog resolution was
    /// configured through the tenancy builder — it guards against double-registration, no-ops for
    /// accessor-only hosts, and records the posture runtime marker validated at startup.
    /// </remarks>
    internal static IApplicationBuilder UseTenantCatalogResolution(this IApplicationBuilder application)
    {
        return application.UseMiddleware<TenantCatalogResolutionMiddleware>();
    }
}

/// <summary>
/// Allows higher-level packages (e.g. <c>Headless.Api.ServiceDefaults</c>) to receive a callback when
/// <see cref="SetupMiddlewares.UseStatusCodesRewriter"/> is wired into the pipeline, without creating a
/// circular package dependency.
/// </summary>
/// <remarks>Framework coordination interface — not intended for direct consumer use.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IStatusCodesRewriterCalledNotifier
{
    /// <summary>Called immediately when <see cref="SetupMiddlewares.UseStatusCodesRewriter"/> is added to the pipeline.</summary>
    void OnCalled();
}
