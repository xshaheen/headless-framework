// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

internal static class DashboardForwardingSetup
{
    // Registered whether or not forwarding is on, so the options alone turn it on; every part is inert without a key
    // or a policy, and without a discovery provider.
    internal static void AddForwarding(IServiceCollection services)
    {
        services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, ForwardingAuthenticationHandler>(
                ForwardingProtocol.Scheme,
                static _ => { }
            );
        services
            .AddAuthorizationBuilder()
            .AddPolicy(
                ForwardingProtocol.Scheme,
                static policy =>
                    policy.AddAuthenticationSchemes(ForwardingProtocol.Scheme).RequireAssertion(_AdmitsPeerCall)
            );

        services.TryAddTransient<SigningForwardingHandler>();
        services
            .AddHttpClient(ForwardingProtocol.ClientName)
            .ConfigureHttpClient(
                static (provider, client) =>
                    client.MaxResponseContentBufferSize = provider
                        .GetRequiredService<IOptions<HeadlessDashboardOptions>>()
                        .Value.Forwarding.MaxResponseBytes
            )
            // A redirect would carry the signed call and the operator's name to whatever host the peer names, so the client
            // never follows one; the forwarding client reads a 3xx as a peer that did not answer.
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler { AllowAutoRedirect = false })
            .AddHttpMessageHandler<SigningForwardingHandler>();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(provider => new ForwardingNonceCache(provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(provider => new PeerDirectory(
            provider,
            provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<PeerDirectory>>()
        ));
        services.TryAddSingleton(provider => new ForwardingClient(
            provider.GetRequiredService<IHttpClientFactory>(),
            provider.GetRequiredService<PeerDirectory>(),
            provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>(),
            provider.GetRequiredService<ILogger<ForwardingClient>>()
        ));
        services.TryAddSingleton<PeerOperationScopeProtector>();
        services.AddStartupValidator<ForwardingStartupValidator>();
    }

    // The forwarding scheme admitted the node; a write also needs the operate access and a named operator, so the
    // ledger can say who ran it.
    private static bool _AdmitsPeerCall(AuthorizationHandlerContext context)
    {
        var user = context.User;

        if (!DashboardForwarding.IsForwarded(user))
        {
            return false;
        }

        var http = context.Resource as HttpContext;
        var method = http?.Request.Method ?? string.Empty;

        // A search is a POST only so its text stays out of the URL; it reads, as a GET does.
        if (
            HttpMethods.IsGet(method)
            || HttpMethods.IsHead(method)
            || http?.GetEndpoint()?.Metadata.GetMetadata<DashboardReadEndpoint>() is not null
        )
        {
            return true;
        }

        return !DashboardForwarding.IsViewOnly(user) && !string.IsNullOrEmpty(user.FindFirst(ClaimTypes.Name)?.Value);
    }
}

/// <summary>
/// Endpoint metadata marking a non-GET endpoint (such as a POST search) as a read, so the shell's peer-call
/// authorization policy admits view-only forwarded calls to it.
/// </summary>
internal sealed class DashboardReadEndpoint
{
    private DashboardReadEndpoint() { }

    public static DashboardReadEndpoint Instance { get; } = new();
}

/// <summary>Helpers for inspecting a forwarded peer call's principal.</summary>
internal static class DashboardForwarding
{
    /// <summary>Returns whether <paramref name="user"/> was admitted by the dashboard forwarding scheme.</summary>
    public static bool IsForwarded(ClaimsPrincipal? user) =>
        user?.HasClaim(static claim =>
            string.Equals(claim.Type, ForwardingProtocol.AdmittedClaim, StringComparison.Ordinal)
        ) == true;

    /// <summary>Returns whether <paramref name="user"/> is a forwarded call capped at view access.</summary>
    public static bool IsViewOnly(ClaimsPrincipal? user) =>
        IsForwarded(user)
        && !user!.HasClaim(static claim =>
            string.Equals(claim.Type, ForwardingProtocol.AccessClaim, StringComparison.Ordinal)
            && string.Equals(claim.Value, ForwardingProtocol.AccessOperate, StringComparison.Ordinal)
        );

    /// <summary>
    /// Returns whether <paramref name="user"/> is a forwarded call whose serving node decided the operator may read
    /// the module's payloads.
    /// </summary>
    public static bool MayReadPayload(ClaimsPrincipal? user) =>
        IsForwarded(user)
        && user!.HasClaim(static claim =>
            string.Equals(claim.Type, ForwardingProtocol.PayloadClaim, StringComparison.Ordinal)
            && string.Equals(claim.Value, ForwardingProtocol.PayloadAllowed, StringComparison.Ordinal)
        );
}
