// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;

namespace Tests;

public sealed class MediumMessageTests : TestBase
{
    [Theory]
    [InlineData(null)]
    [InlineData("order-42")]
    public async Task should_preserve_routing_affinity_through_durable_and_transport_serialization(string? key)
    {
        var serializer = new Headless.Messaging.JsonUtf8Serializer(
            Microsoft.Extensions.Options.Options.Create(new Headless.Messaging.MessagingOptions())
        );
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (key is not null)
        {
            headers[Headers.RoutingAffinityKey] = key;
        }

        var message = new Message(headers, new { Value = "payload" });
        var content = serializer.Serialize(message);
        var durable = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = serializer.Deserialize(content)!,
            Content = content,
            Lane = MessageLane.Queue,
        };
        var transport = await serializer.SerializeToTransportMessageAsync(durable.Origin, AbortToken);

        durable.RoutingAffinityKey.Should().Be(key);
        transport.RoutingAffinityKey.Should().Be(key);
        transport.Headers.ContainsKey(Headers.RoutingAffinityKey).Should().Be(key is not null);
    }

    [Fact]
    public void should_leave_a_failed_attempts_headers_unchanged_when_recording_its_failure()
    {
        // given: the context of an attempt that is still being read when its failure is recorded
        var row = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["tenant"] = "a" },
                "payload"
            ),
            Content = "{}",
            Lane = MessageLane.Queue,
        };
        var attempt = MessageHeader.View(row.Origin.Headers);

        // when
        row.RecordReceiveFailure(new TimeoutException());

        // then
        attempt.Should().Equal(new Dictionary<string, string?>(StringComparer.Ordinal) { ["tenant"] = "a" });
        row.Origin.Headers.Should()
            .Equal(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["tenant"] = "a",
                    [Headers.Exception] = nameof(TimeoutException),
                }
            );
        row.Origin.Value.Should().Be("payload");
        row.HasUnpersistedOriginChanges.Should().BeTrue();
    }

    [Fact]
    public void should_share_ordinal_headers_and_refuse_a_write_through_the_view()
    {
        // given: one dictionary built with the ordinal comparer and one with the default, which compares the same way
        var ordinal = new Dictionary<string, string?>(StringComparer.Ordinal) { ["key"] = "before" };
        Dictionary<string, string?> byDefault = new() { ["key"] = "before" };
        IDictionary<string, string?>[] views = [MessageHeader.View(ordinal), MessageHeader.View(byDefault)];

        // when
        ordinal["key"] = "after";
        byDefault["key"] = "after";

        // then
        foreach (var view in views)
        {
            view["key"].Should().Be("after");
            view.Invoking(x => x["key"] = "changed").Should().Throw<NotSupportedException>();
        }
    }

    [Fact]
    public void should_look_headers_up_ordinally_when_their_dictionary_does_not()
    {
        // given
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["Key"] = "value" };

        // when
        var view = MessageHeader.View(headers);

        // then
        view.Should().ContainKey("Key").And.NotContainKey("key");
    }
}
