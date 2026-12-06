// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Testcontainers.Redis;
using Xunit;

namespace Tests.Testcontainers;

public sealed class HeadlessRedisFixtureTests : TestBase
{
    [Fact]
    public async Task should_assign_a_unique_valid_key_prefix_per_fixture_instance()
    {
        await using var first = new HeadlessRedisFixture();
        await using var second = new HeadlessRedisFixture();

        first.KeyPrefix.Should().MatchRegex("^t-[0-9a-f]{10}$");
        second.KeyPrefix.Should().MatchRegex("^t-[0-9a-f]{10}$");
        first.KeyPrefix.Should().NotBe(second.KeyPrefix);
    }

    [Fact]
    public async Task should_throw_when_reading_container_before_initialization()
    {
        await using var fixture = new HeadlessRedisFixture();

        var act = () => fixture.Container;

        act.Should().Throw<InvalidOperationException>().WithMessage("*not been initialized*");
    }

    [Fact]
    public async Task should_refuse_shared_fixture_that_also_overrides_configure()
    {
        await using var fixture = new InvalidSharedAndConfiguredFixture();

        var act = async () => await ((IAsyncLifetime)fixture).InitializeAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Configure*ShareContainer*");
    }

    private sealed class InvalidSharedAndConfiguredFixture : HeadlessRedisFixture
    {
        protected override bool ShareContainer => true;

        protected override RedisBuilder Configure() => base.Configure().WithCommand("--appendonly", "no");
    }
}
