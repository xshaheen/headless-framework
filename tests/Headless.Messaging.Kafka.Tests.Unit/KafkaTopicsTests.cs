// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Headless.Hosting;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// The topic create that <c>resources provision</c> and a runtime subscription share: it creates a name the broker is
/// still deleting only once the delete finishes, and with a describe it returns only once the broker serves the topic.
/// </summary>
public sealed class KafkaTopicsTests : TestBase
{
    private static readonly TimeSpan _Step = TimeSpan.FromMilliseconds(50);
    private const CreateTopicsException? _Accepted = null;

    private readonly FakeTimeProvider _clock = new();
    private readonly IAdminClient _admin = Substitute.For<IAdminClient>();
    private readonly KafkaTopicOptions _topicOptions = new() { NumPartitions = 2, ReplicationFactor = 1 };
    private readonly List<string[]> _created = [];
    private int _describes;

    [Fact]
    public async Task should_create_a_name_again_once_the_broker_finishes_deleting_it()
    {
        // given — the broker still deletes "orders" on the first create and accepts the second
        _CreateAnswers(
            _Refused(("orders", _MarkedForDeletion("orders")), ("invoices", new Error(ErrorCode.NoError))),
            _Accepted
        );

        // when
        await _RunAsync(
            KafkaTopics.CreateAsync(_admin, ["invoices", "orders"], _topicOptions, null, _clock, AbortToken)
        );

        // then — the retry creates only the name the broker refused
        _created.Should().HaveCount(2);
        _created[0].Should().Equal("invoices", "orders");
        _created[1].Should().Equal("orders");
    }

    [Fact]
    public async Task should_retry_a_name_still_being_deleted_when_a_runtime_subscription_creates_it()
    {
        // given — the overload a runtime subscription calls runs its one back-off on the system clock
        _CreateAnswers(_Refused(("orders", _MarkedForDeletion("orders"))), _Accepted);

        // when
        await KafkaTopics.CreateAsync(_admin, ["orders"], _topicOptions, AbortToken);

        // then
        _created.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_treat_a_topic_that_already_exists_as_created_without_a_retry()
    {
        // given — a plain TopicAlreadyExists names a live topic, not one the broker is deleting
        _CreateAnswers(_Refused(("orders", new Error(ErrorCode.TopicAlreadyExists, "Topic 'orders' already exists."))));

        // when
        await KafkaTopics.CreateAsync(_admin, ["orders"], _topicOptions, null, _clock, AbortToken);

        // then
        _created.Should().ContainSingle();
    }

    [Fact]
    public async Task should_return_only_once_the_broker_names_a_leader_for_every_partition()
    {
        // given — the first describe finds a partition with no leader, the second finds both led
        var describe = _Describer(
            () => [_Topic("orders", leaders: [1, null])],
            () => [_Topic("orders", leaders: [1, 1])]
        );
        _CreateAnswers(_Accepted);

        // when
        await _RunAsync(KafkaTopics.CreateAsync(_admin, ["orders"], _topicOptions, describe, _clock, AbortToken));

        // then — the topic exists already, so the wait creates nothing more
        _describes.Should().Be(2);
        _created.Should().ContainSingle();
    }

    [Fact]
    public async Task should_create_a_topic_again_when_the_describe_reports_it_missing()
    {
        // given — the create is accepted, then the describe no longer finds the topic
        var describe = _Describer(
            () => [new TopicDescription { Name = "orders", Error = new Error(ErrorCode.UnknownTopicOrPart) }],
            () => [_Topic("orders", leaders: [1, 1])]
        );
        _CreateAnswers(_Accepted, _Accepted);

        // when
        await _RunAsync(KafkaTopics.CreateAsync(_admin, ["orders"], _topicOptions, describe, _clock, AbortToken));

        // then
        _created.Should().HaveCount(2);
        _created[1].Should().Equal("orders");
    }

    [Fact]
    public async Task should_fail_naming_the_topic_and_resources_provision_when_the_delete_never_finishes()
    {
        // given — a broker with delete.topic.enable=false keeps the mark for good
        _CreateAnswers(_Refused(("orders", _MarkedForDeletion("orders"))));

        // when
        var act = () => _RunAsync(KafkaTopics.CreateAsync(_admin, ["orders"], _topicOptions, null, _clock, AbortToken));

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage(
                "Kafka topic 'orders' (still being deleted) is not ready after 30 seconds. Run 'resources provision'*"
            );
    }

    [Fact]
    public async Task should_fail_naming_the_topic_when_a_partition_never_gets_a_leader()
    {
        // given
        var describe = _Describer(() => [_Topic("orders", leaders: [null])], () => [_Topic("orders", leaders: [null])]);
        _CreateAnswers(_Accepted);

        // when
        var act = () =>
            _RunAsync(KafkaTopics.CreateAsync(_admin, ["orders"], _topicOptions, describe, _clock, AbortToken));

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("Kafka topic 'orders' (a partition has no leader yet) is not ready after 30 seconds.*");
    }

    [Fact]
    public async Task should_fail_naming_every_topic_when_the_broker_never_answers_the_create()
    {
        // given
        var unanswered = new TaskCompletionSource();
        _admin
            .CreateTopicsAsync(Arg.Any<IEnumerable<TopicSpecification>>(), Arg.Any<CreateTopicsOptions>())
            .Returns(unanswered.Task);

        // when
        var act = () =>
            _RunAsync(KafkaTopics.CreateAsync(_admin, ["invoices", "orders"], _topicOptions, null, _clock, AbortToken));

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage(
                "Kafka topic 'invoices' (no answer from the broker), 'orders' (no answer from the broker) is not ready*"
            );
    }

    [Fact]
    public async Task should_stop_waiting_when_the_caller_cancels()
    {
        // given
        _CreateAnswers(_Refused(("orders", _MarkedForDeletion("orders"))));
        using var cts = new CancellationTokenSource();
        var creating = KafkaTopics.CreateAsync(_admin, ["orders"], _topicOptions, null, _clock, cts.Token);

        // when
        await cts.CancelAsync();

        // then — the caller's cancellation propagates as cancellation, not as a provisioning failure
        await FluentActions.Awaiting(() => creating).Should().ThrowAsync<OperationCanceledException>();
    }

    // Steps the fake clock until the create finishes. Each await inside it completes at once (the admin client is a
    // substitute), so every step either runs the next attempt or reaches the ready timeout.
    private async Task _RunAsync(Task creating)
    {
        for (var elapsed = TimeSpan.Zero; !creating.IsCompleted && elapsed <= TimeSpan.FromMinutes(1); elapsed += _Step)
        {
            _clock.Advance(_Step);
            await Task.Yield();
        }

        await creating;
    }

    // Each create takes the next answer: _Accepted accepts it, an exception refuses it. The last answer repeats.
    private void _CreateAnswers(params CreateTopicsException?[] answers)
    {
        _admin
            .CreateTopicsAsync(Arg.Any<IEnumerable<TopicSpecification>>(), Arg.Any<CreateTopicsOptions>())
            .Returns(call =>
            {
                _created.Add([.. call.Arg<IEnumerable<TopicSpecification>>().Select(static s => s.Name)]);
                var answer = answers[Math.Min(_created.Count, answers.Length) - 1];

                return answer is null ? Task.CompletedTask : Task.FromException(answer);
            });
    }

    // The first describe answers with first, every later one with then.
    private KafkaTopics.Describer _Describer(Func<List<TopicDescription>> first, Func<List<TopicDescription>> then) =>
        (_, _, _) =>
        {
            _describes++;
            return Task.FromResult(_describes == 1 ? first() : then());
        };

    private static CreateTopicsException _Refused(params (string Topic, Error Error)[] results) =>
        new([.. results.Select(static r => new CreateTopicReport { Topic = r.Topic, Error = r.Error })]);

    private static Error _MarkedForDeletion(string topic) =>
        new(ErrorCode.TopicAlreadyExists, $"Topic '{topic}' is marked for deletion.");

    private static TopicDescription _Topic(string name, int?[] leaders) =>
        new()
        {
            Name = name,
            Error = new Error(ErrorCode.NoError),
            Partitions =
            [
                .. leaders.Select(
                    (leader, partition) =>
                        new TopicPartitionInfo
                        {
                            Partition = partition,
                            Leader = leader is { } id
                                ? new Node
                                {
                                    Id = id,
                                    Host = "broker",
                                    Port = 9092,
                                }
                                : null,
                        }
                ),
            ],
        };
}
