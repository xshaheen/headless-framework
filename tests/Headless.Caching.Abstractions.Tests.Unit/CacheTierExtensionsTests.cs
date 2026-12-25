// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using NSubstitute;

namespace Tests;

public sealed class CacheTierExtensionsTests : TestBase
{
    [Fact]
    public void should_accept_a_remote_tier()
    {
        // given
        var remote = Substitute.For<IRemoteCache>();

        // when
        var cache = remote.RequireSingleTier("The default cache", "Counters", "Options.CacheName");

        // then
        cache.Should().BeSameAs(remote);
    }

    [Fact]
    public void should_accept_an_in_memory_tier()
    {
        // given
        var memory = Substitute.For<IInMemoryCache>();

        // when
        var cache = memory.RequireSingleTier("The default cache", "Counters", "Options.CacheName");

        // then
        cache.Should().BeSameAs(memory);
    }

    [Fact]
    public void should_refuse_a_cache_that_is_neither_tier()
    {
        // given - the shape a hybrid cache has: an ICache with no tier marker
        var hybrid = Substitute.For<ICache>();

        // when
        var act = () => hybrid.RequireSingleTier("The default cache", "Counters", "Options.CacheName");

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "The default cache (*) is neither an IRemoteCache nor an IInMemoryCache. Counters need a "
                    + "single-tier cache*Set Options.CacheName to the remote (Redis) instance*"
            );
    }

    [Fact]
    public void should_report_a_typed_cache_as_remote_only_over_the_remote_tier()
    {
        // given
        var remote = Substitute.For<IRemoteCache>();
        var other = Substitute.For<ICache>();

        // then
        new Cache<string>(remote).IsRemote.Should().BeTrue();
        new ScopedCache<string>(remote, () => "scope").IsRemote.Should().BeTrue();
        new Cache<string>(other).IsRemote.Should().BeFalse();
        new ScopedCache<string>(other, () => "scope").IsRemote.Should().BeFalse();
    }
}
