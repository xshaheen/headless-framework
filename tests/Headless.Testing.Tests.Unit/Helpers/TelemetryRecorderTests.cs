// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Helpers;

public sealed class TelemetryRecorderTests : TestBase
{
    [Fact]
    public void should_reject_a_blank_source_name()
    {
        var act = () => new TelemetryRecorder(" ");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_a_blank_instrument_name_in_of()
    {
        using var recorder = new TelemetryRecorder("Headless.Testing.RecorderTests");

        var act = () => recorder.Of(" ");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_record_the_stopped_activities_of_the_named_source_only()
    {
        using var recorder = new TelemetryRecorder("Headless.Testing.RecorderTests");
        using var source = new ActivitySource("Headless.Testing.RecorderTests");
        using var foreign = new ActivitySource("Headless.Testing.RecorderTests.Foreign");

        using (source.StartActivity("mine"))
        {
            using var ignored = foreign.StartActivity("not mine");
        }

        recorder.Activities.Should().ContainSingle().Which.OperationName.Should().Be("mine");
    }

    [Fact]
    public void should_not_subscribe_to_activities_when_spans_are_disabled()
    {
        using var recorder = new TelemetryRecorder("Headless.Testing.RecorderTests", spans: false);
        using var source = new ActivitySource("Headless.Testing.RecorderTests");

        using (source.StartActivity("mine"))
        {
            recorder.Activities.Should().BeEmpty();
        }
    }

    [Fact]
    public void should_record_the_measurements_of_the_named_meter_with_their_tags()
    {
        using var recorder = new TelemetryRecorder("Headless.Testing.RecorderTests");
        using var meter = new Meter("Headless.Testing.RecorderTests");
        var counter = meter.CreateCounter<long>("test.attempts", unit: "{attempt}");

        counter.Add(2, new KeyValuePair<string, object?>("test.outcome", "success"));

        var attempts = recorder.Of("test.attempts").Should().ContainSingle().Which;
        attempts.Unit.Should().Be("{attempt}");
        attempts.Value.Should().Be(2);
        attempts
            .Tags.Should()
            .Equal(new Dictionary<string, object?>(StringComparer.Ordinal) { ["test.outcome"] = "success" });
    }

    [Fact]
    public void should_not_subscribe_to_measurements_when_metrics_are_disabled()
    {
        using var recorder = new TelemetryRecorder("Headless.Testing.RecorderTests", metrics: false);
        using var meter = new Meter("Headless.Testing.RecorderTests");
        var counter = meter.CreateCounter<long>("test.attempts");

        meter.CreateObservableGauge("test.depth", () => 42);
        counter.Add(1);
        recorder.Observe();

        recorder.Measurements.Should().BeEmpty();
    }

    [Fact]
    public void should_append_current_gauge_values_only_when_observed()
    {
        const string name = "Headless.Testing.Observable";
        using var host = _CreateMetricsServices();
        using var other = _CreateMetricsServices();
        var depth = 3;
        _CreateInstrument(host, name, meter => meter.CreateObservableGauge("depth", () => depth, "{item}"));
        _CreateInstrument(other, name, meter => meter.CreateObservableGauge("depth", () => 99));
        using var recorder = TelemetryRecorder.ForMeterFactory(host.GetRequiredService<IMeterFactory>(), name);

        recorder.Measurements.Should().BeEmpty();
        recorder.Observe();
        depth = 7;
        recorder.Observe();

        recorder.Of("depth").Select(m => m.Value).Should().Equal(3, 7);
        recorder.Of("depth").Should().OnlyContain(m => m.Unit == "{item}");
        recorder.Clear();
        recorder.Observe();
        recorder.Of("depth").Should().ContainSingle().Which.Value.Should().Be(7);
    }

    [Fact]
    public void should_clear_both_signals_without_changing_snapshots_or_subscriptions()
    {
        const string name = "Headless.Testing.Phases";
        using var recorder = new TelemetryRecorder(name);
        using var source = new ActivitySource(name);
        using var meter = new Meter(name);
        var counter = meter.CreateCounter<int>("attempts");
        using (source.StartActivity("before"))
        {
            counter.Add(1);
        }

        var activities = recorder.Activities;
        var measurements = recorder.Measurements;
        recorder.Clear();
        recorder.Activities.Should().BeEmpty();
        recorder.Of("attempts").Should().BeEmpty();

        using (source.StartActivity("after"))
        {
            counter.Add(2);
        }

        activities.Should().ContainSingle().Which.OperationName.Should().Be("before");
        measurements.Should().ContainSingle().Which.Value.Should().Be(1);
        recorder.Activities.Should().ContainSingle().Which.OperationName.Should().Be("after");
        recorder.Measurements.Should().ContainSingle().Which.Value.Should().Be(2);
    }

    [Fact]
    public void should_reject_a_null_meter_factory()
    {
        var act = () => TelemetryRecorder.ForMeterFactory(null!, "Headless.Testing.RecorderTests");

        act.Should().Throw<ArgumentNullException>().WithParameterName("meterFactory");
    }

    [Fact]
    public void should_reject_a_blank_meter_name_for_a_meter_factory()
    {
        using var services = _CreateMetricsServices();

        var act = () => TelemetryRecorder.ForMeterFactory(services.GetRequiredService<IMeterFactory>(), " ");

        act.Should().Throw<ArgumentException>().WithParameterName("meterName");
    }

    [Fact]
    public void should_record_only_the_measurements_of_the_meter_its_factory_created()
    {
        // given: two hosts and a factory-less meter, all emitting the same instrument on the same meter name
        using var host = _CreateMetricsServices();
        using var otherHost = _CreateMetricsServices();
        using var recorder = TelemetryRecorder.ForMeterFactory(
            host.GetRequiredService<IMeterFactory>(),
            "Headless.Testing.ScopedRecorderTests"
        );
        var mine = _CreateRowsCounter(host, "Headless.Testing.ScopedRecorderTests");
        var otherHosts = _CreateRowsCounter(otherHost, "Headless.Testing.ScopedRecorderTests");
        using var unscopedMeter = new Meter("Headless.Testing.ScopedRecorderTests");
        var unscoped = unscopedMeter.CreateCounter<long>("test.rows", unit: "{row}");

        // when
        mine.Add(2, new KeyValuePair<string, object?>("test.storage", "mine"));
        otherHosts.Add(5, new KeyValuePair<string, object?>("test.storage", "other"));
        unscoped.Add(7, new KeyValuePair<string, object?>("test.storage", "unscoped"));

        // then
        var rows = recorder.Of("test.rows").Should().ContainSingle().Which;
        rows.Value.Should().Be(2);
        rows.Unit.Should().Be("{row}");
        rows.Tags.Should().Equal(new Dictionary<string, object?>(StringComparer.Ordinal) { ["test.storage"] = "mine" });
    }

    [Fact]
    public void should_not_record_another_meter_of_the_same_factory()
    {
        using var host = _CreateMetricsServices();
        using var recorder = TelemetryRecorder.ForMeterFactory(
            host.GetRequiredService<IMeterFactory>(),
            "Headless.Testing.ScopedRecorderTests"
        );

        _CreateRowsCounter(host, "Headless.Testing.ScopedRecorderTests.Foreign").Add(1);

        recorder.Measurements.Should().BeEmpty();
    }

    [Fact]
    public void should_not_record_spans_when_scoped_to_a_meter_factory()
    {
        using var host = _CreateMetricsServices();
        using var recorder = TelemetryRecorder.ForMeterFactory(
            host.GetRequiredService<IMeterFactory>(),
            "Headless.Testing.ScopedRecorderTests"
        );
        using var spans = new TelemetryRecorder("Headless.Testing.ScopedRecorderTests", metrics: false);
        using var source = new ActivitySource("Headless.Testing.ScopedRecorderTests");

        using (source.StartActivity("mine")) { }

        spans.Activities.Should().ContainSingle();
        recorder.Activities.Should().BeEmpty();
    }

    [Fact]
    public void should_record_float_and_decimal_measurements_of_a_scoped_meter()
    {
        using var host = _CreateMetricsServices();
        var meterFactory = host.GetRequiredService<IMeterFactory>();
        using var recorder = TelemetryRecorder.ForMeterFactory(meterFactory, "Headless.Testing.ScopedValueTypeTests");
        var duration = _CreateInstrument(host, "Headless.Testing.ScopedValueTypeTests", meter =>
            meter.CreateHistogram<float>("test.duration", unit: "s")
        );
        var amount = _CreateInstrument(host, "Headless.Testing.ScopedValueTypeTests", meter =>
            meter.CreateCounter<decimal>("test.amount", unit: "{currency}")
        );

        duration.Record(1.25f);
        amount.Add(2.5m);

        recorder.Of("test.duration").Should().ContainSingle().Which.Value.Should().Be(1.25);
        recorder.Of("test.amount").Should().ContainSingle().Which.Value.Should().Be(2.5);
    }

    [Fact]
    public void should_record_activities_started_with_a_string_parent_id()
    {
        const string name = "Headless.Testing.ParentIdTests";
        using var recorder = new TelemetryRecorder(name);
        using var source = new ActivitySource(name);

        using (var activity = source.StartActivity("with-parent-id", ActivityKind.Server, "|legacy-parent.1."))
        {
            activity.Should().NotBeNull();
        }

        recorder.Activities.Should().ContainSingle().Which.OperationName.Should().Be("with-parent-id");
    }

    [Fact]
    public void should_preserve_duplicate_tags_and_not_throw_on_null_tag_key()
    {
        const string name = "Headless.Testing.DuplicateNullTagTests";
        using var recorder = new TelemetryRecorder(name);
        using var meter = new Meter(name);
        var counter = meter.CreateCounter<long>("test.tags");

        var act = () =>
            counter.Add(
                1,
                new KeyValuePair<string, object?>("dup", "a"),
                new KeyValuePair<string, object?>("dup", "b"),
                new KeyValuePair<string, object?>(null!, "ignored-in-dict")
            );

        act.Should().NotThrow();
        var measurement = recorder.Of("test.tags").Should().ContainSingle().Which;
        measurement.RawTags.Should().HaveCount(3);
        measurement.RawTags.Should().HaveElementAt(0, new KeyValuePair<string, object?>("dup", "a"));
        measurement.RawTags.Should().HaveElementAt(1, new KeyValuePair<string, object?>("dup", "b"));
        measurement.RawTags.Should().HaveElementAt(2, new KeyValuePair<string, object?>(null!, "ignored-in-dict"));
        measurement.Tags["dup"].Should().Be("b");
    }

    private static ServiceProvider _CreateMetricsServices()
    {
        var services = new ServiceCollection();
        services.AddMetrics();

        return services.BuildServiceProvider();
    }

    private static Counter<long> _CreateRowsCounter(ServiceProvider host, string meterName)
    {
        return _CreateInstrument(host, meterName, meter => meter.CreateCounter<long>("test.rows", unit: "{row}"));
    }

    private static TInstrument _CreateInstrument<TInstrument>(
        ServiceProvider host,
        string meterName,
        Func<Meter, TInstrument> create
    )
        where TInstrument : Instrument
    {
        return create(host.GetRequiredService<IMeterFactory>().Create(meterName));
    }
}
