// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Tests.Module;

namespace Tests.Forwarding;

/// <summary>
/// Messaging nodes that forward to each other: each is a <see cref="MessagingCommandHost"/> whose forwarding client
/// reaches the other nodes through one <see cref="PeerNetwork"/>, and whose discovery lists what
/// <see cref="StaticDiscovery"/> holds.
/// </summary>
internal static class ForwardingHost
{
    /// <summary>The key every node of a test deployment shares.</summary>
    public static readonly string Key = new('k', DashboardForwardingOptions.MinimumKeyLength);

    // The test server's client resolves a relative request against this address, so a call signed here is signed for
    // the target the node receives.
    private static readonly Uri _TestServerAddress = new("http://localhost/");

    /// <summary>
    /// How long a node's forwarded read, lookup, and ping wait for a peer here. The wait is real time, and a loaded
    /// machine can take longer than the product's 3 seconds to serve an in-process peer, which reads as a peer that did
    /// not answer. No test relies on that wait running out: a test of a silent peer hangs it or fails it at once.
    /// </summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Signs <paramref name="request"/> as a node holding <paramref name="key"/> (default <see cref="Key"/>) would, at
    /// <paramref name="time"/>'s now. Call it after the hop, actor, access headers and the body are set.
    /// </summary>
    public static Task SignAsync(
        HttpRequestMessage request,
        TimeProvider time,
        CancellationToken cancellationToken,
        string? key = null,
        string? to = "node-b"
    )
    {
        if (request.RequestUri is { IsAbsoluteUri: false } relative)
        {
            request.RequestUri = new Uri(_TestServerAddress, relative);
        }

        if (to is not null && !request.Headers.Contains("X-Headless-Forwarded-To"))
        {
            request.Headers.TryAddWithoutValidation("X-Headless-Forwarded-To", Uri.EscapeDataString(to));
        }

        return ForwardingSignature.SignAsync(request, key ?? Key, time, cancellationToken);
    }

    public static Task<WebApplication> StartAsync(
        string nodeName,
        PeerNetwork network,
        StaticDiscovery discovery,
        TimeProvider time,
        RecordingOperatorLog log,
        CancellationToken cancellationToken,
        Action<DashboardForwardingOptions>? options = null,
        Action<IServiceCollection>? configure = null,
        Action<MessagingSetupBuilder>? messaging = null,
        Action<MessagingDashboardOptions>? moduleOptions = null,
        Action<HeadlessDashboardSetupBuilder>? configureDashboard = null
    )
    {
        return MessagingCommandHost.StartAsync(
            time,
            log,
            cancellationToken,
            nodeName,
            configure: services =>
            {
                services.AddSingleton<INodeDiscoveryProvider>(discovery);
                services.PostConfigure<HeadlessDashboardOptions>(dashboard =>
                {
                    dashboard.Forwarding.Key = Key;
                    dashboard.Forwarding.ReadTimeout = ReadTimeout;
                    options?.Invoke(dashboard.Forwarding);
                });

                if (moduleOptions is not null)
                {
                    services.PostConfigure(moduleOptions);
                }

                services
                    .AddHttpClient(ForwardingProtocol.ClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => network.ForCaller(nodeName));
                configure?.Invoke(services);
            },
            messaging: messaging,
            configureDashboard: configureDashboard
        );
    }

    /// <summary>A discovery entry for <paramref name="name"/> at <paramref name="address"/>.</summary>
    public static DashboardNode Entry(string name, string address, string? id = null) =>
        new()
        {
            Id = id ?? name,
            Name = name,
            Address = address,
            Port = 0,
            Tags = string.Empty,
        };
}
