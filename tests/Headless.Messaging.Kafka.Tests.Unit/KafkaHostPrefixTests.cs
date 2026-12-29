// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class KafkaHostPrefixTests : TestBase
{
    [Fact]
    public void should_keep_topics_and_groups_unchanged_without_a_prefix()
    {
        KafkaPhysicalAddress.Topic("", "orders.created").Should().Be("orders.created");
        KafkaPhysicalAddress.GroupId("", "orders.created").Should().Be("orders.created");
    }

    [Fact]
    public void should_put_the_prefix_in_front_of_topics_and_groups()
    {
        KafkaPhysicalAddress.Topic("wt1", "orders.created").Should().Be("wt1.orders.created");
        KafkaPhysicalAddress.GroupId("wt1", "orders.created").Should().Be("wt1.orders.created");
    }

    [Fact]
    public void should_hash_a_prefixed_topic_past_the_kafka_limit_the_same_way_on_every_host()
    {
        var name = new string('o', 250);

        var topic = KafkaPhysicalAddress.Topic("wt1", name);

        topic.Should().HaveLength(249);
        topic.Should().StartWith("wt1.ooo");
        KafkaPhysicalAddress.Topic("wt1", name).Should().Be(topic);
        KafkaPhysicalAddress.Topic("", name).Should().Be(name);
    }

    [Fact]
    public async Task should_apply_the_host_prefix_to_the_transport_options()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureHeadlessPrefix("wt1");

        // when
        services.AddHeadlessMessaging(setup => setup.UseKafka("localhost:9092"));
        await using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<IOptions<KafkaMessagingOptions>>().Value.HostPrefix.Should().Be("wt1");
        provider.GetRequiredService<IKafkaProducerProvider>().HostPrefix.Should().Be("wt1");
    }
}
