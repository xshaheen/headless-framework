// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryCacheConformanceTests : CacheConformanceTestsBase
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly TimerSignalingTimeProvider _clock;

    public InMemoryCacheConformanceTests()
    {
        _clock = new TimerSignalingTimeProvider(_timeProvider);
    }

    protected override ICache CreateCache(string keyPrefix)
    {
        return new InMemoryCache(_clock, new InMemoryCacheOptions());
    }

    protected override Task WatchForTimer(TimeSpan dueTime)
    {
        return _clock.WatchForTimer(dueTime);
    }

    protected override ValueTask AdvancePastExpirationAsync(TimeSpan expiration)
    {
        _timeProvider.Advance(expiration + TimeSpan.FromMilliseconds(50));
        return ValueTask.CompletedTask;
    }

    protected override ValueTask AdvanceAsync(TimeSpan duration)
    {
        _timeProvider.Advance(duration);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public override Task should_report_no_expiration_when_upsert_duration_is_max_value()
    {
        return base.should_report_no_expiration_when_upsert_duration_is_max_value();
    }

    [Fact]
    public override Task should_report_no_expiration_when_set_entry_stamps_are_max_value()
    {
        return base.should_report_no_expiration_when_set_entry_stamps_are_max_value();
    }
}
