// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Testcontainers.Azurite;
using Testcontainers.Kafka;
using Testcontainers.LocalStack;
using Testcontainers.Nats;
using Testcontainers.Redis;
using Xunit;

namespace Tests.Testcontainers;

public sealed partial class SharedPrefixFixturesTests : TestBase
{
    [GeneratedRegex("^t-[0-9a-f]{10}$", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex PrefixRegex { get; }

    [Fact]
    public async Task should_assign_unique_valid_isolation_prefixes_across_all_prefix_isolated_fixtures()
    {
        await using var redis1 = new HeadlessRedisFixture();
        await using var redis2 = new HeadlessRedisFixture();
        await using var nats = new HeadlessNatsFixture();
        await using var azurite = new HeadlessAzuriteFixture();
        await using var localStack = new HeadlessLocalStackFixture();
        await using var kafka = new HeadlessKafkaFixture();

        string[] prefixes =
        [
            redis1.KeyPrefix,
            redis2.KeyPrefix,
            nats.KeyPrefix,
            azurite.KeyPrefix,
            localStack.KeyPrefix,
            kafka.KeyPrefix,
        ];

        prefixes.Should().OnlyContain(static p => PrefixRegex.IsMatch(p));
        prefixes.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task should_throw_when_reading_container_before_initialization()
    {
        await using var redis = new HeadlessRedisFixture();
        await using var nats = new HeadlessNatsFixture();
        await using var azurite = new HeadlessAzuriteFixture();
        await using var localStack = new HeadlessLocalStackFixture();
        await using var kafka = new HeadlessKafkaFixture();

        var redisAct = () => redis.Container;
        var natsAct = () => nats.Container;
        var azuriteAct = () => azurite.Container;
        var localStackAct = () => localStack.Container;
        var kafkaAct = () => kafka.Container;

        redisAct.Should().Throw<InvalidOperationException>().WithMessage("*not been initialized*");
        natsAct.Should().Throw<InvalidOperationException>().WithMessage("*not been initialized*");
        azuriteAct.Should().Throw<InvalidOperationException>().WithMessage("*not been initialized*");
        localStackAct.Should().Throw<InvalidOperationException>().WithMessage("*not been initialized*");
        kafkaAct.Should().Throw<InvalidOperationException>().WithMessage("*not been initialized*");
    }

    [Fact]
    public async Task should_refuse_shared_fixtures_that_also_override_configure()
    {
        await using var redis = new InvalidSharedRedisFixture();
        await using var nats = new InvalidSharedNatsFixture();
        await using var azurite = new InvalidSharedAzuriteFixture();
        await using var localStack = new InvalidSharedLocalStackFixture();
        await using var kafka = new InvalidSharedKafkaFixture();

        var redisAct = async () => await ((IAsyncLifetime)redis).InitializeAsync();
        var natsAct = async () => await ((IAsyncLifetime)nats).InitializeAsync();
        var azuriteAct = async () => await ((IAsyncLifetime)azurite).InitializeAsync();
        var localStackAct = async () => await ((IAsyncLifetime)localStack).InitializeAsync();
        var kafkaAct = async () => await ((IAsyncLifetime)kafka).InitializeAsync();

        await redisAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Configure*ShareContainer*");
        await natsAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Configure*ShareContainer*");
        await azuriteAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Configure*ShareContainer*");
        await localStackAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Configure*ShareContainer*");
        await kafkaAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Configure*ShareContainer*");
    }

    [Fact]
    public async Task should_refuse_flush_all_on_shared_opt_in_redis_fixture_even_when_sharing_is_inactive()
    {
        await using var redis = new SharedOptInRedisFixture();

        var act = () => redis.FlushAllAsync(AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ShareContainer*");
    }

    private sealed class SharedOptInRedisFixture : HeadlessRedisFixture
    {
        protected override bool ShareContainer => true;
    }

    private sealed class InvalidSharedRedisFixture : HeadlessRedisFixture
    {
        protected override bool ShareContainer => true;

        protected override RedisBuilder Configure() => base.Configure().WithCommand("--appendonly", "no");
    }

    private sealed class InvalidSharedNatsFixture : HeadlessNatsFixture
    {
        protected override bool ShareContainer => true;

        protected override NatsBuilder Configure() => base.Configure().WithLabel("test", "1");
    }

    private sealed class InvalidSharedAzuriteFixture : HeadlessAzuriteFixture
    {
        protected override bool ShareContainer => true;

        protected override AzuriteBuilder Configure() => base.Configure().WithLabel("test", "1");
    }

    private sealed class InvalidSharedLocalStackFixture : HeadlessLocalStackFixture
    {
        protected override bool ShareContainer => true;

        protected override LocalStackBuilder Configure() => base.Configure().WithLabel("test", "1");
    }

    private sealed class InvalidSharedKafkaFixture : HeadlessKafkaFixture
    {
        protected override bool ShareContainer => true;

        protected override KafkaBuilder Configure() => base.Configure().WithLabel("test", "1");
    }
}
