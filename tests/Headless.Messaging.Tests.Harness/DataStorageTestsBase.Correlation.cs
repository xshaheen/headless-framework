// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;

namespace Tests;

// The correlation id lookup: an exact, ordinal match on a column of its own, shared by the list filter and the trace
// read. Every case prefixes its ids with a fresh value, because the trace read has no name filter and rows other cases
// leave in a shared store must never reach its assertions.
public abstract partial class DataStorageTestsBase
{
    [Fact]
    public virtual async Task should_match_a_correlation_id_ordinally_in_the_list_filter()
    {
        // given: three ids that differ only by case and a trailing space, on both tables
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var name = $"correlation-ordinal-{Guid.NewGuid():N}";
        var (variants, published, received) = await _SeedOrdinalVariantsAsync(
            storage,
            $"ord-{Guid.NewGuid():N}-",
            name,
            "correlation.ordinal"
        );

        // when / then: each id finds its own row on each table and no other
        foreach (var variant in variants)
        {
            var publishedPage = await _ListByCorrelationAsync(monitoring, MessageType.Publish, name, variant);
            var receivedPage = await _ListByCorrelationAsync(monitoring, MessageType.Subscribe, name, variant);
            var count = await monitoring.CountMessagesAsync(
                new MessageListQuery
                {
                    MessageType = MessageType.Publish,
                    Name = name,
                    CorrelationId = variant,
                },
                cancellationToken: AbortToken
            );

            publishedPage.Items.Select(static row => row.StorageId).Should().Equal(published[variant]);
            receivedPage.Items.Select(static row => row.StorageId).Should().Equal(received[variant]);
            count.Should().Be(new MessageCount(1, Capped: false));
        }
    }

    [Fact]
    public virtual async Task should_trace_a_correlation_id_ordinally()
    {
        // given: three ids that differ only by case and a trailing space, on both tables
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var (variants, published, received) = await _SeedOrdinalVariantsAsync(
            storage,
            $"trace-ord-{Guid.NewGuid():N}-",
            $"trace-ordinal-{Guid.NewGuid():N}",
            "trace.ordinal"
        );

        // when / then: each id returns its own row of each table and no other
        foreach (var variant in variants)
        {
            var trace = await _TraceAsync(monitoring, variant);

            trace.Published.Select(static row => row.StorageId).Should().Equal(published[variant]);
            trace.Received.Select(static row => row.StorageId).Should().Equal(received[variant]);
        }
    }

    [Fact]
    public virtual async Task should_trace_a_published_message_and_every_generation_delivered_from_it()
    {
        // given: a published message and a received one that a replay then followed with a second generation
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var correlationId = $"trace-chain-{Guid.NewGuid():N}";
        var causationId = $"cause-{Guid.NewGuid():N}";
        var origin = _CorrelatedMessage(correlationId, causationId, $"trace-chain-msg-{Guid.NewGuid():N}");
        var messageId = origin.Id;
        var published = await storage.StoreMessageAsync(origin.Name, origin, cancellationToken: AbortToken);
        var root = await _AdmitInboxAsync(storage, origin);
        await _CompleteInboxForReplayAsync(storage, root.Message);
        var child = await storage
            .GetInboxOperationsApi()
            .ForceReprocessAsync(
                new InboxOperationRequest(
                    Guid.NewGuid(),
                    root.Message.InboxGeneration!.IncarnationId,
                    StatusName.Failed,
                    "replay for the trace",
                    _Operator("trace-operator")
                ),
                AbortToken
            );
        child.Outcome.Should().Be(InboxOperationOutcome.Applied);

        // when
        var trace = await _TraceAsync(monitoring, correlationId);

        // then: the published row, and both generations with the causation the envelope carried, the replay's child
        // included
        trace.Published.Should().ContainSingle();
        trace.Published[0].StorageId.Should().Be(published.StorageId);
        trace.Published[0].MessageId.Should().Be(messageId);
        trace.Published[0].CausationId.Should().Be(causationId);
        trace
            .Received.Select(static row => row.StorageId)
            .Should()
            .BeEquivalentTo([root.Message.StorageId, child.ChildStorageId!.Value]);
        trace.Received.Should().OnlyContain(row => row.MessageId == messageId && row.CausationId == causationId);
    }

    [Fact]
    public virtual async Task should_trace_the_oldest_rows_first_and_one_past_the_limit()
    {
        // given: 700 published rows of one correlation id. The reads below order the rows by their stored time and id,
        // never by the order they were stored in, so the rows go in twenty at a time.
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var correlationId = $"trace-limit-{Guid.NewGuid():N}";
        var name = $"trace-limit-{Guid.NewGuid():N}";
        List<Guid> stored = [];
        foreach (var batch in Enumerable.Range(0, 700).Chunk(20))
        {
            var rows = await Task.WhenAll(
                batch.Select(_ =>
                    storage
                        .StoreMessageAsync(name, _CorrelatedMessage(correlationId), cancellationToken: AbortToken)
                        .AsTask()
                )
            );
            stored.AddRange(rows.Select(static row => row.StorageId));
        }

        // when
        var limited = await _TraceAsync(monitoring, correlationId, limit: 500);
        var whole = await _TraceAsync(monitoring, correlationId, limit: 1000);

        // then: one row past the limit, and they are the oldest ones, in the order a read of every row gives
        limited.Published.Should().HaveCount(501);
        limited.Published.Select(static row => row.Added).Should().BeInAscendingOrder();
        whole.Published.Select(static row => row.StorageId).Order().Should().Equal(stored.Order());
        var oldest = whole.Published.Take(501).Select(static row => row.StorageId).ToList();
        limited.Published.Select(static row => row.StorageId).Should().Equal(oldest);
        limited.Received.Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_not_trace_a_correlation_id_longer_than_the_column_and_still_store_the_message()
    {
        // given: a received and a published message whose correlation id is one character over what a column holds,
        // and a received one that fits
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var name = $"trace-long-{Guid.NewGuid():N}";
        var fits = $"{Guid.NewGuid():N}".PadRight(200, 'x');
        var tooLong = $"{Guid.NewGuid():N}".PadRight(201, 'x');
        // A store that cut the id to what its column holds would make the row findable by this prefix.
        var prefix = tooLong[..200];
        var stored = await storage.StoreReceivedMessageAsync(
            name,
            $"trace.long.{Guid.NewGuid():N}",
            _CorrelatedMessage(tooLong),
            AbortToken
        );
        var storedPublished = await storage.StoreMessageAsync(
            name,
            _CorrelatedMessage(tooLong),
            cancellationToken: AbortToken
        );
        var fitting = await storage.StoreReceivedMessageAsync(
            name,
            $"trace.long.{Guid.NewGuid():N}",
            _CorrelatedMessage(fits),
            AbortToken
        );

        // when
        var found = await _TraceAsync(monitoring, fits);
        var notFound = await _TraceAsync(monitoring, tooLong);
        var prefixTrace = await _TraceAsync(monitoring, prefix);

        // then: both receives stored their rows, the id at the limit is found, and neither the longer id nor its
        // 200-character prefix finds a row on either table
        (await monitoring.GetReceivedMessageAsync(stored.StorageId, AbortToken)).Should().NotBeNull();
        (await monitoring.GetPublishedMessageAsync(storedPublished.StorageId, AbortToken)).Should().NotBeNull();
        found.Received.Select(static row => row.StorageId).Should().Equal(fitting.StorageId);
        notFound.Received.Should().BeEmpty();
        notFound.Published.Should().BeEmpty();
        prefixTrace.Received.Should().BeEmpty();
        prefixTrace.Published.Should().BeEmpty();
        foreach (var messageType in (MessageType[])[MessageType.Subscribe, MessageType.Publish])
        {
            (await _ListByCorrelationAsync(monitoring, messageType, name, tooLong)).Items.Should().BeEmpty();
            (await _ListByCorrelationAsync(monitoring, messageType, name, prefix)).Items.Should().BeEmpty();
        }
    }

    [Fact]
    public virtual async Task should_not_trace_an_unportable_correlation_id_and_still_store_the_message()
    {
        // given: received and published messages whose correlation and causation ids contain characters that cannot
        // round-trip through every database column (NUL rejected by PostgreSQL; unpaired surrogate rejected by Npgsql
        // and rewritten to U+FFFD by SqlClient)
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var name = $"trace-unportable-{Guid.NewGuid():N}";
        string[] unportableIds = [$"corr-nul-{Guid.NewGuid():N}\0tail", $"corr-surrogate-{Guid.NewGuid():N}\uD800tail"];

        foreach (var badId in unportableIds)
        {
            var received = await storage.StoreReceivedMessageAsync(
                name,
                $"trace.unportable.{Guid.NewGuid():N}",
                _CorrelatedMessage(badId, badId),
                AbortToken
            );
            var published = await storage.StoreMessageAsync(
                name,
                _CorrelatedMessage(badId, badId),
                cancellationToken: AbortToken
            );

            // when
            var trace = await _TraceAsync(monitoring, badId);

            // then: both rows stored cleanly, and neither trace nor list filter throws or returns rows for the id
            (await monitoring.GetReceivedMessageAsync(received.StorageId, AbortToken)).Should().NotBeNull();
            (await monitoring.GetPublishedMessageAsync(published.StorageId, AbortToken)).Should().NotBeNull();
            trace.Received.Should().BeEmpty();
            trace.Published.Should().BeEmpty();
            foreach (var messageType in (MessageType[])[MessageType.Subscribe, MessageType.Publish])
            {
                (await _ListByCorrelationAsync(monitoring, messageType, name, badId)).Items.Should().BeEmpty();
                var count = await monitoring.CountMessagesAsync(
                    new MessageListQuery
                    {
                        MessageType = messageType,
                        Name = name,
                        CorrelationId = badId,
                    },
                    cancellationToken: AbortToken
                );
                count.Should().Be(new MessageCount(0, Capped: false));
            }
        }

        // Valid surrogate pairs are valid Unicode and still round-trip through both stores and lookups.
        var validSurrogatePair = $"corr-pair-{Guid.NewGuid():N}-\U0001F600";
        var pairedRow = await storage.StoreMessageAsync(
            name,
            _CorrelatedMessage(validSurrogatePair, validSurrogatePair),
            cancellationToken: AbortToken
        );
        var pairedTrace = await _TraceAsync(monitoring, validSurrogatePair);
        pairedTrace.Published.Select(static row => row.StorageId).Should().Equal(pairedRow.StorageId);
        pairedTrace.Published[0].CausationId.Should().Be(validSurrogatePair);
    }

    [Fact]
    public virtual async Task should_not_trace_a_row_on_a_lane_the_store_does_not_recognize()
    {
        // given: a row on an unrecognized lane that carries the correlation id, beside a Bus row that carries it too
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        foreach (var published in (bool[])[true, false])
        {
            var correlationId = $"trace-lane-{Guid.NewGuid():N}";
            var unknown = await SeedUnsupportedLaneRetryRowAsync(
                storage,
                published,
                rawLane: 99,
                nextRetryAt: _Now().AddMinutes(-1),
                AbortToken,
                correlationId
            );
            if (unknown is null)
            {
                Assert.Skip("Storage does not expose an authoritative raw retry-row test seam");
                return;
            }

            var name = $"trace-lane-{Guid.NewGuid():N}";
            var recognized = published
                ? (
                    await storage.StoreMessageAsync(
                        name,
                        _CorrelatedMessage(correlationId),
                        cancellationToken: AbortToken
                    )
                ).StorageId
                : (
                    await storage.StoreReceivedMessageAsync(
                        name,
                        $"trace.lane.{Guid.NewGuid():N}",
                        _CorrelatedMessage(correlationId),
                        AbortToken
                    )
                ).StorageId;

            // when
            var trace = await _TraceAsync(monitoring, correlationId);

            // then: only the recognized row is traced; the other surfaces through the unknown-lane read alone
            var rows = published ? trace.Published : trace.Received;
            rows.Select(static row => row.StorageId).Should().Equal(recognized);
            (published ? trace.Received : trace.Published).Should().BeEmpty();
        }
    }

    [Fact]
    public virtual async Task should_report_a_trace_rows_status_and_due_time()
    {
        // given: a delayed published row, a normal one, and a received one, all of one correlation id
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var correlationId = $"trace-due-{Guid.NewGuid():N}";
        var name = $"trace-due-{Guid.NewGuid():N}";
        var publishAt = _Now().AddHours(1);
        var delayed = await storage.StoreScheduledMessageAsync(
            name,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = _CorrelatedMessage(correlationId),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            publishAt,
            cancellationToken: AbortToken
        );
        var normal = await storage.StoreMessageAsync(
            name,
            _CorrelatedMessage(correlationId),
            cancellationToken: AbortToken
        );
        var received = await storage.StoreReceivedMessageAsync(
            name,
            $"trace.due.{Guid.NewGuid():N}",
            _CorrelatedMessage(correlationId),
            AbortToken
        );

        // when
        var trace = await _TraceAsync(monitoring, correlationId);

        // then: a delayed row is due at its publish time, and any other row at its next retry or dispatch time
        var delayedRow = trace.Published.Single(row => row.StorageId == delayed.StorageId);
        delayedRow.Status.Should().Be(StatusName.Delayed);
        delayedRow.DueAt.Should().BeCloseTo(publishAt, TimeSpan.FromSeconds(1));
        var normalRow = trace.Published.Single(row => row.StorageId == normal.StorageId);
        normalRow.Status.Should().Be(StatusName.Scheduled);
        normalRow.DueAt.Should().Be(normal.NextRetryAt);
        var receivedRow = trace.Received.Single(row => row.StorageId == received.StorageId);
        receivedRow.Status.Should().Be(StatusName.Scheduled);
        receivedRow.DueAt.Should().Be(received.NextRetryAt);
    }

    [Fact]
    public virtual async Task should_set_the_correlation_columns_when_a_stored_row_is_redelivered()
    {
        // given: a received row stored with no correlation id, as one written before the columns existed would be
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var name = $"correlation-redeliver-{Guid.NewGuid():N}";
        var consumer = $"correlation.redeliver.{Guid.NewGuid():N}";
        var messageId = $"redeliver-{Guid.NewGuid():N}";
        var correlationId = $"c-redeliver-{Guid.NewGuid():N}";
        var causationId = $"cause-redeliver-{Guid.NewGuid():N}";
        var first = await storage.StoreReceivedMessageAsync(name, consumer, CreateMessage(messageId), AbortToken);
        // A redelivery rewrites only a row that is due, so the first attempt fails for a retry that is due now.
        await _FailReceivedAttemptAsync(storage, first, RetryDelay.Exactly(TimeSpan.Zero));
        (await _TraceAsync(monitoring, correlationId)).Received.Should().BeEmpty();

        // when: the broker redelivers it, now carrying the ids
        var second = await storage.StoreReceivedMessageAsync(
            name,
            consumer,
            _CorrelatedMessage(correlationId, causationId, messageId),
            AbortToken
        );

        // then: the same row is rewritten, and both the filter and the trace find it with its causation id
        second.StorageId.Should().Be(first.StorageId);
        var listed = await _ListByCorrelationAsync(monitoring, MessageType.Subscribe, name, correlationId);
        listed.Items.Select(static row => row.StorageId).Should().Equal(first.StorageId);
        var trace = await _TraceAsync(monitoring, correlationId);
        trace.Received.Should().ContainSingle();
        trace.Received[0].StorageId.Should().Be(first.StorageId);
        trace.Received[0].CausationId.Should().Be(causationId);
    }

    [Fact]
    public virtual async Task should_not_find_a_correlation_id_that_only_the_body_holds()
    {
        // given: a row whose body holds the header's exact text under another correlation id
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var name = $"correlation-body-{Guid.NewGuid():N}";
        var correlationId = $"c-body-{Guid.NewGuid():N}";
        var impostor = _CorrelatedMessage(
            "c-other",
            value: new Dictionary<string, string>(StringComparer.Ordinal) { [Headers.CorrelationId] = correlationId }
        );
        await storage.StoreMessageAsync(name, impostor, cancellationToken: AbortToken);

        // when
        var listed = await _ListByCorrelationAsync(monitoring, MessageType.Publish, name, correlationId);
        var trace = await _TraceAsync(monitoring, correlationId);

        // then
        listed.Items.Should().BeEmpty();
        trace.Published.Should().BeEmpty();
    }

    private static async Task<(
        string[] Variants,
        Dictionary<string, Guid> Published,
        Dictionary<string, Guid> Received
    )> _SeedOrdinalVariantsAsync(IDataStorage storage, string prefix, string name, string consumerPrefix)
    {
        string[] variants = [prefix + "C-42", prefix + "c-42", prefix + "c-42 "];
        var published = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var received = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var variant in variants)
        {
            published[variant] = (
                await storage.StoreMessageAsync(name, _CorrelatedMessage(variant), cancellationToken: AbortToken)
            ).StorageId;
            received[variant] = (
                await storage.StoreReceivedMessageAsync(
                    name,
                    $"{consumerPrefix}.{Guid.NewGuid():N}",
                    _CorrelatedMessage(variant),
                    AbortToken
                )
            ).StorageId;
        }

        return (variants, published, received);
    }

    private static ValueTask<MessageTraceResult> _TraceAsync(
        IMonitoringApi monitoring,
        string correlationId,
        int limit = 10
    ) =>
        monitoring.GetCorrelatedMessagesAsync(
            new MessageTraceQuery { CorrelationId = correlationId, Limit = limit },
            AbortToken
        );

    private static ValueTask<MessageListPage> _ListByCorrelationAsync(
        IMonitoringApi monitoring,
        MessageType messageType,
        string name,
        string correlationId
    ) =>
        monitoring.ListMessagesAsync(
            new MessageListQuery
            {
                MessageType = messageType,
                Name = name,
                CorrelationId = correlationId,
            },
            after: null,
            pageSize: 50,
            AbortToken
        );

    private static Message _CorrelatedMessage(
        string correlationId,
        string? causationId = null,
        string? messageId = null,
        object? value = null
    )
    {
        var message = CreateMessage(messageId, value: value);
        message.Headers[Headers.CorrelationId] = correlationId;

        if (causationId is not null)
        {
            message.Headers[Headers.CausationId] = causationId;
        }

        return message;
    }
}
