// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.PushNotifications;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class WebPushConformanceTests : PushNotificationServiceConformanceTests
{
    private readonly List<ServiceProvider> _providers = [];
    private readonly List<WebPushTestRig.TestSubscription> _subscriptions = [];
    private readonly Dictionary<string, string> _identifiers = new(StringComparer.Ordinal);

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        await base.DisposeAsyncCore();
    }

    protected override string CreateClientIdentifier(string name)
    {
        if (!_identifiers.TryGetValue(name, out var json))
        {
            var subscription = WebPushTestRig.CreateSubscription($"https://push.example.test/devices/{name}");
            _subscriptions.Add(subscription);
            json = subscription.Json;
            _identifiers[name] = json;
        }

        return json;
    }

    protected override IPushNotificationService CreateAcceptingService()
    {
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));
        var provider = WebPushTestRig.CreateServiceProvider(handler);
        _providers.Add(provider);

        return provider.GetRequiredService<IPushNotificationService>();
    }

    protected override IPushNotificationService CreateServiceReportingUnregistered(string unregisteredClientIdentifier)
    {
        var unregisteredUri = new Uri(
            System
                .Text.Json.JsonDocument.Parse(unregisteredClientIdentifier)
                .RootElement.GetProperty("endpoint")
                .GetString()!
        );

        var handler = new FakeWebPushHttpHandler(req =>
            req.RequestUri == unregisteredUri
                ? new HttpResponseMessage(HttpStatusCode.Gone)
                : new HttpResponseMessage(HttpStatusCode.Created)
        );

        var provider = WebPushTestRig.CreateServiceProvider(handler);
        _providers.Add(provider);

        return provider.GetRequiredService<IPushNotificationService>();
    }
}
