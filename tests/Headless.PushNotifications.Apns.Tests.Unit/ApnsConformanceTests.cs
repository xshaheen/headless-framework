// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.PushNotifications;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Runs the cross-provider <see cref="PushNotificationServiceConformanceTests"/> contract against the APNs service
/// talking HTTP/2 to <see cref="FakeApnsServer"/>. APNs-specific behavior (headers, payload limits, status mapping,
/// retries, provider-token expiry) lives in <see cref="ApnsPushNotificationServiceTests"/>.
/// </summary>
public sealed class ApnsConformanceTests : PushNotificationServiceConformanceTests
{
    private readonly List<ServiceProvider> _providers = [];
    private FakeApnsServer _server = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _server = await FakeApnsServer.StartAsync(AbortToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        await _server.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    protected override IPushNotificationService CreateAcceptingService()
    {
        _server.Responder = static _ => FakeApnsReply.Ok;

        return _CreateService();
    }

    protected override IPushNotificationService CreateServiceReportingUnregistered(string unregisteredClientIdentifier)
    {
        _server.Responder = r =>
            string.Equals(r.DeviceToken, unregisteredClientIdentifier, StringComparison.Ordinal)
                ? new FakeApnsReply(410, "Unregistered")
                : FakeApnsReply.Ok;

        return _CreateService();
    }

    private IPushNotificationService _CreateService()
    {
        var provider = _server.CreateProvider();
        _providers.Add(provider);

        return provider.GetRequiredService<IPushNotificationService>();
    }
}
