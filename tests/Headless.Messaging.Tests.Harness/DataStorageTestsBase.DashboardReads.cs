// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Messaging;
using Headless.Messaging.Persistence;

namespace Tests;

// The reads and chunked writes the dashboard module runs against storage. Every case filters by a name, consumer, actor,
// or fingerprint of its own, so rows other cases leave in a shared store never reach its assertions.
public abstract partial class DataStorageTestsBase
{
    [Fact]
    public virtual async Task should_page_a_keyset_list_without_gaps_or_repeats_while_rows_change_between_pages()
    {
        // given: 250 published rows of one name
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var name = $"keyset-list-{Guid.NewGuid():N}";
        List<MediumMessage> stored = [];
        for (var i = 0; i < 250; i++)
        {
            stored.Add(await storage.StoreMessageAsync(name, CreateMessage(), cancellationToken: AbortToken));
        }

        var query = new MessageListQuery { MessageType = MessageType.Publish, Name = name };
        List<Guid> seen = [];
        MessageListPosition? after = null;
        var pages = 0;

        // when: each page is read after rows not yet read change state, which moves their change marker
        do
        {
            var page = await monitoring.ListMessagesAsync(query, after, pageSize: 40, AbortToken);
            seen.AddRange(page.Items.Select(static item => item.StorageId));
            after = page.Next;
            pages++;

            foreach (var message in stored.Where(message => !seen.Contains(message.StorageId)).Take(5).ToList())
            {
                (
                    await storage.ChangePublishStateAsync(
                        message,
                        StatusName.Failed,
                        retryDelay: RetryDelay.Exactly(TimeSpan.FromMinutes(5)),
                        cancellationToken: AbortToken
                    )
                )
                    .Should()
                    .BeTrue();
            }
        } while (after is not null && pages < 20);

        // then: every original row was read exactly once
        seen.Should().OnlyHaveUniqueItems();
        seen.Should().BeEquivalentTo(stored.Select(static message => message.StorageId));
        pages.Should().Be(7);
    }

    [Fact]
    public virtual async Task should_return_the_cap_and_capped_when_a_count_exceeds_the_cap()
    {
        // given: five scheduled published rows of one name
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var name = $"capped-count-{Guid.NewGuid():N}";
        for (var i = 0; i < 5; i++)
        {
            await storage.StoreMessageAsync(name, CreateMessage(), cancellationToken: AbortToken);
        }

        var query = new MessageListQuery
        {
            MessageType = MessageType.Publish,
            Name = name,
            Status = StatusName.Scheduled,
        };

        // when
        var over = await monitoring.CountMessagesAsync(query, cap: 3, AbortToken);
        var at = await monitoring.CountMessagesAsync(query, cap: 5, AbortToken);
        var under = await monitoring.CountMessagesAsync(query, cap: 10, AbortToken);
        var terminalFailed = await monitoring.CountMessagesAsync(
            query with
            {
                Status = StatusName.Failed,
                TerminalOnly = true,
            },
            cap: 10,
            AbortToken
        );

        // then
        over.Should().Be(new MessageCount(3, Capped: true));
        at.Should().Be(new MessageCount(5, Capped: false));
        under.Should().Be(new MessageCount(5, Capped: false));
        terminalFailed.Should().Be(new MessageCount(0, Capped: false));
    }

    [Fact]
    public virtual async Task should_count_all_matching_rows_when_cap_is_int_max_value()
    {
        // given: one terminal published failure, one scheduled publish, and one terminal inbox generation
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var inboxOperations = storage.GetInboxOperationsApi();
        var publishedOperations = storage.GetPublishedOperationsApi();
        var scheduledOperations = storage.GetScheduledDeliveryOperationsApi();

        var publishedName = $"max-cap-pub-{Guid.NewGuid():N}";
        var published = await storage.StoreMessageAsync(publishedName, CreateMessage(), cancellationToken: AbortToken);
        (
            await storage.ChangePublishStateAsync(
                published,
                StatusName.Failed,
                retryDelay: null,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        var scheduledName = $"max-cap-sched-{Guid.NewGuid():N}";
        await storage.StoreScheduledMessageAsync(
            scheduledName,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            _Now().AddHours(2),
            cancellationToken: AbortToken
        );

        var consumer = $"max-cap-consumer-{Guid.NewGuid():N}";
        await _AdmitTerminalInboxAsync(storage, consumer);

        var mark = (await storage.GetLatestMessageChangeMarkerAsync(AbortToken))!.Value;
        var viewer = _Viewer();

        // when
        var messageCount = await monitoring.CountMessagesAsync(
            new MessageListQuery { MessageType = MessageType.Publish, Name = publishedName },
            cap: int.MaxValue,
            AbortToken
        );
        var inboxCount = await inboxOperations.CountAsync(
            new InboxGenerationQuery { ConsumerIdentity = consumer },
            viewer,
            cap: int.MaxValue,
            AbortToken
        );
        var scheduledCount = await scheduledOperations.CountAsync(
            new ScheduledDeliveryQuery { MessageName = scheduledName },
            viewer,
            cap: int.MaxValue,
            AbortToken
        );
        var inboxScopeCount = await inboxOperations.CountOperationScopeAsync(
            _InboxScope(MessageOperationKind.Delete, consumer, mark),
            cap: int.MaxValue,
            AbortToken
        );
        var publishedScopeCount = await publishedOperations.CountOperationScopeAsync(
            new MessageOperationScope
            {
                Kind = MessageOperationKind.Delete,
                Query = new MessageListQuery { MessageType = MessageType.Publish, Name = publishedName },
                HighWaterMark = mark,
            },
            cap: int.MaxValue,
            AbortToken
        );

        // then: every capped count returns the exact count without overflowing or reporting Capped
        messageCount.Should().Be(new MessageCount(1, Capped: false));
        inboxCount.Should().Be(new MessageCount(1, Capped: false));
        scheduledCount.Should().Be(new MessageCount(1, Capped: false));
        inboxScopeCount.Should().Be(new MessageCount(1, Capped: false));
        publishedScopeCount.Should().Be(new MessageCount(1, Capped: false));
    }

    [Fact]
    public virtual async Task should_refuse_non_positive_page_size_on_get_messages_even_when_empty()
    {
        var monitoring = GetStorage().GetMonitoringApi();
        var missingName = $"missing-page-size-{Guid.NewGuid():N}";

        foreach (var messageType in new[] { MessageType.Publish, MessageType.Subscribe })
        {
            foreach (var pageSize in new[] { 0, -1 })
            {
                var act = async () =>
                    await monitoring.GetMessagesAsync(
                        new MessageQuery
                        {
                            MessageType = messageType,
                            Name = missingName,
                            PageSize = pageSize,
                        },
                        AbortToken
                    );

                (await act.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("query");
            }
        }

        var nullAct = async () => await monitoring.GetMessagesAsync(null!, AbortToken);
        (await nullAct.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be("query");
    }

    [Fact]
    public virtual async Task should_apply_default_page_size_exact_text_case_insensitive_content_and_newest_first_order_on_get_messages()
    {
        // given: three published rows and three received rows with distinct Added timestamps and distinct content
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var scheduledOperations = storage.GetScheduledDeliveryOperationsApi();
        var suffix = Guid.NewGuid().ToString("N");
        var publishedName = $"legacy-pub-{suffix}";
        var receivedName = $"legacy-rec-{suffix}";
        var consumer = $"legacy-consumer-{suffix}";
        var scheduledName = $"legacy-sched-{suffix}";

        var pubOldest = await storage.StoreMessageAsync(
            publishedName,
            CreateMessage(value: $"OrderToken-Alpha-{suffix}"),
            cancellationToken: AbortToken
        );
        await BackdateStoredRowAsync(published: true, pubOldest.StorageId, TimeSpan.FromHours(3), null, AbortToken);

        var pubMiddle = await storage.StoreMessageAsync(
            publishedName,
            CreateMessage(value: $"OrderToken-Beta-{suffix}"),
            cancellationToken: AbortToken
        );
        await BackdateStoredRowAsync(published: true, pubMiddle.StorageId, TimeSpan.FromHours(1), null, AbortToken);

        var pubNewest = await storage.StoreMessageAsync(
            publishedName,
            CreateMessage(value: $"OrderToken-Gamma-{suffix}"),
            cancellationToken: AbortToken
        );

        var recOldest = await storage.StoreReceivedMessageAsync(
            receivedName,
            consumer,
            CreateMessage(value: $"RecvToken-Alpha-{suffix}"),
            AbortToken
        );
        await BackdateStoredRowAsync(published: false, recOldest.StorageId, TimeSpan.FromHours(3), null, AbortToken);

        var recMiddle = await storage.StoreReceivedMessageAsync(
            receivedName,
            consumer,
            CreateMessage(value: $"RecvToken-Beta-{suffix}"),
            AbortToken
        );
        await BackdateStoredRowAsync(published: false, recMiddle.StorageId, TimeSpan.FromHours(1), null, AbortToken);

        var recNewest = await storage.StoreReceivedMessageAsync(
            receivedName,
            consumer,
            CreateMessage(value: $"RecvToken-Gamma-{suffix}"),
            AbortToken
        );

        await storage.StoreScheduledMessageAsync(
            scheduledName,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            _Now().AddHours(2),
            cancellationToken: AbortToken
        );

        // when: default PageSize is used
        var publishedDefault = await monitoring.GetMessagesAsync(
            new MessageQuery { MessageType = MessageType.Publish, Name = publishedName },
            AbortToken
        );
        var receivedDefault = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Subscribe,
                Name = receivedName,
                ConsumerIdentity = consumer,
            },
            AbortToken
        );

        // then: default size is 20 and rows are ordered newest first
        publishedDefault.Size.Should().Be(20);
        publishedDefault.TotalItems.Should().Be(3);
        publishedDefault
            .Items.Select(static item => item.StorageId)
            .Should()
            .Equal(pubNewest.StorageId, pubMiddle.StorageId, pubOldest.StorageId);

        receivedDefault.Size.Should().Be(20);
        receivedDefault.TotalItems.Should().Be(3);
        receivedDefault
            .Items.Select(static item => item.StorageId)
            .Should()
            .Equal(recNewest.StorageId, recMiddle.StorageId, recOldest.StorageId);

        // paging cuts after ordering newest first
        var publishedPage0 = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Publish,
                Name = publishedName,
                CurrentPage = 0,
                PageSize = 2,
            },
            AbortToken
        );
        var publishedPage1 = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Publish,
                Name = publishedName,
                CurrentPage = 1,
                PageSize = 2,
            },
            AbortToken
        );
        publishedPage0
            .Items.Select(static item => item.StorageId)
            .Should()
            .Equal(pubNewest.StorageId, pubMiddle.StorageId);
        publishedPage1.Items.Select(static item => item.StorageId).Should().Equal(pubOldest.StorageId);

        var receivedPage0 = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Subscribe,
                Name = receivedName,
                ConsumerIdentity = consumer,
                CurrentPage = 0,
                PageSize = 2,
            },
            AbortToken
        );
        var receivedPage1 = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Subscribe,
                Name = receivedName,
                ConsumerIdentity = consumer,
                CurrentPage = 1,
                PageSize = 2,
            },
            AbortToken
        );
        receivedPage0
            .Items.Select(static item => item.StorageId)
            .Should()
            .Equal(recNewest.StorageId, recMiddle.StorageId);
        receivedPage1.Items.Select(static item => item.StorageId).Should().Equal(recOldest.StorageId);

        // trailing space on Name, ConsumerIdentity, or ScheduledDeliveryQuery.MessageName matches nothing
        (
            await monitoring.GetMessagesAsync(
                new MessageQuery { MessageType = MessageType.Publish, Name = publishedName + " " },
                AbortToken
            )
        )
            .Items.Should()
            .BeEmpty();
        (
            await monitoring.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = receivedName + " ",
                    ConsumerIdentity = consumer,
                },
                AbortToken
            )
        )
            .Items.Should()
            .BeEmpty();
        (
            await monitoring.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = receivedName,
                    ConsumerIdentity = consumer + " ",
                },
                AbortToken
            )
        )
            .Items.Should()
            .BeEmpty();
        (
            await scheduledOperations.QueryAsync(
                new ScheduledDeliveryQuery { MessageName = scheduledName + " " },
                _Viewer(),
                AbortToken
            )
        )
            .Items.Should()
            .BeEmpty();

        // content substring matches case-insensitively on both tables
        var publishedContentMatch = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Publish,
                Name = publishedName,
                Content = $"ordertoken-beta-{suffix}",
            },
            AbortToken
        );
        publishedContentMatch.Items.Should().ContainSingle().Which.StorageId.Should().Be(pubMiddle.StorageId);

        var receivedContentMatch = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Subscribe,
                Name = receivedName,
                ConsumerIdentity = consumer,
                Content = $"recvtoken-beta-{suffix}",
            },
            AbortToken
        );
        receivedContentMatch.Items.Should().ContainSingle().Which.StorageId.Should().Be(recMiddle.StorageId);
    }

    [Fact]
    public virtual async Task should_group_terminal_failures_by_fingerprint_and_consumer_bytes()
    {
        // given: two same-cause failures of one consumer, one of a second consumer, and one of a consumer whose
        // identity differs from the first only by a trailing space
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var fingerprint = $"v1:{Guid.NewGuid():N}";
        var consumer = $"groups-consumer-{Guid.NewGuid():N}";
        var other = consumer + "-other";
        var padded = consumer + " ";
        await _FailReceivedAsync(storage, consumer, fingerprint);
        await _FailReceivedAsync(storage, consumer, fingerprint);
        await _FailReceivedAsync(storage, other, fingerprint);
        await _FailReceivedAsync(storage, padded, fingerprint);

        // when
        var groups = (await monitoring.GetFailureGroupsAsync(MessageType.Subscribe, null, AbortToken))
            .Where(group => string.Equals(group.FailureFingerprint, fingerprint, StringComparison.Ordinal))
            .ToList();
        var oneConsumer = await monitoring.GetFailureGroupsAsync(MessageType.Subscribe, consumer, AbortToken);

        // then
        groups.Should().HaveCount(3);
        groups.Should().ContainSingle(group => group.ConsumerIdentity == consumer).Which.Count.Should().Be(2);
        groups.Should().ContainSingle(group => group.ConsumerIdentity == other).Which.Count.Should().Be(1);
        groups.Should().ContainSingle(group => group.ConsumerIdentity == padded).Which.Count.Should().Be(1);
        groups.Should().OnlyContain(group => group.MessageType == MessageType.Subscribe);
        oneConsumer.Should().ContainSingle();
        oneConsumer[0].ConsumerIdentity.Should().Be(consumer);
        oneConsumer[0].Count.Should().Be(2);
    }

    [Fact]
    public virtual async Task should_group_published_failures_by_fingerprint_without_a_consumer()
    {
        // given: two published failures with one cause and one still waiting for a retry
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var fingerprint = $"v1:{Guid.NewGuid():N}";
        var name = $"groups-published-{Guid.NewGuid():N}";
        var ids = new Guid[3];
        for (var i = 0; i < 3; i++)
        {
            var message = await storage.StoreMessageAsync(name, CreateMessage(), cancellationToken: AbortToken);
            ids[i] = message.StorageId;
            message.FailureFingerprint = fingerprint;
            message.ExceptionInfo = "broker refused";
            (
                await storage.ChangePublishStateAsync(
                    message,
                    StatusName.Failed,
                    retryDelay: i == 2 ? RetryDelay.Exactly(TimeSpan.FromMinutes(5)) : null,
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .BeTrue();
        }

        // when
        var groups = (await monitoring.GetFailureGroupsAsync(MessageType.Publish, null, AbortToken))
            .Where(group => string.Equals(group.FailureFingerprint, fingerprint, StringComparison.Ordinal))
            .ToList();

        // then: the failure with a retry pending has not ended, so it is not grouped
        groups.Should().ContainSingle();
        groups[0].Count.Should().Be(2);
        groups[0].ConsumerIdentity.Should().BeNull();
        groups[0].MessageType.Should().Be(MessageType.Publish);

        if (monitoring is IStorageIdMonitoringApi exact)
        {
            var views = await exact.GetMessageViewsAsync(
                MessageType.Publish,
                [ids[0], ids[2], Guid.NewGuid()],
                AbortToken
            );
            views.Select(static row => row.View.StorageId).Should().BeEquivalentTo([ids[0], ids[2]]);
            views
                .Should()
                .OnlyContain(row =>
                    row.View.Name == name
                    && row.View.Content == null
                    && row.View.FailureFingerprint == fingerprint
                    && row.ExceptionInfo == "broker refused"
                );
        }
    }

    [Fact]
    public virtual async Task should_freeze_an_operation_scope_at_its_high_water_mark_and_never_re_execute_a_message_twice()
    {
        // given: two terminal failures of one consumer, then the mark the operator confirmed at, then a third failure
        var storage = GetStorage();
        var operations = storage.GetInboxOperationsApi();
        var consumer = $"scope-consumer-{Guid.NewGuid():N}";
        var first = await _AdmitTerminalInboxAsync(storage, consumer);
        var second = await _AdmitTerminalInboxAsync(storage, consumer);
        var mark = await _SeedMarkerBeforeNowAsync(published: false, first.StorageId, second.StorageId);
        var late = await _AdmitTerminalInboxAsync(storage, consumer);
        var scope = _InboxScope(MessageOperationKind.ReExecute, consumer, mark);

        // when: the Operation runs in chunks of one
        var count = await operations.CountOperationScopeAsync(scope, cancellationToken: AbortToken);
        var targets = await _ReadWholeScopeAsync(operations, scope, chunkSize: 1);
        List<InboxOperationResult> applied = [];
        foreach (var target in targets)
        {
            applied.Add(await operations.ForceReprocessAsync(_OperatorRequest(target, "operator-a"), AbortToken));
        }

        // then: the scope held the two failures from before the mark, and both were re-executed
        count.Should().Be(new MessageCount(2, Capped: false));
        targets
            .Select(static target => target.IncarnationId)
            .Should()
            .BeEquivalentTo([first.InboxGeneration!.IncarnationId, second.InboxGeneration!.IncarnationId]);
        targets.Should().NotContain(target => target.IncarnationId == late.InboxGeneration!.IncarnationId);
        applied.Should().OnlyContain(static result => result.Outcome == InboxOperationOutcome.Applied);

        // when: the children fail again, and the same Operation and a newly confirmed one read their scopes
        var parents = new[] { first, second }.ToDictionary(static message => message.InboxGeneration!.IncarnationId);
        foreach (var result in applied)
        {
            await _FailChildAsync(storage, result, parents[result.ExpectedIncarnationId]);
        }

        var rerun = await _ReadWholeScopeAsync(operations, scope, chunkSize: 10);
        var nextMark = (await storage.GetLatestMessageChangeMarkerAsync(AbortToken))!.Value;
        var next = await _ReadWholeScopeAsync(operations, scope with { HighWaterMark = nextMark }, chunkSize: 10);

        // then: running the Operation again touches nothing; the next Operation sees the children and the late
        // failure, never a generation the first one already re-executed
        rerun.Should().BeEmpty();
        next.Select(static target => target.IncarnationId)
            .Should()
            .BeEquivalentTo(
                applied
                    .Select(static result => result.ChildIncarnationId!.Value)
                    .Append(late.InboxGeneration!.IncarnationId)
            );
    }

    [Fact]
    public virtual async Task should_refuse_a_chunk_write_over_a_generation_another_node_already_re_executed()
    {
        // given: one node and another both read the same chunk
        var storage = GetStorage();
        var operations = storage.GetInboxOperationsApi();
        var consumer = $"scope-race-{Guid.NewGuid():N}";
        await _AdmitTerminalInboxAsync(storage, consumer);
        var scope = _InboxScope(
            MessageOperationKind.ReExecute,
            consumer,
            (await storage.GetLatestMessageChangeMarkerAsync(AbortToken))!.Value
        );
        var chunk = await operations.ReadOperationScopeAsync(scope, afterId: null, chunkSize: 10, AbortToken);
        var target = chunk.Targets.Should().ContainSingle().Which;

        // when: each node writes the target under its own operation id
        var winner = await operations.ForceReprocessAsync(_OperatorRequest(target, "node-a"), AbortToken);
        var loser = await operations.ForceReprocessAsync(_OperatorRequest(target, "node-b"), AbortToken);

        // then: the second write is a refusal of a row that already moved on, not a failure
        winner.Outcome.Should().Be(InboxOperationOutcome.Applied);
        loser.Outcome.Should().Be(InboxOperationOutcome.StateConflict);
        loser.ChildIncarnationId.Should().BeNull();
        chunk.Next.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_leave_a_held_generation_out_of_a_delete_scope()
    {
        // given: two terminal generations, one of them held
        var storage = GetStorage();
        var operations = storage.GetInboxOperationsApi();
        var consumer = $"scope-delete-{Guid.NewGuid():N}";
        var kept = await _AdmitTerminalInboxAsync(storage, consumer);
        var deletable = await _AdmitTerminalInboxAsync(storage, consumer);
        (await operations.HoldAsync(_InboxOpRequest(kept, "operator-hold", "keep for audit"), AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);
        var scope = _InboxScope(
            MessageOperationKind.Delete,
            consumer,
            (await storage.GetLatestMessageChangeMarkerAsync(AbortToken))!.Value
        );

        // when
        var targets = await _ReadWholeScopeAsync(operations, scope, chunkSize: 10);

        // then
        targets.Should().ContainSingle().Which.IncarnationId.Should().Be(deletable.InboxGeneration!.IncarnationId);
    }

    [Fact]
    public virtual async Task should_read_the_ledger_newest_first_filtered_by_actor_including_refused_interventions()
    {
        // given: one operator's applied hold, then a refused repeat of it, and another operator's hold
        var storage = GetStorage();
        var operations = storage.GetInboxOperationsApi();
        var actor = $"ledger-{Guid.NewGuid():N}";
        var generation = await _AdmitTerminalInboxAsync(storage, $"ledger-consumer-{Guid.NewGuid():N}");
        var other = await _AdmitTerminalInboxAsync(storage, $"ledger-consumer-{Guid.NewGuid():N}");
        var request = _InboxOpRequest(generation, actor, "hold for review");
        var applied = await operations.HoldAsync(request, AbortToken);
        var refused = await operations.HoldAsync(request with { OperationId = Guid.NewGuid() }, AbortToken);
        await operations.HoldAsync(_InboxOpRequest(other, actor + "-other", "hold for review"), AbortToken);
        var viewer = _Viewer();

        // when
        var ledger = await operations.QueryReceiptsAsync(
            new MessagingOperationReceiptQuery { Actor = actor, TargetKind = MessagingOperationTargetKind.Inbox },
            viewer,
            AbortToken
        );
        var firstPage = await operations.QueryReceiptsAsync(
            new MessagingOperationReceiptQuery { Actor = actor, Limit = 1 },
            viewer,
            AbortToken
        );
        var secondPage = await operations.QueryReceiptsAsync(
            new MessagingOperationReceiptQuery
            {
                Actor = actor,
                Limit = 1,
                After = firstPage.Next,
            },
            viewer,
            AbortToken
        );
        var scheduledOnly = await operations.QueryReceiptsAsync(
            new MessagingOperationReceiptQuery
            {
                Actor = actor,
                TargetKind = MessagingOperationTargetKind.ScheduledDelivery,
            },
            viewer,
            AbortToken
        );

        // then: both of the operator's interventions are in the ledger, the refused one included, newest first, and
        // paging one receipt at a time returns the same receipts in the same order
        applied.Outcome.Should().Be(InboxOperationOutcome.Applied);
        refused.Outcome.Should().Be(InboxOperationOutcome.StateConflict);
        ledger
            .Items.Select(static receipt => receipt.OperationId)
            .Should()
            .BeEquivalentTo([applied.OperationId, refused.OperationId]);
        ledger.Items.Should().BeInDescendingOrder(static receipt => receipt.CreatedAt);
        ledger
            .Items.Should()
            .ContainSingle(receipt => receipt.OperationId == refused.OperationId)
            .Which.Outcome.Should()
            .Be(InboxOperationOutcome.StateConflict);
        var appliedReceipt = ledger
            .Items.Should()
            .ContainSingle(receipt => receipt.OperationId == applied.OperationId)
            .Which;
        appliedReceipt.Outcome.Should().Be(InboxOperationOutcome.Applied);
        appliedReceipt.IncarnationId.Should().Be(generation.InboxGeneration!.IncarnationId);
        appliedReceipt.Reason.Should().Be("hold for review");
        ledger.Items.Should().OnlyContain(receipt => receipt.Actor == actor);
        ledger.Items.Should().OnlyContain(static receipt => receipt.OperationType == MessagingOperationType.Hold);
        ledger.Items.Should().OnlyContain(static receipt => receipt.TargetKind == MessagingOperationTargetKind.Inbox);
        ledger
            .Items.Should()
            .OnlyContain(static receipt => receipt.OutboxName == null, "inbox rows are never in an outbox");
        ledger.Next.Should().BeNull();
        firstPage.Items.Should().ContainSingle().Which.OperationId.Should().Be(ledger.Items[0].OperationId);
        firstPage.Next.Should().NotBeNull();
        secondPage.Items.Should().ContainSingle().Which.OperationId.Should().Be(ledger.Items[1].OperationId);
        secondPage.Next.Should().BeNull();
        scheduledOnly.Items.Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_accept_an_empty_reason_for_a_single_hold_and_store_it_as_null()
    {
        // given
        var storage = GetStorage();
        var operations = storage.GetInboxOperationsApi();
        var actor = $"no-reason-{Guid.NewGuid():N}";
        var generation = await _AdmitTerminalInboxAsync(storage, $"no-reason-consumer-{Guid.NewGuid():N}");
        var request = _InboxOpRequest(generation, actor, "   ");

        // when
        var result = await operations.HoldAsync(request, AbortToken);
        var replay = await operations.HoldAsync(request with { Reason = "" }, AbortToken);

        // then: the hold applies, the row, the receipt, and a replay all carry no reason
        result.Outcome.Should().Be(InboxOperationOutcome.Applied);
        result.Reason.Should().BeNull();
        replay.IsReplay.Should().BeTrue();
        replay.Outcome.Should().Be(InboxOperationOutcome.Applied);
        var view = await operations.QueryAsync(
            new InboxGenerationQuery { IncarnationId = generation.InboxGeneration!.IncarnationId },
            _Viewer(),
            AbortToken
        );
        view.Items.Should().ContainSingle().Which.IsHeld.Should().BeTrue();
        view.Items[0].HoldReason.Should().BeNull();
        if (storage.GetMonitoringApi() is IStorageIdMonitoringApi exact)
        {
            var rows = await exact.GetMessageViewsAsync(MessageType.Subscribe, [generation.StorageId], AbortToken);
            var held = rows.Should().ContainSingle().Which.View;
            held.IsHeld.Should().BeTrue();
            held.IncarnationId.Should().Be(generation.InboxGeneration.IncarnationId);
        }

        var ledger = await operations.QueryReceiptsAsync(
            new MessagingOperationReceiptQuery { Actor = actor },
            _Viewer(),
            AbortToken
        );
        ledger.Items.Should().ContainSingle().Which.Reason.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_read_every_generation_of_one_message_by_its_id_and_name_the_replays_parent()
    {
        // given: a terminal generation re-executed once, and another message of the same consumer
        var storage = GetStorage();
        var operations = storage.GetInboxOperationsApi();
        var consumer = $"generations-consumer-{Guid.NewGuid():N}";
        var original = await _AdmitTerminalInboxAsync(storage, consumer);
        await _AdmitTerminalInboxAsync(storage, consumer);
        var replay = await operations.ForceReprocessAsync(
            _InboxOpRequest(original, "generations-operator", reason: null),
            AbortToken
        );
        replay.Outcome.Should().Be(InboxOperationOutcome.Applied);
        var messageId = original.InboxKey!.MessageId;

        // when
        var generations = await operations.QueryAsync(
            new InboxGenerationQuery { MessageId = messageId, ConsumerIdentity = consumer },
            _Viewer(),
            AbortToken
        );
        var padded = await operations.QueryAsync(
            new InboxGenerationQuery { MessageId = messageId + " ", ConsumerIdentity = consumer },
            _Viewer(),
            AbortToken
        );

        // then: the original and its replay, which names the original as its parent; an id one space longer is
        // another message
        generations.Items.Should().HaveCount(2);
        generations.Items.Should().OnlyContain(item => item.MessageId == messageId);
        var first = generations.Items.Should().ContainSingle(item => item.ReplayParentIncarnationId == null).Which;
        first.IncarnationId.Should().Be(original.InboxGeneration!.IncarnationId);
        first.IsCurrentGeneration.Should().BeFalse();
        var second = generations.Items.Should().ContainSingle(item => item.ReplayParentIncarnationId != null).Which;
        second.IncarnationId.Should().Be(replay.ChildIncarnationId!.Value);
        second.ReplayParentIncarnationId.Should().Be(original.InboxGeneration.IncarnationId);
        second.Generation.Should().Be(replay.ChildGeneration!.Value);
        second.IsCurrentGeneration.Should().BeTrue();
        padded.Items.Should().BeEmpty();
    }

    [Fact]
    public virtual async Task should_serve_reads_to_a_viewer_without_a_named_operator_and_refuse_its_writes()
    {
        // given: a held generation, and a viewer authenticated without an operator name
        var storage = GetStorage();
        var operations = storage.GetInboxOperationsApi();
        var consumer = $"viewer-consumer-{Guid.NewGuid():N}";
        var held = await _AdmitTerminalInboxAsync(storage, consumer);
        var free = await _AdmitTerminalInboxAsync(storage, consumer);
        (await operations.HoldAsync(_InboxOpRequest(held, "viewer-test-operator", reason: null), AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);
        var viewer = _Viewer();
        var scheduledApi = storage.GetScheduledDeliveryOperationsApi();

        // when
        var heldCount = await operations.CountAsync(
            new InboxGenerationQuery { ConsumerIdentity = consumer, IsHeld = true },
            viewer,
            cancellationToken: AbortToken
        );
        var heldList = await storage
            .GetMonitoringApi()
            .CountMessagesAsync(
                new MessageListQuery
                {
                    MessageType = MessageType.Subscribe,
                    ConsumerIdentity = consumer,
                    IsHeld = true,
                },
                cancellationToken: AbortToken
            );
        var scheduled = await scheduledApi.QueryAsync(
            new ScheduledDeliveryQuery { MessageName = consumer },
            viewer,
            AbortToken
        );
        var scheduledCount = await scheduledApi.CountAsync(
            new ScheduledDeliveryQuery { MessageName = consumer },
            viewer,
            cancellationToken: AbortToken
        );
        var write = async () =>
            await operations.HoldAsync(
                new InboxOperationRequest(
                    Guid.NewGuid(),
                    free.InboxGeneration!.IncarnationId,
                    StatusName.Failed,
                    "viewer tries to hold",
                    viewer
                ),
                AbortToken
            );

        // then
        heldCount.Should().Be(new MessageCount(1, Capped: false));
        heldList.Should().Be(new MessageCount(1, Capped: false));
        scheduled.Items.Should().BeEmpty();
        scheduledCount.Should().Be(new MessageCount(0, Capped: false));
        await write.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    private static MessageOperationScope _InboxScope(
        MessageOperationKind kind,
        string consumer,
        DateTimeOffset highWaterMark
    ) =>
        new()
        {
            Kind = kind,
            Query = new MessageListQuery { MessageType = MessageType.Subscribe, ConsumerIdentity = consumer },
            HighWaterMark = highWaterMark,
        };

    private static InboxOperationRequest _InboxOpRequest(MediumMessage generation, string actor, string? reason) =>
        new(Guid.NewGuid(), generation.InboxGeneration!.IncarnationId, StatusName.Failed, reason, _Operator(actor));

    private static async Task _FailReceivedAsync(IDataStorage storage, string consumer, string fingerprint)
    {
        var message = await storage.StoreReceivedMessageAsync("groups", consumer, CreateMessage(), AbortToken);
        message.FailureFingerprint = fingerprint;
        message.ExceptionInfo = "consumer failed";
        (
            await storage.ChangeReceiveStateAsync(
                message,
                StatusName.Failed,
                retryDelay: null,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    private static async Task<MediumMessage> _AdmitTerminalInboxAsync(
        IDataStorage storage,
        string consumer,
        Message? message = null
    )
    {
        var admitted = await _AdmitInboxAsync(
            storage,
            message ?? CreateMessage($"scope-{Guid.NewGuid():N}", "orders.created"),
            consumerIdentity: consumer
        );
        admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        await _CompleteInboxForReplayAsync(storage, admitted.Message);

        return admitted.Message;
    }

    private static async Task _FailChildAsync(IDataStorage storage, InboxOperationResult result, MediumMessage parent)
    {
        var stored = await storage.GetMonitoringApi().GetReceivedMessageAsync(result.ChildStorageId!.Value, AbortToken);
        stored.Should().NotBeNull();

        // A fresh envelope, as a dispatcher holds one: the in-memory store returns its own row, which the attempt
        // write compares against.
        var child = new MediumMessage
        {
            StorageId = stored!.StorageId,
            Origin = stored.Origin,
            Content = stored.Content,
            Lane = stored.Lane,
            InboxKey = parent.InboxKey! with { Generation = result.ChildGeneration!.Value },
            InboxGeneration = new InboxGeneration(result.ChildGeneration.Value, result.ChildIncarnationId!.Value),
        };
        await _CompleteInboxForReplayAsync(storage, child);
    }

    [Fact]
    public virtual async Task should_refuse_undefined_lane_on_monitoring_and_operation_queries()
    {
        var storage = GetStorage();
        var monitoring = storage.GetMonitoringApi();
        var publishedOps = storage.GetPublishedOperationsApi();
        var invalidLane = (MessageLane)99;
        var publishedScope = new MessageOperationScope
        {
            Kind = MessageOperationKind.Delete,
            Query = new MessageListQuery { MessageType = MessageType.Publish, Lane = invalidLane },
            HighWaterMark = DateTimeOffset.UnixEpoch,
        };

        var getPublishedAct = async () =>
            await monitoring.GetMessagesAsync(
                new MessageQuery { MessageType = MessageType.Publish, Lane = invalidLane },
                AbortToken
            );
        var getReceivedAct = async () =>
            await monitoring.GetMessagesAsync(
                new MessageQuery { MessageType = MessageType.Subscribe, Lane = invalidLane },
                AbortToken
            );
        var listPublishedAct = async () =>
            await monitoring.ListMessagesAsync(
                new MessageListQuery { MessageType = MessageType.Publish, Lane = invalidLane },
                after: null,
                pageSize: 10,
                AbortToken
            );
        var listReceivedAct = async () =>
            await monitoring.ListMessagesAsync(
                new MessageListQuery { MessageType = MessageType.Subscribe, Lane = invalidLane },
                after: null,
                pageSize: 10,
                AbortToken
            );
        var countPublishedAct = async () =>
            await monitoring.CountMessagesAsync(
                new MessageListQuery { MessageType = MessageType.Publish, Lane = invalidLane },
                cancellationToken: AbortToken
            );
        var countReceivedAct = async () =>
            await monitoring.CountMessagesAsync(
                new MessageListQuery { MessageType = MessageType.Subscribe, Lane = invalidLane },
                cancellationToken: AbortToken
            );
        var publishedScopeCountAct = async () =>
            await publishedOps.CountOperationScopeAsync(publishedScope, cancellationToken: AbortToken);
        var publishedScopeReadAct = async () =>
            await publishedOps.ReadOperationScopeAsync(publishedScope, afterId: null, chunkSize: 10, AbortToken);

        await getPublishedAct.Should().ThrowAsync<InvalidOperationException>();
        await getReceivedAct.Should().ThrowAsync<InvalidOperationException>();
        await listPublishedAct.Should().ThrowAsync<InvalidOperationException>();
        await listReceivedAct.Should().ThrowAsync<InvalidOperationException>();
        await countPublishedAct.Should().ThrowAsync<InvalidOperationException>();
        await countReceivedAct.Should().ThrowAsync<InvalidOperationException>();
        await publishedScopeCountAct.Should().ThrowAsync<InvalidOperationException>();
        await publishedScopeReadAct.Should().ThrowAsync<InvalidOperationException>();
    }

    private static Task<List<MessageOperationTarget>> _ReadWholeScopeAsync(
        IInboxOperationsApi operations,
        MessageOperationScope scope,
        int chunkSize
    ) => _ReadWholeChunksAsync(after => operations.ReadOperationScopeAsync(scope, after, chunkSize, AbortToken));

    private static async Task<List<MessageOperationTarget>> _ReadWholeChunksAsync(
        Func<Guid?, ValueTask<MessageOperationChunk>> readChunkAsync
    )
    {
        List<MessageOperationTarget> targets = [];
        Guid? after = null;
        for (var chunks = 0; chunks < 50; chunks++)
        {
            var chunk = await readChunkAsync(after);
            targets.AddRange(chunk.Targets);
            if (chunk.Next is not { } next)
            {
                break;
            }

            after = next;
        }

        return targets;
    }

    private static InboxOperationRequest _OperatorRequest(MessageOperationTarget target, string actor) =>
        new(Guid.NewGuid(), target.IncarnationId, target.Status, "bulk re-execute", _Operator(actor));

    private static OperatorAuthorizationContext _Operator(string actor) =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, actor)], authenticationType: "test")));

    // Authenticated, but with no name a write could record as the operator.
    private static OperatorAuthorizationContext _Viewer() =>
        new(new ClaimsPrincipal(new ClaimsIdentity(authenticationType: "test")));
}
