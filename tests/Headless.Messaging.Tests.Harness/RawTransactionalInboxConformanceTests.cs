// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tests.Guarantees;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// Drives the real consume executor over a raw ADO.NET storage on the default inbox guarantee, with a handler that
/// writes through the attempt unit's own connection and transaction instead of a DbContext.
/// </summary>
public abstract class RawTransactionalInboxConformanceTests : TestBase
{
    private const string _OutputName = "tests.raw-inbox.output";
    private const string _Consumer = "tests.raw-inbox.consumer";
    private const string _BatchConsumer = "tests.raw-inbox.batch-consumer";
    private const int _FailedAfterRehearsalEventId = 4167;

    /// <summary>Registers the raw storage under test.</summary>
    protected abstract void ConfigureStorage(MessagingSetupBuilder setup);

    /// <summary>Creates an unopened connection to the storage's database, used outside any attempt.</summary>
    protected abstract DbConnection CreateConnection();

    /// <summary>Creates the effects table, with an <c>Id</c> and an integer <c>Entry</c> column, when it is missing.</summary>
    protected abstract string CreateEffectsTableSql { get; }

    /// <summary>Inserts one effect row from the <c>@id</c> and <c>@entry</c> parameters.</summary>
    protected abstract string InsertEffectSql { get; }

    /// <summary>Selects the <c>Entry</c> column of every effect row whose id is <c>@id</c>.</summary>
    protected abstract string SelectEffectEntriesSql { get; }

    /// <summary>Overwrites the attempt id of the received row <c>@id</c> with <c>@attempt</c>.</summary>
    protected abstract string ReplaceAttemptSql(string receivedTable);

    [Theory]
    [InlineData(HandlerOutcome.Return)]
    [InlineData(HandlerOutcome.Throw)]
    [InlineData(HandlerOutcome.LoseFence)]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_commit_or_rollback_writes_through_the_attempt_unit_with_the_inbox_completion(
        HandlerOutcome outcome
    )
    {
        // given: no immediate retry, so one executor call runs exactly one attempt and a failure leaves the row
        // waiting for its delayed retry
        var state = new ExecutionState { Outcome = outcome, InsertEffectSql = InsertEffectSql };
        await using var provider = await _BuildProviderAsync(state, setup =>
            setup.DefaultFailurePolicy(policy => policy.Delayed(1, TimeSpan.FromHours(1), TimeSpan.FromHours(1)))
        );
        var storage = provider.GetRequiredService<IDataStorage>();
        var descriptor = _GetDescriptor(provider);
        var admitted = await _AdmitAsync(storage, descriptor, state.Id);
        admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        if (outcome is HandlerOutcome.LoseFence)
        {
            var receivedTable = provider.GetRequiredService<IStorageTableNames>().GetReceivedTableName();
            state.BeforeHandlerReturns = cancellationToken =>
                _ReplaceAttemptAsync(receivedTable, admitted.Message.StorageId, cancellationToken);
        }

        // when
        await using var dispatchScope = provider.CreateAsyncScope();
        var result = await provider
            .GetRequiredService<ISubscribeExecutor>()
            .ExecuteAsync(admitted.Message, dispatchScope.ServiceProvider, descriptor, AbortToken);

        // then
        var committed = outcome is HandlerOutcome.Return;
        result.Succeeded.Should().Be(committed, "{0}", result.Exception);
        switch (outcome)
        {
            case HandlerOutcome.Throw:
                result.Exception.Should().NotBeNull();
                result.Exception!.ToString().Should().Contain(nameof(HandlerFailureException));
                break;
            case HandlerOutcome.LoseFence:
                result.Exception.Should().BeOfType<StaleInboxAttemptException>();
                break;
        }

        state.Entries.Should().ContainSingle("one executor call without immediate retries enters the handler once");
        var entry = state.Entries[0];
        entry.BoundUnit.Should().BeSameAs(entry.ContextUnit, "the attempt binds its connection to the attempt unit");
        (await _ReadEffectEntriesAsync(state.Id)).Should().Equal(committed ? [1] : []);
        await _AssertOutputRowsAsync(storage, state.Id, committed ? 1 : 0);
        (await _AdmitAsync(storage, descriptor, state.Id))
            .Disposition.Should()
            .Be(committed ? InboxAdmissionDisposition.SucceededDuplicate : InboxAdmissionDisposition.InFlightDuplicate);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_discard_a_failed_attempt_and_commit_the_retry_in_its_own_attempt()
    {
        // given: the default failure policy retries immediately, and the handler fails only on its first entry
        var state = new ExecutionState
        {
            Outcome = HandlerOutcome.Throw,
            FailingEntry = 1,
            InsertEffectSql = InsertEffectSql,
        };
        await using var provider = await _BuildProviderAsync(state, configure: null);
        var storage = provider.GetRequiredService<IDataStorage>();
        var descriptor = _GetDescriptor(provider);
        var admitted = await _AdmitAsync(storage, descriptor, state.Id);
        admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);

        // when
        await using var dispatchScope = provider.CreateAsyncScope();
        var result = await provider
            .GetRequiredService<ISubscribeExecutor>()
            .ExecuteAsync(admitted.Message, dispatchScope.ServiceProvider, descriptor, AbortToken);

        // then: the retry ran in a new unit, and only its writes survived
        result.Succeeded.Should().BeTrue("{0}", result.Exception);
        state.Entries.Should().HaveCount(2);
        state.Entries[1].ContextUnit.Should().NotBeSameAs(state.Entries[0].ContextUnit);
        (await _ReadEffectEntriesAsync(state.Id)).Should().Equal(2);
        await _AssertOutputRowsAsync(storage, state.Id, 1);
        (await _AdmitAsync(storage, descriptor, state.Id))
            .Disposition.Should()
            .Be(InboxAdmissionDisposition.SucceededDuplicate);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_commit_every_row_with_the_batch_handlers_writes_when_it_returns()
    {
        // given
        var state = new ExecutionState { InsertEffectSql = InsertEffectSql };
        await using var provider = await _BuildProviderAsync(state, _OneDelayedRetry, batch: true);
        var rows = await _AdmitBatchAsync(provider, 10);

        // when
        await _ExecuteBatchAsync(provider, rows);

        // then: one handler call bound to the attempt unit, and its writes committed with every completion
        state.Entries.Should().ContainSingle();
        state.Entries[0].BoundUnit.Should().BeSameAs(state.Entries[0].ContextUnit);
        foreach (var row in rows)
        {
            (await _ReadEffectEntriesAsync(_IdOf(row))).Should().Equal(1);
            (await _ReceivedAsync(provider, row)).StatusName.Should().Be(StatusName.Succeeded);
        }

        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 1);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_commit_none_of_a_batch_when_its_handler_throws()
    {
        // given: no immediate retry, so the failed attempt is the only one
        var state = new ExecutionState { Outcome = HandlerOutcome.Throw, InsertEffectSql = InsertEffectSql };
        await using var provider = await _BuildProviderAsync(state, _OneDelayedRetry, batch: true);
        var rows = await _AdmitBatchAsync(provider, 10);

        // when
        await _ExecuteBatchAsync(provider, rows);

        // then: nothing the handler wrote survived, no row completed, and every row was charged the attempt
        state.Entries.Should().ContainSingle();
        foreach (var row in rows)
        {
            (await _ReadEffectEntriesAsync(_IdOf(row))).Should().BeEmpty();
            var stored = await _ReceivedAsync(provider, row);
            stored.StatusName.Should().NotBe(StatusName.Succeeded);
            stored.Retries.Should().Be(1);
        }

        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 0);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_rerun_a_thrown_batch_at_once_with_every_row_charged_the_attempt()
    {
        // given: the default failure policy retries immediately, and the handler throws only on its first entry
        var state = new ExecutionState
        {
            Outcome = HandlerOutcome.Throw,
            FailingEntry = 1,
            InsertEffectSql = InsertEffectSql,
        };
        await using var provider = await _BuildProviderAsync(state, configure: null, batch: true);
        var rows = await _AdmitBatchAsync(provider, 10);

        // when
        await _ExecuteBatchAsync(provider, rows);

        // then: the whole batch ran again in a new unit, and only the second attempt's writes survived
        state.BatchEntries.Should().HaveCount(2).And.OnlyContain(entry => entry.Count == 10);
        state.Entries[1].ContextUnit.Should().NotBeSameAs(state.Entries[0].ContextUnit);
        foreach (var row in rows)
        {
            (await _ReadEffectEntriesAsync(_IdOf(row))).Should().Equal(2);
            (await _ReceivedAsync(provider, row)).StatusName.Should().Be(StatusName.Succeeded);
        }

        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 1);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_commit_the_rest_and_rerun_the_failed_rows_as_their_own_batch_when_the_handler_fails_two()
    {
        // given: the default failure policy retries immediately, and the handler fails two rows on its first entry
        var state = new ExecutionState
        {
            InsertEffectSql = InsertEffectSql,
            FailedPositions = [2, 7],
            FailingEntry = 1,
        };
        await using var provider = await _BuildProviderAsync(state, configure: null, batch: true);
        var rows = await _AdmitBatchAsync(provider, 10);

        // when
        await _ExecuteBatchAsync(provider, rows);

        // then: the eight completed with the first attempt's writes, and the two ran again together
        state.BatchEntries.Should().HaveCount(2);
        state.BatchEntries[1].Should().Equal(_IdOf(rows[2]), _IdOf(rows[7]));
        for (var i = 0; i < rows.Count; i++)
        {
            var expected = i is 2 or 7 ? 2 : 1;
            (await _ReadEffectEntriesAsync(_IdOf(rows[i]))).Should().Equal(expected);
            (await _ReceivedAsync(provider, rows[i])).StatusName.Should().Be(StatusName.Succeeded);
        }

        // then: each attempt committed its own outbox writes
        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 2);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_commit_the_handlers_writes_and_every_rows_retry_when_it_fails_them_all()
    {
        // given: no immediate retry, and a handler that fails every row and returns
        var state = new ExecutionState
        {
            InsertEffectSql = InsertEffectSql,
            FailedPositions = [.. Enumerable.Range(0, 10)],
        };
        await using var provider = await _BuildProviderAsync(state, _OneDelayedRetry, batch: true);
        var rows = await _AdmitBatchAsync(provider, 10);

        // when
        await _ExecuteBatchAsync(provider, rows);

        // then: the handler returned, so its outbox writes committed with every row's retry
        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 1);
        foreach (var row in rows)
        {
            var stored = await _ReceivedAsync(provider, row);
            stored.StatusName.Should().NotBe(StatusName.Succeeded);
            stored.Retries.Should().Be(1);
            stored.NextRetryAt.Should().NotBeNull();
        }
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_roll_back_the_whole_batch_when_another_attempt_took_one_of_its_rows()
    {
        // given: after the handler's writes, another attempt takes over one row
        var state = new ExecutionState { InsertEffectSql = InsertEffectSql };
        await using var provider = await _BuildProviderAsync(state, _OneDelayedRetry, batch: true);
        var rows = await _AdmitBatchAsync(provider, 10);
        var receivedTable = provider.GetRequiredService<IStorageTableNames>().GetReceivedTableName();
        state.BeforeHandlerReturns = cancellationToken =>
            _ReplaceAttemptAsync(receivedTable, rows[4].StorageId, cancellationToken);

        // when
        await _ExecuteBatchAsync(provider, rows);

        // then: no row completed and nothing the handler wrote survived, the taken row included
        state.Entries.Should().ContainSingle();
        foreach (var row in rows)
        {
            (await _ReadEffectEntriesAsync(_IdOf(row))).Should().BeEmpty();
            var stored = await _ReceivedAsync(provider, row);
            stored.StatusName.Should().NotBe(StatusName.Succeeded);
            stored.Retries.Should().Be(0, "a rolled-back attempt charges no row");
        }

        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 0);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_keep_the_correlation_a_batch_handler_copies_from_a_member_onto_its_outbox_writes()
    {
        // given
        var state = new ExecutionState { InsertEffectSql = InsertEffectSql };
        await using var provider = await _BuildProviderAsync(state, _OneDelayedRetry, batch: true);
        var rows = await _AdmitBatchAsync(provider, 3);

        // when
        await _ExecuteBatchAsync(provider, rows);

        // then
        var storage = provider.GetRequiredService<IDataStorage>();
        var monitoring = storage.GetMonitoringApi();
        foreach (var lane in new[] { MessageLane.Bus, MessageLane.Queue })
        {
            var outgoing = await monitoring.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Name = _OutputName,
                    Content = state.Id.ToString(),
                    Lane = lane,
                    PageSize = 10,
                },
                AbortToken
            );
            var published = await monitoring.GetPublishedMessageAsync(
                outgoing.Items.Should().ContainSingle().Subject.StorageId,
                AbortToken
            );
            published!.Origin.Headers[Headers.CorrelationId].Should().Be(_CorrelationOf(_IdOf(rows[0])));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_run_a_rehearsed_consumer_twice_and_leave_one_set_of_writes(bool batch)
    {
        // given
        var state = new ExecutionState { InsertEffectSql = InsertEffectSql };
        using var logs = new RecordingLoggerProvider();
        await using var provider = await _BuildProviderAsync(state, _OneDelayedRetry, batch, _Rehearsing(logs));

        // when
        var rows = await _ConsumeAsync(provider, batch);

        // then: the first pass ran in a unit of its own and rolled back, its outbox rows included
        state.Entries.Should().HaveCount(2);
        state.Entries[1].ContextUnit.Should().NotBeSameAs(state.Entries[0].ContextUnit);
        state.Entries[0].ContextUnit.Failure!.Reason.Should().Be(UnitOfWorkFailureReason.Rehearsed);
        state.Entries[1].ContextUnit.State.Should().Be(UnitOfWorkState.Completed);
        foreach (var row in rows)
        {
            (await _ReadEffectEntriesAsync(_IdOf(row))).Should().Equal(2);
            (await _ReceivedAsync(provider, row)).StatusName.Should().Be(StatusName.Succeeded);
        }

        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 1);
        logs.Entries.Should().NotContain(entry => entry.EventId.Id == _FailedAfterRehearsalEventId);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task should_run_a_consumer_once_when_it_opts_out_or_the_host_runs_in_production(
        bool batch,
        bool optsOut
    )
    {
        // given
        var state = new ExecutionState { InsertEffectSql = InsertEffectSql };
        using var logs = new RecordingLoggerProvider();
        await using var provider = await _BuildProviderAsync(
            state,
            setup =>
            {
                _OneDelayedRetry(setup);
                if (optsOut)
                {
                    setup.Tune(batch ? _BatchConsumer : _Consumer, consumer => consumer.Rehearse(false));
                }
            },
            batch,
            _Rehearsing(logs, optsOut ? Headless.EnvironmentNames.Test : Environments.Production)
        );

        // when
        var rows = await _ConsumeAsync(provider, batch);

        // then
        state.Entries.Should().ContainSingle();
        foreach (var row in rows)
        {
            (await _ReadEffectEntriesAsync(_IdOf(row))).Should().Equal(1);
        }

        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_the_attempt_and_name_the_rehearsal_when_only_the_repeat_throws(bool batch)
    {
        // given
        var state = new ExecutionState
        {
            Outcome = HandlerOutcome.Throw,
            FailingEntry = 2,
            InsertEffectSql = InsertEffectSql,
        };
        using var logs = new RecordingLoggerProvider();
        await using var provider = await _BuildProviderAsync(state, _OneDelayedRetry, batch, _Rehearsing(logs));

        // when
        var rows = await _ConsumeAsync(provider, batch);

        // then: neither pass left a write, and the row waits for its retry like any failed attempt
        state.Entries.Should().HaveCount(2);
        foreach (var row in rows)
        {
            (await _ReadEffectEntriesAsync(_IdOf(row))).Should().BeEmpty();
            var stored = await _ReceivedAsync(provider, row);
            stored.StatusName.Should().NotBe(StatusName.Succeeded);
            stored.Retries.Should().Be(1, "both passes belong to one attempt");
        }

        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 0);
        _AssertNamesTheRehearsal(logs, batch ? _BatchConsumer : _Consumer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_treat_a_rehearsal_that_throws_as_the_attempt_and_rehearse_its_retry(bool batch)
    {
        // given: the default failure policy retries immediately, and the handler throws only on its first entry
        var state = new ExecutionState
        {
            Outcome = HandlerOutcome.Throw,
            FailingEntry = 1,
            InsertEffectSql = InsertEffectSql,
        };
        using var logs = new RecordingLoggerProvider();
        await using var provider = await _BuildProviderAsync(state, configure: null, batch, _Rehearsing(logs));

        // when
        var rows = await _ConsumeAsync(provider, batch);

        // then: entry 1 failed the first attempt, entry 2 rehearsed the retry, and entry 3 committed
        state.Entries.Should().HaveCount(3);
        state.Entries[0].ContextUnit.Failure!.Reason.Should().NotBe(UnitOfWorkFailureReason.Rehearsed);
        state.Entries[1].ContextUnit.Failure!.Reason.Should().Be(UnitOfWorkFailureReason.Rehearsed);
        foreach (var row in rows)
        {
            (await _ReadEffectEntriesAsync(_IdOf(row))).Should().Equal(3);
        }

        await _AssertOutputRowsAsync(provider.GetRequiredService<IDataStorage>(), state.Id, 1);
        logs.Entries.Should().NotContain(entry => entry.EventId.Id == _FailedAfterRehearsalEventId);
    }

    [Theory]
    [InlineData(2, false, true)]
    [InlineData(2, true, false)]
    [InlineData(null, false, false)]
    public async Task should_name_the_rehearsal_when_a_batch_fails_a_row_only_in_the_repeat(
        int? failingEntry,
        bool timesOut,
        bool namesTheRehearsal
    )
    {
        // given: a handler that fails one row in the repeat alone, or in both passes; a timeout can hit either pass
        var state = new ExecutionState
        {
            FailedPositions = [2],
            FailingEntry = failingEntry,
            RowFailure = timesOut ? new TimeoutException() : new HandlerFailureException(),
            InsertEffectSql = InsertEffectSql,
        };
        using var logs = new RecordingLoggerProvider();
        await using var provider = await _BuildProviderAsync(state, _OneDelayedRetry, batch: true, _Rehearsing(logs));

        // when
        var rows = await _ConsumeAsync(provider, batch: true);

        // then: the pass that commits decides every row
        state.Entries.Should().HaveCount(2);
        for (var i = 0; i < rows.Count; i++)
        {
            (await _ReadEffectEntriesAsync(_IdOf(rows[i]))).Should().Equal(i == 2 ? [] : [2]);
            var stored = await _ReceivedAsync(provider, rows[i]);
            (stored.StatusName is StatusName.Succeeded).Should().Be(i != 2);
        }

        if (namesTheRehearsal)
        {
            _AssertNamesTheRehearsal(logs, _BatchConsumer);
        }
        else
        {
            logs.Entries.Should().NotContain(entry => entry.EventId.Id == _FailedAfterRehearsalEventId);
        }
    }

    [Fact]
    public async Task should_run_a_batch_once_when_a_body_cannot_be_read_for_the_rehearsal()
    {
        // given: the attempt reads each of the three bodies once, and the rehearsal's own read fails
        var state = new ExecutionState { InsertEffectSql = InsertEffectSql };
        using var logs = new RecordingLoggerProvider();
        await using var provider = await _BuildProviderAsync(state, _OneDelayedRetry, batch: true, services =>
        {
            _Rehearsing(logs)(services);
            services.AddSingleton<IMessageSerializer, ReadsEachBodyOnceSerializer>();
        });

        // when
        var rows = await _ConsumeAsync(provider, batch: true);

        // then: the batch commits, and the log says why it was not rehearsed
        state.Entries.Should().ContainSingle();
        foreach (var row in rows)
        {
            (await _ReceivedAsync(provider, row)).StatusName.Should().Be(StatusName.Succeeded);
        }

        logs.Entries.Should()
            .ContainSingle(entry => entry.EventId.Id == 4168)
            .Which.Message.Should()
            .Contain(_BatchConsumer);
    }

    private sealed class ReadsEachBodyOnceSerializer(IOptions<MessagingOptions> options) : IMessageSerializer
    {
        private readonly JsonUtf8Serializer _inner = new(options);
        private readonly HashSet<object> _read = [with(ReferenceEqualityComparer.Instance)];

        public string Serialize(Message message) => _inner.Serialize(message);

        public ValueTask<TransportMessage> SerializeToTransportMessageAsync(
            Message message,
            CancellationToken cancellationToken = default
        ) => _inner.SerializeToTransportMessageAsync(message, cancellationToken);

        public Message? Deserialize(string json) => _inner.Deserialize(json);

        public ValueTask<Message> DeserializeAsync(
            TransportMessage transportMessage,
            Type? valueType,
            CancellationToken cancellationToken = default
        ) => _inner.DeserializeAsync(transportMessage, valueType, cancellationToken);

        public object? Deserialize(object value, Type valueType) =>
            value is not RawInboxMessage ? _inner.Deserialize(value, valueType)
            : _read.Add(value) ? value
            : throw new InvalidOperationException("The body cannot be read again.");

        public bool IsJsonType(object jsonObject) => jsonObject is RawInboxMessage || _inner.IsJsonType(jsonObject);
    }

    private static void _AssertNamesTheRehearsal(RecordingLoggerProvider logs, string consumer)
    {
        var entry = logs
            .Entries.Should()
            .ContainSingle(entry => entry.EventId.Id == _FailedAfterRehearsalEventId)
            .Subject;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain(consumer).And.Contain("rehearsal").And.Contain("Production");
        entry.Message.Should().Contain("UnitOfWorkRehearsalOptions.Enabled").And.Contain("Rehearse(false)");
    }

    // The test projects turn the rehearsal off for the whole process, so this host turns it on for itself.
    private static Action<IServiceCollection> _Rehearsing(
        RecordingLoggerProvider logs,
        string environment = Headless.EnvironmentNames.Test
    ) =>
        services =>
        {
            services.AddLogging(logging => logging.AddProvider(logs));
            services.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = environment });
            services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = true);
        };

    private async Task<List<MediumMessage>> _ConsumeAsync(ServiceProvider provider, bool batch)
    {
        if (batch)
        {
            var rows = await _AdmitBatchAsync(provider, 3);
            await _ExecuteBatchAsync(provider, rows);

            return rows;
        }

        var descriptor = _GetDescriptor(provider);
        var admitted = await _AdmitAsync(
            provider.GetRequiredService<IDataStorage>(),
            descriptor,
            provider.GetRequiredService<ExecutionState>().Id
        );
        await using var dispatchScope = provider.CreateAsyncScope();
        await provider
            .GetRequiredService<ISubscribeExecutor>()
            .ExecuteAsync(admitted.Message, dispatchScope.ServiceProvider, descriptor, AbortToken);

        return [admitted.Message];
    }

    private static void _OneDelayedRetry(MessagingSetupBuilder setup) =>
        setup.DefaultFailurePolicy(policy => policy.Delayed(1, TimeSpan.FromHours(1), TimeSpan.FromHours(1)));

    private async Task<List<MediumMessage>> _AdmitBatchAsync(ServiceProvider provider, int count)
    {
        var storage = provider.GetRequiredService<IDataStorage>();
        var descriptor = _GetDescriptor(provider);
        var rows = new List<MediumMessage>(count);
        for (var i = 0; i < count; i++)
        {
            var admitted = await _AdmitAsync(storage, descriptor, Guid.NewGuid());
            admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
            rows.Add(admitted.Message);
        }

        return rows;
    }

    private static async Task _ExecuteBatchAsync(ServiceProvider provider, List<MediumMessage> rows)
    {
        await provider
            .GetRequiredService<IConsumeBatchExecutor>()
            .ExecuteAsync(
                new ClosedConsumeBatch(_GetDescriptor(provider), rows, TenantId: null, ConsumeBatchCompletion.Size),
                AbortToken
            );
    }

    private static async Task<MediumMessage> _ReceivedAsync(ServiceProvider provider, MediumMessage row) =>
        await provider
            .GetRequiredService<IDataStorage>()
            .GetMonitoringApi()
            .GetReceivedMessageAsync(row.StorageId, AbortToken)
        ?? throw new InvalidOperationException($"Received row {row.StorageId} is missing.");

    private static Guid _IdOf(MediumMessage row) => Guid.Parse(row.Origin.Headers[Headers.MessageId]!);

    private static string _CorrelationOf(Guid id) => $"corr-{id:N}";

    private async Task<ServiceProvider> _BuildProviderAsync(
        ExecutionState state,
        Action<MessagingSetupBuilder>? configure,
        bool batch = false,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(state);
        configureServices?.Invoke(services);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            ConfigureStorage(setup);
            configure?.Invoke(setup);
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(RawInboxMessage.Topic, MessageLanes.Both);
            messaging.Message(RawInboxOutput.Topic, MessageLanes.Both);
            if (batch)
            {
                messaging.AddModule<RawInboxBatchModule>();
            }
            else
            {
                messaging.AddModule<RawInboxModule>();
            }
        });

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        await using var connection = CreateConnection();
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = CreateEffectsTableSql;
        await command.ExecuteNonQueryAsync(AbortToken);

        return provider;
    }

    private static ConsumerExecutorDescriptor _GetDescriptor(IServiceProvider provider) =>
        provider
            .GetRequiredService<MethodMatcherCache>()
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(descriptors => descriptors)
            .Single();

    private static ValueTask<InboxAdmissionResult> _AdmitAsync(
        IDataStorage storage,
        ConsumerExecutorDescriptor descriptor,
        Guid id
    )
    {
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = id.ToString(),
                [Headers.MessageName] = descriptor.MessageName,
                [Headers.ConsumerIdentity] = descriptor.ConsumerIdentity,
                [Headers.CorrelationId] = _CorrelationOf(id),
            },
            new RawInboxMessage(id)
        );

        return storage.AdmitReceivedMessageAsync(
            descriptor.MessageName,
            descriptor.ConsumerIdentity!,
            descriptor.MessageContractVersion!,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = origin,
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            cancellationToken: AbortToken
        );
    }

    // A separate committed connection replaces the persisted fence after the handler's writes, so completing with
    // the original attempt must fail the provider's compare-and-set.
    private async Task _ReplaceAttemptAsync(string receivedTable, Guid storageId, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = ReplaceAttemptSql(receivedTable);
        _AddParameter(command, "@id", storageId);
        _AddParameter(command, "@attempt", Guid.NewGuid());
        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
    }

    private async Task<List<int>> _ReadEffectEntriesAsync(Guid id)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectEffectEntriesSql;
        _AddParameter(command, "@id", id);
        var entries = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        while (await reader.ReadAsync(AbortToken))
        {
            entries.Add(reader.GetInt32(0));
        }

        return entries;
    }

    private static async Task _AssertOutputRowsAsync(IDataStorage storage, Guid id, int expected)
    {
        var monitoring = storage.GetMonitoringApi();
        foreach (var lane in new[] { MessageLane.Bus, MessageLane.Queue })
        {
            var outgoing = await monitoring.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Name = _OutputName,
                    Content = id.ToString(),
                    Lane = lane,
                    PageSize = 10,
                },
                AbortToken
            );
            outgoing.Items.Should().HaveCount(expected, "the {0} outbox row shares the attempt's fate", lane);
        }
    }

    private static void _AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    public enum HandlerOutcome
    {
        Return,
        Throw,
        LoseFence,
    }

    public sealed record RawInboxMessage(Guid Id)
    {
        public static readonly SignalTopic<RawInboxMessage> Topic = new("tests.raw-inbox");
    }

    public sealed record RawInboxOutput(Guid Id)
    {
        public static readonly CommittedTopic<RawInboxOutput> Topic = new("tests.raw-inbox.output");
    }

    /// <summary>What the handler observed on one entry.</summary>
    /// <param name="ContextUnit">The unit the consume context handed the handler.</param>
    /// <param name="BoundUnit">The unit the attempt's connection reports through <c>connection.UnitOfWork()</c>.</param>
    public sealed record HandlerEntry(IUnitOfWork ContextUnit, IUnitOfWork? BoundUnit);

    public sealed class ExecutionState
    {
        public Guid Id { get; } = Guid.NewGuid();
        public required string InsertEffectSql { get; init; }
        public HandlerOutcome Outcome { get; init; }

        /// <summary>The one handler entry, from one, that fails; <see langword="null"/> fails every entry.</summary>
        public int? FailingEntry { get; init; }
        public List<HandlerEntry> Entries { get; } = [];
        public Func<CancellationToken, Task>? BeforeHandlerReturns { get; set; }

        /// <summary>The positions of the batch members the batch handler fails instead of handling.</summary>
        public IReadOnlyCollection<int> FailedPositions { get; init; } = [];

        /// <summary>What the batch handler fails those members with.</summary>
        public Exception RowFailure { get; init; } = new HandlerFailureException();

        /// <summary>The message ids of each batch handler entry, in order.</summary>
        public List<IReadOnlyList<Guid>> BatchEntries { get; } = [];

        public bool FailsOn(int entry) => FailingEntry is null || FailingEntry == entry;
    }

    public sealed class HandlerFailureException : Exception
    {
        public HandlerFailureException()
            : base("The handler failed after writing through the attempt unit.") { }
    }

    public sealed class RawInboxModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(RawInboxMessage.Topic);

            catalog.AddBusConsumer<RawInboxConsumer, RawInboxMessage>(
                _Consumer,
                everyInstance: false,
                TestConsumerDispatch.FromServices<RawInboxConsumer, RawInboxMessage>()
            );
        }
    }

    public sealed class RawInboxBatchModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(RawInboxMessage.Topic);

            catalog.AddBusBatchConsumer<RawInboxBatchConsumer, RawInboxMessage>(
                _BatchConsumer,
                everyInstance: false,
                static (services, context, cancellationToken) =>
                    ActivatorUtilities
                        .CreateInstance<RawInboxBatchConsumer>(services)
                        .ConsumeAsync((ConsumeBatchContext<RawInboxMessage>)context, cancellationToken)
            );
        }
    }

    /// <summary>
    /// Writes one effect per member it handles through the attempt unit, fails the members the test names, and publishes
    /// one output carrying the first member's correlation.
    /// </summary>
    public sealed class RawInboxBatchConsumer(ExecutionState state) : IConsumeBatch<RawInboxMessage>
    {
        public async ValueTask<Result> ConsumeAsync(
            ConsumeBatchContext<RawInboxMessage> context,
            CancellationToken cancellationToken
        )
        {
            var unitOfWork = context.UnitOfWork
                ?? throw new InvalidOperationException(
                    "The transactional inbox guarantee must hand the batch consumer its unit."
                );
            var transaction = UnitOfWorkTransactions.RequireTransaction<DbTransaction>(
                unitOfWork,
                "raw inbox batch effect write"
            );
            var connection = ((IRelationalUnitOfWorkResource)unitOfWork.Resource!).Connection;
            state.Entries.Add(new HandlerEntry(unitOfWork, connection.UnitOfWork()));
            state.BatchEntries.Add([.. context.Messages.Select(static member => member.Message.Id)]);
            var entry = state.Entries.Count;
            var failsNow = state.FailsOn(entry);

            for (var position = 0; position < context.Messages.Count; position++)
            {
                var member = context.Messages[position];
                if (failsNow && state.FailedPositions.Contains(position))
                {
                    context.Fail(member, state.RowFailure);
                    continue;
                }

                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = state.InsertEffectSql;
                _AddParameter(command, "@id", member.Message.Id);
                _AddParameter(command, "@entry", entry);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            // No consume context is ambient in a batch, so the handler carries a member's correlation itself.
            var output = new RawInboxOutput(state.Id);
            var options = new OutboxOptions { CorrelationId = context.Messages[0].CorrelationId };
            await unitOfWork.Outbox.PublishAsync(RawInboxOutput.Topic, output, options, cancellationToken);
            await unitOfWork.Outbox.EnqueueAsync(RawInboxOutput.Topic, output, options, cancellationToken);
            if (state.BeforeHandlerReturns is { } beforeHandlerReturns)
            {
                await beforeHandlerReturns(cancellationToken);
            }

            if (state.Outcome is HandlerOutcome.Throw && failsNow)
            {
                throw new HandlerFailureException();
            }

            return Result.Success;
        }
    }

    public sealed class RawInboxConsumer(ExecutionState state) : IConsume<RawInboxMessage>
    {
        public async ValueTask<Result> ConsumeAsync(
            ConsumeContext<RawInboxMessage> context,
            CancellationToken cancellationToken
        )
        {
            var unitOfWork = context.UnitOfWork
                ?? throw new InvalidOperationException(
                    "The transactional inbox guarantee must hand the consumer its unit."
                );
            var transaction = UnitOfWorkTransactions.RequireTransaction<DbTransaction>(
                unitOfWork,
                "raw inbox effect write"
            );
            var connection = ((IRelationalUnitOfWorkResource)unitOfWork.Resource!).Connection;
            state.Entries.Add(new HandlerEntry(unitOfWork, connection.UnitOfWork()));
            var entry = state.Entries.Count;

            // The write joins the attempt only because it runs on the unit's connection with the unit's transaction.
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = state.InsertEffectSql;
                _AddParameter(command, "@id", context.Message.Id);
                _AddParameter(command, "@entry", entry);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            var output = new RawInboxOutput(context.Message.Id);
            await unitOfWork.Outbox.PublishAsync(RawInboxOutput.Topic, output, cancellationToken);
            await unitOfWork.Outbox.EnqueueAsync(RawInboxOutput.Topic, output, cancellationToken);
            if (state.BeforeHandlerReturns is { } beforeHandlerReturns)
            {
                await beforeHandlerReturns(cancellationToken);
            }

            if (state.Outcome is HandlerOutcome.Throw && state.FailsOn(entry))
            {
                throw new HandlerFailureException();
            }

            return Result.Success;
        }
    }
}
