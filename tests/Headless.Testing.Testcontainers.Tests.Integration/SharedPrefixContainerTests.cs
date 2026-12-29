// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Testcontainers.Redis;
using Xunit;

namespace Tests;

public sealed class SharedPrefixContainerTests : TestBase
{
    [Fact]
    public async Task should_share_one_redis_container_across_opt_in_fixtures_refuse_flush_and_keep_running_on_dispose()
    {
        if (!SharedTestContainers.IsEnabled)
        {
            return;
        }

        var expectedName = SharedTestContainers.ContainerName("redis", TestImages.Redis, string.Empty);

        var first = new SharedRedisFixture();
        var second = new SharedRedisFixture();

        await ((IAsyncLifetime)first).InitializeAsync();
        await ((IAsyncLifetime)second).InitializeAsync();

        first.Container.Name.TrimStart('/').Should().Be(expectedName);
        second.Container.Name.TrimStart('/').Should().Be(expectedName);
        first.KeyPrefix.Should().NotBe(second.KeyPrefix);

        // FlushAllAsync is refused on shared containers so one run cannot wipe another run's keys.
        var flush = () => first.FlushAllAsync(AbortToken);
        await flush.Should().ThrowAsync<InvalidOperationException>().WithMessage("*shared Redis container*KeyPrefix*");

        // Disposing the first fixture must leave the shared container running for the second.
        await first.DisposeAsync();
        var ping = await second.Container.ExecAsync(["redis-cli", "PING"], AbortToken);
        ping.Stdout.Trim().Should().Be("PONG");

        await second.DisposeAsync();
    }

    [Fact]
    public async Task should_allow_flush_all_on_default_private_redis_fixture()
    {
        await using var fixture = new HeadlessRedisFixture();
        await ((IAsyncLifetime)fixture).InitializeAsync();

        await fixture.Container.ExecAsync(["redis-cli", "SET", "k", "v"], AbortToken);
        await fixture.FlushAllAsync(AbortToken);

        var get = await fixture.Container.ExecAsync(["redis-cli", "GET", "k"], AbortToken);
        get.Stdout.Trim().Should().BeEmpty();
    }

    [Fact]
    public async Task should_throw_when_redis_flush_all_returns_an_error_reply_with_exit_code_zero()
    {
        await using var fixture = new HeadlessRedisFixture();
        await ((IAsyncLifetime)fixture).InitializeAsync();

        var setAuth = await fixture.Container.ExecAsync(
            ["redis-cli", "CONFIG", "SET", "requirepass", "secret"],
            AbortToken
        );
        setAuth.ExitCode.Should().Be(0, setAuth.Stderr);

        var act = () => fixture.FlushAllAsync(AbortToken);

        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*NOAUTH*");
    }

    [Fact]
    public async Task should_share_one_nats_jetstream_container_across_opt_in_fixtures_and_keep_running_on_dispose()
    {
        if (!SharedTestContainers.IsEnabled)
        {
            return;
        }

        var expectedName = SharedTestContainers.ContainerName("nats", TestImages.Nats, "js");

        var first = new SharedNatsJetStreamFixture();
        var second = new SharedNatsJetStreamFixture();

        await ((IAsyncLifetime)first).InitializeAsync();
        await ((IAsyncLifetime)second).InitializeAsync();

        first.Container.Name.TrimStart('/').Should().Be(expectedName);
        second.Container.Name.TrimStart('/').Should().Be(expectedName);
        first.KeyPrefix.Should().NotBe(second.KeyPrefix);

        // Disposing the first fixture leaves the shared NATS container running and verified for the second.
        await first.DisposeAsync();
        await second.PortCheck.VerifyAsync(second.Container, allowRestart: false, AbortToken);

        await second.DisposeAsync();
    }

    private sealed class SharedRedisFixture : HeadlessRedisFixture
    {
        protected override bool ShareContainer => true;
    }

    private sealed class SharedNatsJetStreamFixture : HeadlessNatsFixture
    {
        protected override bool ShareContainer => true;

        protected override bool EnableJetStream => true;
    }
}
