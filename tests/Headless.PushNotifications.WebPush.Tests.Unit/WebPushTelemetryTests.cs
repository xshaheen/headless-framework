// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Headless.PushNotifications;
using Headless.PushNotifications.WebPush;
using Headless.PushNotifications.WebPush.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class WebPushTelemetryTests : TestBase
{
    [Fact]
    public async Task should_emit_activity_and_metrics_without_leaking_endpoint_or_keys()
    {
        var activities = new ConcurrentQueue<Activity>();
        var sendMeasurements = new ConcurrentQueue<(long Value, Dictionary<string, object?> Tags)>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, WebPushDiagnostics.SourceName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(activityListener);

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, WebPushDiagnostics.SourceName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) =>
            {
                if (string.Equals(instrument.Name, WebPushMetrics.SendsName, StringComparison.Ordinal))
                {
                    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var tag in tags)
                    {
                        dict[tag.Key] = tag.Value;
                    }

                    sendMeasurements.Enqueue((value, dict));
                }
            }
        );
        meterListener.Start();

        var vapidKeys = WebPushTestRig.CreateVapidKeyPair();
        using var subscription = WebPushTestRig.CreateSubscription(
            "https://telemetry-host.example.test/secret-sub-path"
        );
        var handler = new FakeWebPushHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Created));

        await using var provider = WebPushTestRig.CreateServiceProvider(handler, vapidKeys, configureOptions: o =>
            o.DefaultUrgency = WebPushUrgency.VeryLow
        );
        var service = provider.GetRequiredService<IPushNotificationService>();

        using var parentActivity = new Activity("test.webpush.telemetry").Start();

        var response = await service.SendToDeviceAsync(
            subscription.Json,
            new PushNotificationRequest { Title = "Telemetry", Body = "Check" },
            AbortToken
        );

        response.IsSucceeded().Should().BeTrue();

        var activity = activities
            .Should()
            .ContainSingle(a => a.DisplayName == "webpush.send" && a.TraceId == parentActivity.TraceId)
            .Subject;
        activity.GetTagItem(WebPushTags.Outcome).Should().Be("succeeded");
        activity.GetTagItem(WebPushTags.Urgency).Should().Be("very-low");
        activity.GetTagItem(WebPushTags.StatusCode).Should().Be(201);

        foreach (var (_, tagValue) in activity.TagObjects)
        {
            var text = tagValue?.ToString() ?? string.Empty;
            text.Should().NotContain("telemetry-host.example.test");
            text.Should().NotContain("secret-sub-path");
            text.Should().NotContain(subscription.P256dh);
            text.Should().NotContain(vapidKeys.PrivateKey);
        }

        sendMeasurements
            .Should()
            .Contain(m =>
                m.Value == 1
                && Equals(m.Tags[WebPushTags.Outcome], "succeeded")
                && Equals(m.Tags[WebPushTags.Urgency], "very-low")
                && Equals(m.Tags[WebPushTags.StatusCode], 201)
            );
    }

    [Fact]
    public async Task should_suppress_native_http_activities_metrics_cookies_redirects_and_implicit_proxy_on_production_handler()
    {
        var httpActivities = new ConcurrentQueue<Activity>();
        var httpMetricTags = new ConcurrentQueue<string>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, "System.Net.Http", StringComparison.Ordinal)
                || string.Equals(source.Name, "Experimental.System.Net.Http", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = httpActivities.Enqueue,
        };
        ActivitySource.AddActivityListener(activityListener);

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, "System.Net.Http", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<double>(
            (_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    httpMetricTags.Enqueue($"{tag.Key}={tag.Value}");
                }
            }
        );
        meterListener.SetMeasurementEventCallback<long>(
            (_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    httpMetricTags.Enqueue($"{tag.Key}={tag.Value}");
                }
            }
        );
        meterListener.Start();

        var keys = WebPushTestRig.CreateVapidKeyPair();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessPushNotifications(setup =>
            setup.UseWebPush(o =>
            {
                o.Subject = "mailto:ops@example.com";
                o.PublicKey = keys.PublicKey;
                o.PrivateKey = keys.PrivateKey;
            })
        );
        await using var provider = services.BuildServiceProvider();

        using var handler = SetupWebPushNotifications.CreatePrimaryHandler(provider, name: null);
        handler.AllowAutoRedirect.Should().BeFalse();
        handler.UseCookies.Should().BeFalse();
        handler.UseProxy.Should().BeFalse();
        handler.ActivityHeadersPropagator.Should().BeNull();
        handler.ConnectCallback.Should().NotBeNull();

        // Intercept the socket dial so we exercise the real SocketsHttpHandler pipeline offline without any network call.
        handler.ConnectCallback = static (_, _) =>
            ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused));

        using var client = new HttpClient(handler, disposeHandler: false);
        using var parentActivity = new Activity("test.webpush.native-http").Start();

        var act = async () =>
            await client.PostAsync(
                new Uri("https://no-leak-native-http.example.test/secret-sub/xyz987"),
                new ByteArrayContent([1, 2, 3]),
                AbortToken
            );

        await act.Should().ThrowAsync<HttpRequestException>();

        httpActivities.Should().NotContain(a => a.TraceId == parentActivity.TraceId);
        httpMetricTags
            .Should()
            .NotContain(tag => tag.Contains("no-leak-native-http.example.test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_enable_proxy_on_production_handler_when_proxy_option_is_configured()
    {
        var keys = WebPushTestRig.CreateVapidKeyPair();
        var proxy = new WebProxy("http://proxy.example.internal:8080");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessPushNotifications(setup =>
            setup.UseWebPush(o =>
            {
                o.Subject = "mailto:ops@example.com";
                o.PublicKey = keys.PublicKey;
                o.PrivateKey = keys.PrivateKey;
                o.Proxy = proxy;
            })
        );
        await using var provider = services.BuildServiceProvider();

        using var handler = SetupWebPushNotifications.CreatePrimaryHandler(provider, name: null);
        handler.UseProxy.Should().BeTrue();
        handler.Proxy.Should().BeSameAs(proxy);
        handler.ConnectCallback.Should().BeNull();
    }

    [Fact]
    public async Task should_reuse_a_single_suppressed_meter_across_primary_handler_rotations()
    {
        var publishedSuppressedInstruments = new ConcurrentQueue<string>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, _) =>
        {
            if (
                string.Equals(
                    instrument.Meter.Name,
                    "Headless.PushNotifications.WebPush.SuppressedHttp",
                    StringComparison.Ordinal
                )
            )
            {
                publishedSuppressedInstruments.Enqueue(instrument.Name);
            }
        };
        meterListener.Start();

        var keys = WebPushTestRig.CreateVapidKeyPair();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessPushNotifications(setup =>
            setup.UseWebPush(o =>
            {
                o.Subject = "mailto:ops@example.com";
                o.PublicKey = keys.PublicKey;
                o.PrivateKey = keys.PrivateKey;
            })
        );
        await using var provider = services.BuildServiceProvider();

        using var firstHandler = SetupWebPushNotifications.CreatePrimaryHandler(provider, name: null);
        using var secondHandler = SetupWebPushNotifications.CreatePrimaryHandler(provider, name: null);

        firstHandler.MeterFactory.Should().NotBeNull();
        secondHandler.MeterFactory.Should().BeSameAs(firstHandler.MeterFactory);

        var firstMeter = firstHandler.MeterFactory!.Create(new MeterOptions("System.Net.Http"));
        var secondMeter = secondHandler.MeterFactory!.Create(new MeterOptions("System.Net.Http"));

        secondMeter.Should().BeSameAs(firstMeter);

        // Exercise both handlers offline so SocketsHttpHandler initializes its metrics against the factory.
        foreach (var handler in new[] { firstHandler, secondHandler })
        {
            handler.ConnectCallback = static (_, _) =>
                ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused));
            using var client = new HttpClient(handler, disposeHandler: false);
            var act = async () =>
                await client.PostAsync(
                    new Uri("https://rotation-check.example.test/sub/abc"),
                    new ByteArrayContent([1, 2, 3]),
                    AbortToken
                );
            await act.Should().ThrowAsync<HttpRequestException>();
        }

        publishedSuppressedInstruments.Should().BeEmpty();
    }
}
