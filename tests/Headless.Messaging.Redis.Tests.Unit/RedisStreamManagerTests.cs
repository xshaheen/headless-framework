// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging.Redis;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// Unit tests for <see cref="RedisStreamManager"/>.
/// </summary>
public sealed class RedisStreamManagerTests : TestBase
{
    private static readonly DateTimeOffset _FixedNow = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly StreamPosition[] _NoPositions = [];
    private static readonly NameValueEntry[] _NoEntries = [];
    private static readonly NameValueEntry[] _SampleEntry = [new("headers", "{}")];

    private readonly IRedisConnectionPool _mockConnectionPool = Substitute.For<IRedisConnectionPool>();
    private readonly IConnectionMultiplexer _mockMultiplexer = Substitute.For<IConnectionMultiplexer>();
    private readonly IDatabase _mockDatabase = Substitute.For<IDatabase>();
    private readonly RedisStreamManager _sut;

    public RedisStreamManagerTests()
    {
        _mockConnectionPool.ConnectAsync(AbortToken).ReturnsForAnyArgs(Task.FromResult(_mockMultiplexer));
        _mockMultiplexer.GetDatabase().ReturnsForAnyArgs(_mockDatabase);
        _sut = _CreateSut();
    }

    [Fact]
    public async Task should_connect_and_get_database_when_publishing()
    {
        _mockDatabase
            .StreamAddAsync(default, _NoEntries, default, default)
            .ReturnsForAnyArgs(new RedisValue("1234567-0"));

        await _sut.PublishAsync("orders-stream", [new("headers", "{}"), new("body", "[]")], AbortToken);

        await _mockConnectionPool.Received(1).ConnectAsync(AbortToken);
        _mockMultiplexer.ReceivedWithAnyArgs().GetDatabase();
    }

    [Fact]
    public async Task should_end_the_publish_at_its_token_when_the_server_does_not_answer()
    {
        // given
        var answer = new TaskCompletionSource<RedisValue>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockDatabase.StreamAddAsync(default, _NoEntries, default, default).ReturnsForAnyArgs(answer.Task);
        using var publishTimeout = new CancellationTokenSource();

        // when
        var act = async () =>
        {
            var publish = _sut.PublishAsync("orders-stream", _SampleEntry, publishTimeout.Token);
            await publishTimeout.CancelAsync();

            // An answer after the cancellation ends a publish that ignores its token, which then fails the test
            // instead of hanging it.
            answer.SetResult(new RedisValue("1234567-0"));
            await publish;
        };

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_connect_and_acknowledge_message()
    {
        _mockDatabase.StreamAcknowledgeAsync(default, default, RedisValue.Null, default).ReturnsForAnyArgs(1L);

        await _sut.Ack("test-stream", "my-group", "1234567-0", AbortToken);

        await _mockConnectionPool.Received(1).ConnectAsync(AbortToken);
        await _mockDatabase.Received(1).StreamAcknowledgeAsync("test-stream", "my-group", "1234567-0");
    }

    [Fact]
    public async Task should_trim_entries_older_than_the_max_age_when_publishing()
    {
        var clock = new FakeTimeProvider(_FixedNow);
        var sut = _CreateSut(clock, options => options.StreamMaxAge = TimeSpan.FromHours(1), trimClock: clock);
        _StreamHasGroups("orders-stream", 1);
        var sent = _CaptureAddOptions();

        await sut.PublishAsync("orders-stream", _SampleEntry, AbortToken);

        var expectedMinId = _FixedNow.AddHours(-1).ToUnixTimeMilliseconds();
        sent().MinId.Should().Be((RedisValue)$"{expectedMinId}-0");
        sent().Approximate.Should().BeTrue();
        sent().MaxLength.Should().BeNull();
    }

    [Fact]
    public async Task should_not_trim_when_the_max_age_is_zero()
    {
        var sut = _CreateSut(new FakeTimeProvider(), options => options.StreamMaxAge = TimeSpan.Zero);
        _StreamHasGroups("orders-stream", 1);
        var sent = _CaptureAddOptions();

        await sut.PublishAsync("orders-stream", _SampleEntry, AbortToken);

        sent().MinId.IsNull.Should().BeTrue();
        sent().MaxLength.Should().BeNull();
    }

    [Fact]
    public async Task should_sweep_idle_consumers_on_the_first_claim_pass_and_then_once_per_claim_interval()
    {
        var timeProvider = new FakeTimeProvider();
        var sut = _CreateSut(timeProvider, options => options.IdleConsumerDeleteAfter = TimeSpan.FromMinutes(30));
        var claimMinIdleTime = TimeSpan.FromSeconds(60);
        var pollDelay = TimeSpan.FromSeconds(1);
        _mockDatabase.ScriptEvaluateAsync("", default, default, default).ReturnsForAnyArgs(RedisResult.Create(1));
        _StubAutoClaim(StreamAutoClaimResult.Null);

        await using var enumerator = sut.PollStreamsStalePendingMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                claimMinIdleTime,
                pollDelay,
                onRead: null,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        await enumerator.MoveNextAsync();
        var secondPass = enumerator.MoveNextAsync().AsTask();
        timeProvider.Advance(pollDelay);
        await secondPass.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        var sweepsBeforeInterval = _SweepCalls();
        var thirdPass = enumerator.MoveNextAsync().AsTask();
        timeProvider.Advance(claimMinIdleTime);
        await thirdPass.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        sweepsBeforeInterval.Should().Be(1);
        _SweepCalls().Should().Be(2);
        await _mockDatabase
            .Received()
            .ScriptEvaluateAsync(
                Arg.Is<string>(script => script.Contains("DELCONSUMER", StringComparison.Ordinal)),
                Arg.Is<RedisKey[]?>(keys => keys!.Single() == "orders-stream"),
                Arg.Is<RedisValue[]?>(values =>
                    values!.Length == 2
                    && values[0] == "group"
                    && values[1] == (long)TimeSpan.FromMinutes(30).TotalMilliseconds
                )
            );
    }

    [Fact]
    public async Task should_not_sweep_idle_consumers_when_disabled()
    {
        var sut = _CreateSut(new FakeTimeProvider(), options => options.IdleConsumerDeleteAfter = TimeSpan.Zero);
        _StubAutoClaim(StreamAutoClaimResult.Null);

        await using var enumerator = sut.PollStreamsStalePendingMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(1),
                onRead: null,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        await enumerator.MoveNextAsync();

        _SweepCalls().Should().Be(0);
    }

    [Fact]
    public async Task should_wait_asynchronously_between_latest_poll_iterations()
    {
        var timeProvider = new FakeTimeProvider();
        var sut = _CreateSut(timeProvider);
        var pollDelay = TimeSpan.FromMinutes(1);

        await using var enumerator = sut.PollStreamsLatestMessagesAsync(
                [],
                "group",
                "consumer",
                pollDelay,
                onRead: null,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        var firstMove = await enumerator.MoveNextAsync();
        var secondMoveTask = enumerator.MoveNextAsync().AsTask();

        firstMove.Should().BeTrue();
        secondMoveTask.IsCompleted.Should().BeFalse();

        timeProvider.Advance(pollDelay);

        (await secondMoveTask).Should().BeTrue();
    }

    [Fact]
    public async Task should_tell_the_read_observer_of_a_failed_latest_read_and_of_the_next_successful_one()
    {
        var timeProvider = new FakeTimeProvider();
        var failure = new RedisException("No connection is available");
        var connects = 0;
        _mockConnectionPool
            .ConnectAsync(AbortToken)
            .ReturnsForAnyArgs(_ =>
                Interlocked.Increment(ref connects) == 1
                    ? Task.FromException<IConnectionMultiplexer>(failure)
                    : Task.FromResult(_mockMultiplexer)
            );
        var sut = _CreateSut(timeProvider);
        var outcomes = new List<Exception?>();

        await using var enumerator = sut.PollStreamsLatestMessagesAsync(
                [],
                "group",
                "consumer",
                TimeSpan.FromMinutes(1),
                outcomes.Add,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        (await enumerator.MoveNextAsync()).Should().BeTrue();
        var secondRead = enumerator.MoveNextAsync().AsTask();
        timeProvider.Advance(TimeSpan.FromMinutes(10));
        (await secondRead).Should().BeTrue();

        outcomes.Should().Equal(failure, null);
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("pending")]
    [InlineData("stale")]
    public async Task should_report_a_failed_read_when_redis_cannot_be_reached(string mode)
    {
        var failure = _SocketClosed();
        _GivenGroupReadsFailWith(failure);
        var sut = _CreateSut(new FakeTimeProvider(), options => options.IdleConsumerDeleteAfter = TimeSpan.Zero);
        var outcomes = new List<Exception?>();

        await using var enumerator = _Poll(sut, mode, ["test-stream"], TimeSpan.FromMinutes(1), outcomes.Add)
            .GetAsyncEnumerator(AbortToken);

        (await enumerator.MoveNextAsync()).Should().BeTrue();

        // the outage counts, instead of passing as an empty successful read
        outcomes.Should().Equal(failure);
        enumerator.Current.Should().BeEmpty();
    }

    [Fact]
    public async Task should_auto_claim_stale_pending_messages_with_min_idle_time()
    {
        var claimMinIdleTime = TimeSpan.FromMinutes(5);
        _StubAutoClaim(StreamAutoClaimResult.Null);

        await using var enumerator = _sut.PollStreamsStalePendingMessagesAsync(
                ["test-stream"],
                "my-group",
                "consumer-1",
                claimMinIdleTime,
                TimeSpan.FromMinutes(1),
                onRead: null,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        (await enumerator.MoveNextAsync()).Should().BeTrue();

        await _mockDatabase
            .Received(1)
            .StreamAutoClaimAsync(
                "test-stream",
                "my-group",
                "consumer-1",
                (long)claimMinIdleTime.TotalMilliseconds,
                StreamPosition.Beginning,
                10
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_back_off_as_a_read_failure_when_the_group_read_fails(bool socketClosed)
    {
        // given - a long poll delay, so only a failure's capped backoff (at most 38s) elapses within 40s
        var timeProvider = new FakeTimeProvider();
        var sut = _CreateSut(timeProvider, options => options.WakeConsumersOnPublish = false);
        _GivenGroupReadsFailWith(
            socketClosed
                ? _SocketClosed()
                : _ServerException("NOPERM this user has no permissions to run the 'xreadgroup' command")
        );

        await using var enumerator = sut.PollStreamsLatestMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                TimeSpan.FromHours(1),
                onRead: null,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        await enumerator.MoveNextAsync();
        var secondPoll = enumerator.MoveNextAsync().AsTask();
        timeProvider.Advance(TimeSpan.FromSeconds(40));

        // a swallowed failure would report success and wait the full poll delay instead
        await secondPoll.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
    }

    [Fact]
    public async Task should_read_the_group_without_checking_or_creating_it()
    {
        var timeProvider = new FakeTimeProvider();
        var sut = _CreateSut(timeProvider, options => options.WakeConsumersOnPublish = false);
        var pollDelay = TimeSpan.FromSeconds(1);

        await using var enumerator = sut.PollStreamsLatestMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                pollDelay,
                onRead: null,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        await enumerator.MoveNextAsync();
        var secondPoll = enumerator.MoveNextAsync().AsTask();
        timeProvider.Advance(pollDelay);
        await secondPoll.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // each poll is one XREADGROUP; the group is the deployment's
        await _mockDatabase
            .ReceivedWithAnyArgs(2)
            .StreamReadGroupAsync(_NoPositions, default, default, default, false, default, default, default, default);
        await _mockDatabase.DidNotReceiveWithAnyArgs().KeyExistsAsync(default(RedisKey));
        await _mockDatabase.DidNotReceiveWithAnyArgs().StreamGroupInfoAsync(default);
        await _mockDatabase
            .DidNotReceiveWithAnyArgs()
            .StreamCreateConsumerGroupAsync(default, default, default, false, default);
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("stale")]
    public async Task should_end_the_read_naming_resources_provision_when_the_server_reports_no_group(string mode)
    {
        var sut = _CreateSut(new FakeTimeProvider(), options =>
        {
            options.WakeConsumersOnPublish = false;
            options.IdleConsumerDeleteAfter = TimeSpan.Zero;
        });
        _GivenGroupReadsFailWith(_ServerException("NOGROUP No such key 'orders-stream' or consumer group 'group'"));
        var outcomes = new List<Exception?>();

        await using var enumerator = _Poll(sut, mode, ["orders-stream"], TimeSpan.FromSeconds(1), outcomes.Add)
            .GetAsyncEnumerator(AbortToken);

        var read = async () => _ = await enumerator.MoveNextAsync();

        // the host does not create the group, and a missing resource is no outage
        (await read.Should().ThrowExactlyAsync<ResourceProvisioningException>())
            .Which.Message.Should()
            .Contain("'group'")
            .And.Contain("'orders-stream'")
            .And.Contain("resources provision");
        outcomes.Should().BeEmpty();
        await _mockDatabase
            .DidNotReceiveWithAnyArgs()
            .StreamCreateConsumerGroupAsync(default, default, default, false, default);
    }

    [Fact]
    public async Task should_create_the_group_with_its_stream_and_accept_one_that_exists()
    {
        // given a group another process created first
        _mockDatabase
            .StreamCreateConsumerGroupAsync(default, default, default, false, default)
            .ReturnsForAnyArgs(
                Task.FromException<bool>(_ServerException("BUSYGROUP Consumer Group name already exists"))
            );

        await _sut.CreateStreamWithConsumerGroupAsync("orders-stream", "group", AbortToken);

        // one XGROUP CREATE ... MKSTREAM, no existence checks first
        await _mockDatabase
            .Received(1)
            .StreamCreateConsumerGroupAsync("orders-stream", "group", StreamPosition.NewMessages, true);
        await _mockDatabase.DidNotReceiveWithAnyArgs().KeyExistsAsync(default(RedisKey));
    }

    [Fact]
    public async Task should_trim_a_stream_no_consumer_group_reads_by_the_every_instance_age()
    {
        var clock = new FakeTimeProvider(_FixedNow);
        var sut = _CreateSut(
            clock,
            options => options.EveryInstanceStreamMaxAge = TimeSpan.FromMinutes(3),
            trimClock: clock
        );
        _StreamHasGroups("cache-invalidation", 0);
        var sent = _CaptureAddOptions();

        await sut.PublishAsync("cache-invalidation", _SampleEntry, AbortToken);

        sent().MinId.Should().Be((RedisValue)$"{_FixedNow.AddMinutes(-3).ToUnixTimeMilliseconds()}-0");
        sent().Approximate.Should().BeTrue();
    }

    [Fact]
    public async Task should_trim_an_absent_stream_by_the_every_instance_age()
    {
        var clock = new FakeTimeProvider(_FixedNow);
        var sut = _CreateSut(clock, trimClock: clock);
        _mockDatabase
            .StreamGroupInfoAsync("new-stream")
            .Returns(Task.FromException<StreamGroupInfo[]>(_ServerException("ERR no such key")));
        var sent = _CaptureAddOptions();

        await sut.PublishAsync("new-stream", _SampleEntry, AbortToken);

        sent().MinId.Should().Be((RedisValue)$"{_FixedNow.AddMinutes(-5).ToUnixTimeMilliseconds()}-0");
    }

    [Fact]
    public async Task should_keep_the_stream_max_age_when_the_server_refuses_to_list_groups()
    {
        var clock = new FakeTimeProvider(_FixedNow);
        var sut = _CreateSut(clock, options => options.StreamMaxAge = TimeSpan.FromHours(1), trimClock: clock);
        _mockDatabase
            .StreamGroupInfoAsync("orders-stream")
            .Returns(
                Task.FromException<StreamGroupInfo[]>(
                    _ServerException("NOPERM this user has no permissions to run the 'xinfo' command")
                )
            );
        var sent = _CaptureAddOptions();

        await sut.PublishAsync("orders-stream", _SampleEntry, AbortToken);

        sent().MinId.Should().Be((RedisValue)$"{_FixedNow.AddHours(-1).ToUnixTimeMilliseconds()}-0");
    }

    [Theory]
    [InlineData(RedisErrorKind.Loading, "LOADING Redis is loading the dataset in memory")]
    [InlineData(RedisErrorKind.ClusterDown, "CLUSTERDOWN Hash slot not served")]
    [InlineData(RedisErrorKind.MasterDown, "MASTERDOWN Link with MASTER is down")]
    public async Task should_propagate_unreachable_server_exception_without_poisoning_group_cache(
        RedisErrorKind kind,
        string serverError
    )
    {
        var clock = new FakeTimeProvider(_FixedNow);
        var sut = _CreateSut(
            clock,
            options =>
            {
                options.EveryInstanceStreamMaxAge = TimeSpan.FromMinutes(3);
                options.StreamMaxAge = TimeSpan.FromHours(1);
            },
            trimClock: clock
        );
        var calls = 0;
        _mockDatabase
            .StreamGroupInfoAsync("cache-stream")
            .Returns(_ =>
                Interlocked.Increment(ref calls) == 1
                    ? Task.FromException<StreamGroupInfo[]>(
                        new RedisServerException(kind, CommandFlags.None, serverError)
                    )
                    : Task.FromResult(Array.Empty<StreamGroupInfo>())
            );
        var sent = _CaptureAddOptions();

        var first = () => sut.PublishAsync("cache-stream", _SampleEntry, AbortToken);
        await first.Should().ThrowAsync<RedisServerException>();

        // Once the server recovers, the stream is re-checked and keeps its every-instance retention.
        await sut.PublishAsync("cache-stream", _SampleEntry, AbortToken);

        await _mockDatabase.Received(2).StreamGroupInfoAsync("cache-stream");
        sent().MinId.Should().Be((RedisValue)$"{_FixedNow.AddMinutes(-3).ToUnixTimeMilliseconds()}-0");
    }

    [Fact]
    public async Task should_list_groups_of_a_stream_with_a_group_once()
    {
        var sut = _CreateSut(new FakeTimeProvider());
        _StreamHasGroups("orders-stream", 2);
        _CaptureAddOptions();

        await sut.PublishAsync("orders-stream", _SampleEntry, AbortToken);
        await sut.PublishAsync("orders-stream", _SampleEntry, AbortToken);
        await sut.PublishAsync("orders-stream", _SampleEntry, AbortToken);

        await _mockDatabase.Received(1).StreamGroupInfoAsync("orders-stream");
    }

    [Fact]
    public async Task should_recheck_a_stream_without_a_group_after_half_the_every_instance_age()
    {
        var timeProvider = new FakeTimeProvider(_FixedNow);
        var sut = _CreateSut(
            timeProvider,
            options =>
            {
                options.EveryInstanceStreamMaxAge = TimeSpan.FromMinutes(4);
                options.StreamMaxAge = TimeSpan.FromHours(1);
            },
            trimClock: timeProvider
        );
        _StreamHasGroups("orders-stream", 0);
        var sent = _CaptureAddOptions();

        await sut.PublishAsync("orders-stream", _SampleEntry, AbortToken);
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        await sut.PublishAsync("orders-stream", _SampleEntry, AbortToken);

        // a consumer group is created meanwhile
        _StreamHasGroups("orders-stream", 1);
        timeProvider.Advance(TimeSpan.FromMinutes(1));

        await sut.PublishAsync("orders-stream", _SampleEntry, AbortToken);

        await _mockDatabase.Received(2).StreamGroupInfoAsync("orders-stream");
        sent().MinId.Should().Be((RedisValue)$"{timeProvider.GetUtcNow().AddHours(-1).ToUnixTimeMilliseconds()}-0");
    }

    [Fact]
    public async Task should_retry_startup_pending_scan_after_a_transient_redis_error()
    {
        // given: first startup pending read fails transiently, second returns a pending entry
        var timeProvider = new FakeTimeProvider();
        var sut = _CreateSut(timeProvider);
        var entry = new StreamEntry("1-0", [new NameValueEntry("headers", "{}")]);
        var call = 0;
        _mockDatabase
            .StreamReadGroupAsync(_NoPositions, default, default, default, false, default, default, default, default)
            .ReturnsForAnyArgs(_ =>
                Interlocked.Increment(ref call) == 1
                    ? Task.FromException<RedisStream[]>(_SocketClosed())
                    : Task.FromResult<RedisStream[]>([_RedisStream("orders-stream", [entry])])
            );
        var outcomes = new List<Exception?>();

        // when
        await using var enumerator = sut.PollStreamsPendingMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                TimeSpan.FromSeconds(1),
                outcomes.Add,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        (await enumerator.MoveNextAsync()).Should().BeTrue();
        enumerator.Current.Should().BeEmpty();

        var secondMove = enumerator.MoveNextAsync().AsTask();
        timeProvider.Advance(TimeSpan.FromSeconds(40));

        // then: startup pending scan retried and delivered the pending entry instead of breaking on empty read.All(...)
        (await secondMove.WaitAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();
        enumerator.Current.Should().ContainSingle().Which.Entries.Should().ContainSingle(e => e.Id == "1-0");
        outcomes.Should().HaveCount(2);
        outcomes[0].Should().BeOfType<RedisConnectionException>();
        outcomes[1].Should().BeNull();
    }

    [Fact]
    public async Task should_yield_already_claimed_entries_from_healthy_streams_when_a_later_stream_fails_autoclaim()
    {
        // given: stream-a claims an entry, stream-b fails transiently
        var sut = _CreateSut(new FakeTimeProvider(), options =>
        {
            options.IdleConsumerDeleteAfter = TimeSpan.Zero;
            options.MaxDeliveryCount = null;
        });
        var entry = new StreamEntry("1-0", [new NameValueEntry("headers", "{}")]);
        _mockDatabase
            .StreamAutoClaimAsync("stream-a", "group", "consumer", 60_000L, StreamPosition.Beginning, 10)
            .Returns(_AutoClaimResult("0-0", [entry]));
        _mockDatabase
            .StreamAutoClaimAsync("stream-b", "group", "consumer", 60_000L, StreamPosition.Beginning, 10)
            .Returns(Task.FromException<StreamAutoClaimResult>(_SocketClosed()));
        var outcomes = new List<Exception?>();

        // when
        await using var enumerator = sut.PollStreamsStalePendingMessagesAsync(
                ["stream-a", "stream-b"],
                "group",
                "consumer",
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(1),
                outcomes.Add,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        (await enumerator.MoveNextAsync()).Should().BeTrue();

        // then: stream-a's already-claimed entry is still yielded, while stream-b's failure is still reported
        enumerator
            .Current.Should()
            .ContainSingle(s => s.Key == "stream-a")
            .Which.Entries.Should()
            .ContainSingle(e => e.Id == "1-0");
        outcomes.Should().ContainSingle().Which.Should().BeOfType<RedisConnectionException>();
    }

    [Fact]
    public async Task should_yield_already_read_entries_from_healthy_hash_slots_when_another_slot_fails_group_read()
    {
        // given: two streams in different cluster hash slots; slot 1 succeeds and slot 2 fails transiently
        _mockMultiplexer.GetHashSlot("stream-a").Returns(1);
        _mockMultiplexer.GetHashSlot("stream-b").Returns(2);
        var sut = _CreateSut(new FakeTimeProvider(), options => options.WakeConsumersOnPublish = false);
        var entry = new StreamEntry("1-0", [new NameValueEntry("headers", "{}")]);
        _mockDatabase
            .StreamReadGroupAsync(
                Arg.Is<StreamPosition[]>(p => p.Length == 1 && p[0].Key == "stream-a"),
                "group",
                "consumer",
                10,
                false
            )
            .Returns([_RedisStream("stream-a", [entry])]);
        _mockDatabase
            .StreamReadGroupAsync(
                Arg.Is<StreamPosition[]>(p => p.Length == 1 && p[0].Key == "stream-b"),
                "group",
                "consumer",
                10,
                false
            )
            .Returns(Task.FromException<RedisStream[]>(_SocketClosed()));
        var outcomes = new List<Exception?>();

        // when
        await using var enumerator = sut.PollStreamsLatestMessagesAsync(
                ["stream-a", "stream-b"],
                "group",
                "consumer",
                TimeSpan.FromSeconds(1),
                outcomes.Add,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        (await enumerator.MoveNextAsync()).Should().BeTrue();

        // then: stream-a's read entry is not discarded when stream-b's hash slot fails
        enumerator
            .Current.Should()
            .ContainSingle(s => s.Key == "stream-a")
            .Which.Entries.Should()
            .ContainSingle(e => e.Id == "1-0");
        outcomes.Should().ContainSingle().Which.Should().BeOfType<RedisConnectionException>();
    }

    [Fact]
    public async Task should_honor_cancellation_token_in_ack_when_redis_does_not_answer()
    {
        // given
        var answer = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockDatabase.StreamAcknowledgeAsync(default, default, RedisValue.Null, default).ReturnsForAnyArgs(answer.Task);
        using var cts = new CancellationTokenSource();

        // when
        var act = async () =>
        {
            var ack = _sut.Ack("orders-stream", "group", "1-0", cts.Token);
            await cts.CancelAsync();
            answer.SetResult(1L);
            await ack;
        };

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_honor_cancellation_token_in_group_read_and_autoclaim_when_redis_does_not_answer()
    {
        // given
        var readTcs = new TaskCompletionSource<RedisStream[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockDatabase
            .StreamReadGroupAsync(_NoPositions, default, default, default, false, default, default, default, default)
            .ReturnsForAnyArgs(readTcs.Task);
        var claimTcs = new TaskCompletionSource<StreamAutoClaimResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _mockDatabase
            .StreamAutoClaimAsync(default, default, default, 0L, default, default, default)
            .ReturnsForAnyArgs(claimTcs.Task);

        var sut = _CreateSut(new FakeTimeProvider(), options =>
        {
            options.WakeConsumersOnPublish = false;
            options.IdleConsumerDeleteAfter = TimeSpan.Zero;
        });

        using var latestCts = new CancellationTokenSource();
        await using var latestEnum = sut.PollStreamsLatestMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                TimeSpan.FromSeconds(1),
                onRead: null,
                latestCts.Token
            )
            .GetAsyncEnumerator(latestCts.Token);

        var latestMove = latestEnum.MoveNextAsync().AsTask();
        await latestCts.CancelAsync();
        await latestMove.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        using var staleCts = new CancellationTokenSource();
        await using var staleEnum = sut.PollStreamsStalePendingMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(1),
                onRead: null,
                staleCts.Token
            )
            .GetAsyncEnumerator(staleCts.Token);

        var staleMove = staleEnum.MoveNextAsync().AsTask();
        await staleCts.CancelAsync();
        await staleMove.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // Late completion after cancellation must not hang or throw unobserved faults
        readTcs.SetException(_SocketClosed());
        claimTcs.SetException(_SocketClosed());
    }

    [Fact]
    public async Task should_wait_if_paused_before_issuing_latest_or_stale_broker_reads()
    {
        // given
        var pauseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = _CreateSut(new FakeTimeProvider(), options =>
        {
            options.WakeConsumersOnPublish = false;
            options.IdleConsumerDeleteAfter = TimeSpan.Zero;
        });
        _StubAutoClaim(StreamAutoClaimResult.Null);

        await using var latestEnum = sut.PollStreamsLatestMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                TimeSpan.FromSeconds(1),
                onRead: null,
                waitIfPaused: ct => new ValueTask(pauseGate.Task.WaitAsync(ct)),
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);
        await using var staleEnum = sut.PollStreamsStalePendingMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(1),
                onRead: null,
                waitIfPaused: ct => new ValueTask(pauseGate.Task.WaitAsync(ct)),
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        // when: polling starts while paused
        var latestMove = latestEnum.MoveNextAsync().AsTask();
        var staleMove = staleEnum.MoveNextAsync().AsTask();

        // then: neither XREADGROUP nor XAUTOCLAIM has been issued while paused
        latestMove.IsCompleted.Should().BeFalse();
        staleMove.IsCompleted.Should().BeFalse();
        await _mockDatabase
            .DidNotReceiveWithAnyArgs()
            .StreamReadGroupAsync(_NoPositions, default, default, default, false, default, default, default, default);
        await _mockDatabase
            .DidNotReceiveWithAnyArgs()
            .StreamAutoClaimAsync(default, default, default, 0L, default, default, default);

        // releasing the pause gate lets both polls issue their broker reads
        pauseGate.SetResult();
        (await latestMove.WaitAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();
        (await staleMove.WaitAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_drop_null_entries_when_separating_exhausted_claimed_entries()
    {
        // given: XAUTOCLAIM returns a StreamEntry.Null alongside a valid entry with MaxDeliveryCount enabled
        var valid = new StreamEntry("2-0", [new NameValueEntry("headers", "{}")]);
        var batch = Substitute.For<IBatch>();
        _mockDatabase.CreateBatch().Returns(batch);
        batch
            .StreamPendingMessagesAsync("orders-stream", "group", 1, "consumer", "2-0", "2-0")
            .Returns(Task.FromResult<StreamPendingMessageInfo[]>([]));
        _StubAutoClaim(_AutoClaimResult("0-0", [StreamEntry.Null, valid]));
        var sut = _CreateSut(new FakeTimeProvider(), options =>
        {
            options.IdleConsumerDeleteAfter = TimeSpan.Zero;
            options.MaxDeliveryCount = 3;
        });

        // when
        await using var enumerator = sut.PollStreamsStalePendingMessagesAsync(
                ["orders-stream"],
                "group",
                "consumer",
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(1),
                onRead: null,
                AbortToken
            )
            .GetAsyncEnumerator(AbortToken);

        (await enumerator.MoveNextAsync()).Should().BeTrue();

        // then: StreamEntry.Null is dropped from the yielded entries
        var entries = enumerator.Current.Should().ContainSingle().Which.Entries;
        entries.Should().ContainSingle().Which.Id.Should().Be("2-0");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static IAsyncEnumerable<IEnumerable<RedisStreamMessages>> _Poll(
        RedisStreamManager sut,
        string mode,
        string[] streams,
        TimeSpan pollDelay,
        Action<Exception?>? onRead
    ) =>
        mode switch
        {
            "latest" => sut.PollStreamsLatestMessagesAsync(streams, "group", "consumer", pollDelay, onRead, AbortToken),
            "pending" => sut.PollStreamsPendingMessagesAsync(
                streams,
                "group",
                "consumer",
                pollDelay,
                onRead,
                AbortToken
            ),
            _ => sut.PollStreamsStalePendingMessagesAsync(
                streams,
                "group",
                "consumer",
                TimeSpan.FromMinutes(5),
                pollDelay,
                onRead,
                AbortToken
            ),
        };

    private int _SweepCalls() =>
        _mockDatabase
            .ReceivedCalls()
            .Count(call =>
                string.Equals(
                    call.GetMethodInfo().Name,
                    nameof(IDatabaseAsync.ScriptEvaluateAsync),
                    StringComparison.Ordinal
                )
            );

    private void _StubAutoClaim(StreamAutoClaimResult result) =>
        _mockDatabase
            .StreamAutoClaimAsync(default, default, default, 0L, default, default, default)
            .ReturnsForAnyArgs(result);

    private void _GivenGroupReadsFailWith(Exception failure)
    {
        _mockDatabase
            .StreamReadGroupAsync(_NoPositions, default, default, default, false, default, default, default, default)
            .ReturnsForAnyArgs(Task.FromException<RedisStream[]>(failure));
        _mockDatabase
            .StreamAutoClaimAsync(default, default, default, 0L, default, default, default)
            .ReturnsForAnyArgs(Task.FromException<StreamAutoClaimResult>(failure));
    }

    private void _StreamHasGroups(string stream, int count) =>
        _mockDatabase.StreamGroupInfoAsync(stream).Returns(Task.FromResult(new StreamGroupInfo[count]));

    private Func<StreamAddOptions> _CaptureAddOptions()
    {
        StreamAddOptions? sent = null;
        _mockDatabase
            .StreamAddAsync(default, _NoEntries, default, default)
            .ReturnsForAnyArgs(call =>
            {
                sent = call.Arg<StreamAddOptions>();
                return new RedisValue("1-0");
            });

        return () => sent ?? throw new InvalidOperationException("Nothing was published.");
    }

    private static RedisConnectionException _SocketClosed() =>
        new(
            ConnectionFailureType.SocketClosed,
            CommandFlags.None,
            "SocketClosed",
            innerException: null,
            CommandStatus.Unknown
        );

    private static RedisStream _RedisStream(RedisKey key, StreamEntry[] entries)
    {
        var ctor = typeof(RedisStream)
            .GetConstructors(
                System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Public
            )
            .Single(static c => c.GetParameters().Length == 2);
        return (RedisStream)ctor.Invoke([key, entries]);
    }

    private static StreamAutoClaimResult _AutoClaimResult(RedisValue nextStartId, StreamEntry[] claimedEntries)
    {
        var ctor = typeof(StreamAutoClaimResult)
            .GetConstructors(
                System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Public
            )
            .OrderByDescending(static c => c.GetParameters().Length)
            .First();
        var args = ctor.GetParameters()
            .Select<System.Reflection.ParameterInfo, object?>(p =>
                p.ParameterType == typeof(RedisValue) ? nextStartId
                : p.ParameterType == typeof(StreamEntry[]) ? claimedEntries
                : p.ParameterType == typeof(RedisValue[]) ? Array.Empty<RedisValue>()
                : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType)
                : null
            )
            .ToArray();
        return (StreamAutoClaimResult)ctor.Invoke(args);
    }

    private static RedisServerException _ServerException(string message)
    {
#pragma warning disable CS0618 // The replacement constructor needs the experimental RedisErrorKind; keep this one until it exits preview.
        return new RedisServerException(message);
#pragma warning restore CS0618
    }

    private RedisStreamManager _CreateSut(
        TimeProvider? timeProvider = null,
        Action<RedisMessagingOptions>? configure = null,
        TimeProvider? trimClock = null
    )
    {
        var redisOptions = new RedisMessagingOptions
        {
            Configuration = ConfigurationOptions.Parse("localhost:6379"),
            StreamEntriesCount = 10,
        };
        configure?.Invoke(redisOptions);

        return new RedisStreamManager(
            _mockConnectionPool,
            Options.Create(redisOptions),
            LoggerFactory.CreateLogger<RedisStreamManager>(),
            timeProvider,
            trimClock
        );
    }
}
