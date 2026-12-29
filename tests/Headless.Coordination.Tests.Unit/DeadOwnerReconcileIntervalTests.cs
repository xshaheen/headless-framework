// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class DeadOwnerReconcileIntervalTests : TestBase
{
    private const string _Category = "Headless.Coordination.DeadOwnerReconcileInterval";

    private static readonly CoordinationOptions _DefaultCoordination = new();

    [Fact]
    public void should_default_to_half_the_dead_retention_window_without_a_warning()
    {
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger(_Category);

        var interval = DeadOwnerReconcileInterval.Resolve(configured: null, _DefaultCoordination, logger);

        interval.Should().Be(TimeSpan.FromSeconds(15));
        logs.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(10)]
    [InlineData(15)]
    public void should_keep_a_configured_interval_at_or_below_the_ceiling(int seconds)
    {
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger(_Category);

        var interval = DeadOwnerReconcileInterval.Resolve(TimeSpan.FromSeconds(seconds), _DefaultCoordination, logger);

        interval.Should().Be(TimeSpan.FromSeconds(seconds));
        logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public void should_clamp_a_configured_interval_above_the_ceiling_and_warn_once()
    {
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger(_Category);

        var interval = DeadOwnerReconcileInterval.Resolve(TimeSpan.FromMinutes(1), _DefaultCoordination, logger);

        interval.Should().Be(TimeSpan.FromSeconds(15));
        var entry = logs.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.EventId.Id.Should().Be(14);
        entry.Message.Should().Contain("00:01:00").And.Contain("00:00:15").And.Contain("00:00:30");
    }

    [Fact]
    public void should_clamp_through_the_public_overload_without_a_logger()
    {
        // A feature that runs its own sweep on the bridge's cadence resolves the same value without logging the clamp
        // a second time.
        var interval = DeadOwnerReconcileInterval.Resolve(TimeSpan.FromMinutes(1), _DefaultCoordination);

        interval.Should().Be(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void should_keep_a_configured_interval_when_coordination_is_absent()
    {
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger(_Category);

        var interval = DeadOwnerReconcileInterval.Resolve(TimeSpan.FromMinutes(1), coordination: null, logger);

        interval.Should().Be(TimeSpan.FromMinutes(1));
        logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public void should_default_to_half_the_stock_retention_window_when_coordination_is_absent()
    {
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger(_Category);

        var interval = DeadOwnerReconcileInterval.Resolve(configured: null, coordination: null, logger);

        interval.Should().Be(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void should_keep_a_configured_interval_when_the_retention_window_is_not_positive()
    {
        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger(_Category);

        var interval = DeadOwnerReconcileInterval.Resolve(
            TimeSpan.FromMinutes(1),
            new CoordinationOptions { DeadRetentionWindow = TimeSpan.Zero },
            logger
        );

        interval.Should().Be(TimeSpan.FromMinutes(1));
        logs.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_non_positive_configured_interval(int seconds)
    {
        var action = () => DeadOwnerReconcileInterval.Resolve(TimeSpan.FromSeconds(seconds), _DefaultCoordination);

        action.Should().Throw<ArgumentOutOfRangeException>().And.ParamName.Should().Be("configured");
    }
}
