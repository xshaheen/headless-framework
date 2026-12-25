// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Headless.Caching;

namespace Tests;

public sealed class CacheEntryOptionsTests
{
    [Fact]
    public void should_create_options_from_timespan()
    {
        // given
        var duration = TimeSpan.FromMinutes(5);

        // when
        CacheEntryOptions options = duration;

        // then
        options.Duration.Should().Be(duration);
        options.SlidingExpiration.Should().BeNull();
        options.IsFailSafeEnabled.Should().BeFalse();
        options.FailSafeMaxDuration.Should().Be(CacheEntryOptions.DefaultFailSafeMaxDuration);
        options.FailSafeThrottleDuration.Should().Be(CacheEntryOptions.DefaultFailSafeThrottleDuration);
    }

    [Fact]
    public void should_require_a_duration_when_created_with_an_initializer()
    {
        // The compiler reads these two attributes: the first refuses an initializer that sets no Duration (CS9035), and
        // the second, on a constructor, would switch that refusal off.
        typeof(CacheEntryOptions)
            .GetProperty(nameof(CacheEntryOptions.Duration))
            .Should()
            .BeDecoratedWith<RequiredMemberAttribute>();
        typeof(CacheEntryOptions)
            .GetConstructor(Type.EmptyTypes)
            .Should()
            .NotBeNull()
            .And.NotBeDecoratedWith<SetsRequiredMembersAttribute>();
    }
}
