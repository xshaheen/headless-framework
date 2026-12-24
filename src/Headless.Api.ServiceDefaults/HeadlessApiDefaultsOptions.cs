// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;

namespace Headless.Api.ServiceDefaults;

/// <summary>Options for <see cref="SetupApi.UseHeadless(WebApplication, Action{HeadlessApiDefaultsOptions}?)"/>.</summary>
/// <remarks>Each <c>Use*</c> switch drops one step of the fixed pipeline; the order itself is not configurable.</remarks>
[PublicAPI]
public sealed class HeadlessApiDefaultsOptions
{
    internal const string AppliedKey = HeadlessApiPipelineKeys.DefaultsApplied;

    /// <summary>
    /// Whether to run ASP.NET Core forwarded-headers middleware. It reads the app's
    /// <see cref="ForwardedHeadersOptions"/> from DI, so configure proxies there
    /// (<c>builder.Services.Configure&lt;ForwardedHeadersOptions&gt;(...)</c>) and do not call
    /// <c>UseForwardedHeaders()</c> a second time.
    /// </summary>
    public bool UseForwardedHeaders { get; set; } = true;

    /// <summary>
    /// Trusts forwarded headers from any proxy by clearing the known proxies and networks of the app's
    /// <see cref="ForwardedHeadersOptions"/>. Keep disabled unless the app is only reachable through trusted infrastructure.
    /// </summary>
    public bool TrustForwardedHeadersFromAnyProxy { get; set; }

    /// <summary>
    /// Optional callback applied to the app's <see cref="ForwardedHeadersOptions"/> (resolved from DI) before the
    /// forwarded-headers middleware is registered. Only invoked when <see cref="UseForwardedHeaders"/> is
    /// <see langword="true"/>.
    /// </summary>
    public Action<ForwardedHeadersOptions>? ConfigureForwardedHeaders { get; set; }

    /// <summary>Whether to run response compression middleware.</summary>
    public bool UseResponseCompression { get; set; } = true;

    /// <summary>
    /// Whether to write a problem-details body for a 400 to 599 response that has none, through
    /// <see cref="SetupMiddlewares.UseStatusCodesRewriter"/>.
    /// </summary>
    public bool UseStatusCodePages { get; set; } = true;

    /// <summary>Whether to run ASP.NET Core exception-handler middleware.</summary>
    public bool UseExceptionHandler { get; set; } = true;

    /// <summary>
    /// The error endpoint path used by ASP.NET Core's exception-handler middleware. Leave unset to use ProblemDetails directly.
    /// </summary>
    [StringSyntax("Route")]
    public string? ExceptionHandlerPath { get; set; }

    /// <summary>Whether exception-handler middleware should create a scope for errors when a path is configured.</summary>
    public bool CreateScopeForErrors { get; set; } = true;

    /// <summary>
    /// Whether to run HTTPS redirection middleware. It never runs in the Development or Test environment, where the
    /// host usually serves plain HTTP and a redirect breaks local clients and in-memory test servers.
    /// </summary>
    public bool UseHttpsRedirection { get; set; } = true;

    /// <summary>
    /// Whether to run HSTS middleware. It never runs in the Development or Test environment, so a browser does not
    /// pin HTTPS for a local host name.
    /// </summary>
    public bool UseHsts { get; set; } = true;

    /// <summary>Whether to add a no-cache header when the response did not set cache headers.</summary>
    public bool SetNoCacheWhenMissingCacheHeaders { get; set; } = true;

    /// <summary>
    /// Whether to add <c>X-Content-Type-Options: nosniff</c>, <c>Referrer-Policy: strict-origin-when-cross-origin</c>,
    /// and <c>X-Frame-Options: SAMEORIGIN</c> to every response the app writes, error responses included, in every
    /// environment. An HTTPS redirect ends the request before this step and carries none of them. A header the
    /// response already carries keeps its value. No <c>Content-Security-Policy</c> is added, because any default policy would break a
    /// dashboard or API reference page served from the same host.
    /// </summary>
    public bool UseSecurityHeaders { get; set; } = true;
}
