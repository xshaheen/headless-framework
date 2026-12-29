// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Diagnostics;

/// <summary>
/// Pins the DI wiring in <c>Setup.cs</c> (<c>_RegisterCoreMessagingServices</c>, around the
/// <c>setup.Instrumentation.BuildEnrichers()</c> call) end-to-end: a custom
/// <see cref="IActivityTagEnricher"/> registered via <c>setup.Instrumentation.AddEnricher(...)</c> inside
/// <c>AddHeadlessMessaging</c> must reach the <see cref="MessagingTelemetry"/> singleton actually resolved
/// from the container — not just the standalone <see cref="MessagingInstrumentationOptions"/> composition
/// already covered by <c>MessagingInstrumentationTests</c>.
/// </summary>
public sealed class MessagingInstrumentationDiTests : TestBase
{
    private const string _NationalId = "29001011234567";
    private static readonly BrokerAddress _Broker = new("Test", "localhost");

    [Fact]
    public void should_share_the_versioned_messaging_meter_with_custom_transports()
    {
        using var host = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var factory = host.GetRequiredService<IMeterFactory>();
        var meter = MessagingDiagnostics.MeterFor(factory);

        meter.Scope.Should().BeSameAs(factory);
        meter.Name.Should().Be(MessagingDiagnostics.SourceName);
        meter.Version.Should().Be(MessagingDiagnostics.Meter.Version);
        MessagingDiagnostics.MeterFor(factory).Should().BeSameAs(meter);
        MessagingDiagnostics.MeterFor(factory: null).Should().BeSameAs(MessagingDiagnostics.Meter);
    }

    [Fact]
    public void should_reach_di_resolved_messaging_telemetry_when_enricher_registered_via_setup_instrumentation()
    {
        // given — the minimal valid AddHeadlessMessaging registration: no message/consumer/transport
        // config needed since we only resolve the MessagingTelemetry singleton and call it directly.
        var services = new ServiceCollection();
        services.AddLogging();
        var enricher = new StubEnricher("app.custom", "from-di");

        services.AddHeadlessMessaging(setup => setup.Instrumentation.AddEnricher(enricher));

        using var provider = services.BuildServiceProvider();
        var telemetry = provider.GetRequiredService<MessagingTelemetry>();

        using var listener = _StartActivityListener();
        var message = _CreateTransportMessage("orders.placed");

        // when
        var publish = telemetry.PublishStart(message, MessageLane.Bus, _Broker, 100);

        // then — the enricher captured at setup time reached the DI-resolved MessagingTelemetry instance.
        publish.Should().NotBeNull();
        publish!.GetTagItem("app.custom").Should().Be("from-di");
        telemetry.PublishStop(publish, message, _Broker, DateTimeOffset.FromUnixTimeMilliseconds(120), elapsedMs: 20);
    }

    [Fact]
    public void should_not_tag_when_no_custom_enricher_registered()
    {
        // given — control case: without AddEnricher, the DI-resolved MessagingTelemetry still resolves
        // (built-in enrichers only) and carries no app.custom tag.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(_ => { });

        using var provider = services.BuildServiceProvider();
        var telemetry = provider.GetRequiredService<MessagingTelemetry>();

        using var listener = _StartActivityListener();
        var message = _CreateTransportMessage("orders.placed");

        // when
        var publish = telemetry.PublishStart(message, MessageLane.Bus, _Broker, 100);

        // then
        publish.Should().NotBeNull();
        publish!.GetTagItem("app.custom").Should().BeNull();
        telemetry.PublishStop(publish, message, _Broker, DateTimeOffset.FromUnixTimeMilliseconds(120), elapsedMs: 20);
    }

    [Fact]
    public void should_record_a_consume_failure_through_the_registered_text_masker()
    {
        // given: the id is in the message and, separately, only in the exception's own ToString()
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILogTextMasker>(new ReplacingMasker());
        services.AddHeadlessMessaging(_ => { });
        using var provider = services.BuildServiceProvider();
        var telemetry = provider.GetRequiredService<MessagingTelemetry>();
        using var activity = new Activity("message.consume");
        activity.Start();

        // when
        telemetry.ConsumeError(
            activity,
            _CreateTransportMessage("orders.placed"),
            _Broker,
            new CitizenException($"no citizen {_NationalId}"),
            telemetry.Masker,
            elapsedMs: 5
        );

        // then: the event the exporter sends carries neither copy of the id
        telemetry.Masker.Should().BeOfType<ReplacingMasker>();
        var tags = activity.Events.Should().ContainSingle().Which.Tags.ToDictionary(t => t.Key, t => t.Value);
        tags["exception.message"].Should().Be("no citizen ***");
        tags["exception.stacktrace"]
            .Should()
            .BeOfType<string>()
            .Which.Should()
            .NotContain(_NationalId)
            .And.Contain("(citizen ***)");
        tags["exception.type"].Should().Be(typeof(CitizenException).FullName);
    }

    [Fact]
    public void should_record_the_raw_exception_when_no_text_masker_is_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(_ => { });
        using var provider = services.BuildServiceProvider();
        var telemetry = provider.GetRequiredService<MessagingTelemetry>();
        using var activity = new Activity("message.consume");
        activity.Start();

        // when
        telemetry.ConsumeError(
            activity,
            _CreateTransportMessage("orders.placed"),
            _Broker,
            new InvalidOperationException($"no citizen {_NationalId}"),
            telemetry.Masker,
            elapsedMs: 5
        );

        // then
        telemetry.Masker.Should().BeNull();
        activity
            .Events.Should()
            .ContainSingle()
            .Which.Tags.Should()
            .Contain(new KeyValuePair<string, object?>("exception.message", $"no citizen {_NationalId}"));
    }

    private sealed class ReplacingMasker : ILogTextMasker
    {
        public string Mask(string text) => text.Replace(_NationalId, "***", StringComparison.Ordinal);

        public Exception Mask(Exception exception) =>
            exception.Message.Contains(_NationalId, StringComparison.Ordinal)
                ? new InvalidOperationException(Mask(exception.Message))
                : exception;
    }

    private sealed class CitizenException(string message) : Exception(message)
    {
        public override string ToString() => $"{base.ToString()} (citizen {_NationalId})";
    }

    private static ActivityListener _StartActivityListener()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source =>
                string.Equals(source.Name, MessagingDiagnostics.SourceName, StringComparison.Ordinal),
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
        };

        ActivitySource.AddActivityListener(listener);

        return listener;
    }

    private static TransportMessage _CreateTransportMessage(string name)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString(),
            [Headers.MessageName] = name,
            [Headers.ConsumerIdentity] = "workers",
        };

        return new TransportMessage(headers, new byte[] { 1, 2, 3 });
    }

    private sealed class StubEnricher(string key, string value) : IActivityTagEnricher
    {
        public void Enrich(Activity activity, in MessagingEnrichmentContext context)
        {
            activity.SetTag(key, value);
        }
    }
}
