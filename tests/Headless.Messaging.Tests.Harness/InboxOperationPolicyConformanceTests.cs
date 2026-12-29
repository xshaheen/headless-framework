// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public abstract class InboxOperationPolicyConformanceTests : TestBase
{
    protected abstract void ConfigureStorage(MessagingSetupBuilder setup);

    protected virtual TimeProvider CreateHistoryClock() => TimeProvider.System;

    protected abstract Task AgeHistoryAsync(ServiceProvider provider, TimeSpan age);

    protected abstract Task ExpireGenerationAsync(ServiceProvider provider, Guid storageId);

    [Fact]
    public async Task should_bound_concurrent_history_deletions_and_preserve_references()
    {
        await using var provider = _CreateProvider(CreateHistoryClock());
        var storage = await _InitStorageAsync(provider);
        for (var i = 0; i < 4; i++)
        {
            await storage.GetInboxOperationsApi().HoldAsync(_Request(Guid.NewGuid(), StatusName.Succeeded), AbortToken);
        }

        await AgeHistoryAsync(provider, TimeSpan.FromDays(100));
        var cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        var audits = await Task.WhenAll(
            storage.DeleteExpiredInboxAuditsAsync(cutoffs, 2, AbortToken).AsTask(),
            storage.DeleteExpiredInboxAuditsAsync(cutoffs, 2, AbortToken).AsTask()
        );
        audits.Should().OnlyContain(count => count >= 0 && count <= 2);
        audits.Sum().Should().Be(4);
        var receipts = await Task.WhenAll(
            storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 2, AbortToken).AsTask(),
            storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 2, AbortToken).AsTask()
        );
        receipts.Should().OnlyContain(count => count >= 0 && count <= 2);
        var remainder = await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 4, AbortToken);
        (receipts.Sum() + remainder).Should().Be(4);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 4, AbortToken)).Should().Be(0);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 4, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_reclaim_operator_history_without_releasing_hold()
    {
        await using var provider = _CreateProvider(CreateHistoryClock());
        var storage = await _InitStorageAsync(provider);
        var options = provider.GetRequiredService<IOptions<MessagingOptions>>().Value;
        var message = await _AdmitSucceededAsync(storage, MessageLane.Bus);
        var operations = storage.GetInboxOperationsApi();
        var request = _Request(message.InboxGeneration!.IncarnationId, StatusName.Succeeded);
        await _AssertOutcomeAsync(operations.HoldAsync(request, AbortToken), InboxOperationOutcome.Applied);
        await AgeHistoryAsync(provider, TimeSpan.FromDays(31));
        var cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().Be(0);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 10, AbortToken)).Should().Be(0);
        (await operations.HoldAsync(request, AbortToken)).IsReplay.Should().BeTrue();

        options.InboxOperatorAuditRetention = TimeSpan.FromDays(20);
        cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 10, AbortToken)).Should().Be(1);
        options.InboxOperatorReceiptRetention = TimeSpan.FromDays(40);
        cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().Be(0);
        options.InboxOperatorReceiptRetention = TimeSpan.FromDays(30);
        cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().Be(1);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().Be(0);
        options.InboxOperatorAuditRetention = TimeSpan.FromDays(90);
        var evaluated = await operations.HoldAsync(request, AbortToken);
        evaluated.IsReplay.Should().BeFalse();
        evaluated.Outcome.Should().Be(InboxOperationOutcome.StateConflict);
        (await _QueryGenerationAsync(operations, request.ExpectedIncarnationId))
            .Items.Should()
            .ContainSingle()
            .Which.IsHeld.Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_skip_pinned_receipt_before_applying_history_batch_limit()
    {
        await using var provider = _CreateProvider(CreateHistoryClock());
        var storage = await _InitStorageAsync(provider);
        var operations = storage.GetInboxOperationsApi();
        var pinned = _Request(Guid.NewGuid(), StatusName.Succeeded);
        await operations.HoldAsync(pinned, AbortToken);
        await AgeHistoryAsync(provider, TimeSpan.FromDays(1));
        var collectible = _Request(Guid.NewGuid(), StatusName.Succeeded);
        await operations.HoldAsync(collectible, AbortToken);
        await AgeHistoryAsync(provider, TimeSpan.FromDays(100));
        var cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 1, AbortToken)).Should().Be(1);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 1, AbortToken)).Should().Be(1);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 1, AbortToken)).Should().Be(0);
        await _AssertOutcomeAsync(
            operations.HoldAsync(pinned with { Reason = "conflicting reuse" }, AbortToken),
            InboxOperationOutcome.OperationConflict
        );
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1, AbortToken)).Should().Be(1);
        (await operations.HoldAsync(collectible, AbortToken)).IsReplay.Should().BeFalse();
        (await operations.HoldAsync(pinned, AbortToken)).IsReplay.Should().BeTrue();
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1, AbortToken)).Should().Be(0);
        await AgeHistoryAsync(provider, TimeSpan.FromDays(100));
        cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 10, AbortToken)).Should().Be(2);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().Be(2);
    }

    [Fact]
    public async Task should_reclaim_cleanup_history_using_independent_retention_options()
    {
        await using var provider = _CreateProvider(CreateHistoryClock());
        var tableNames = provider.GetRequiredService<IStorageTableNames>();
        var storage = await _InitStorageAsync(provider);
        var options = provider.GetRequiredService<IOptions<MessagingOptions>>().Value;
        var message = await _AdmitSucceededAsync(storage, MessageLane.Bus);
        await ExpireGenerationAsync(provider, message.StorageId);
        (await storage.DeleteExpiresAsync(tableNames.GetReceivedTableName(), DateTimeOffset.MaxValue, 10, AbortToken))
            .Should()
            .Be(1);
        await AgeHistoryAsync(provider, TimeSpan.FromDays(8));
        options.InboxCleanupAuditRetention = TimeSpan.FromDays(10);
        var cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 10, AbortToken)).Should().Be(0);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().Be(0);
        options.InboxCleanupAuditRetention = TimeSpan.FromDays(7);
        options.InboxCleanupReceiptRetention = TimeSpan.FromDays(10);
        cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 10, AbortToken)).Should().Be(1);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().Be(0);
        options.InboxCleanupReceiptRetention = TimeSpan.FromDays(7);
        cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().Be(1);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 10, AbortToken)).Should().Be(0);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 10, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_cancel_history_storage_operations()
    {
        await using var provider = _CreateProvider(CreateHistoryClock());
        var storage = await _InitStorageAsync(provider);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var snapshot = async () => await storage.GetInboxHistoryRetentionCutoffsAsync(cancelled.Token);
        var audits = async () => await storage.DeleteExpiredInboxAuditsAsync(default, 1, cancelled.Token);
        var receipts = async () => await storage.DeleteExpiredInboxReceiptsAsync(default, 1, cancelled.Token);
        await snapshot.Should().ThrowAsync<OperationCanceledException>();
        await audits.Should().ThrowAsync<OperationCanceledException>();
        await receipts.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(MessageLane.Bus, false)]
    [InlineData(MessageLane.Bus, true)]
    [InlineData(MessageLane.Queue, false)]
    [InlineData(MessageLane.Queue, true)]
    public async Task should_preserve_operation_outcomes_through_inbox_lifecycle(MessageLane lane, bool orphaned)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var operations = storage.GetInboxOperationsApi();
        var message = await _AdmitAsync(storage, lane);
        var incarnation = message.InboxGeneration!.IncarnationId;

        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(Guid.NewGuid(), StatusName.Failed), AbortToken),
            InboxOperationOutcome.NotFound
        );
        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.StateConflict
        );
        await _LeaseAsync(storage, message);
        if (orphaned)
        {
            // Deferral releases the claim, so re-lease to keep an orphan under a live execution claim.
            (await storage.DeferReceivedInboxOrphanAsync(message, AbortToken)).Should().BeTrue();
            await _LeaseAsync(storage, message);
        }

        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Active
        );
        (
            await storage.ChangeReceiveStateAsync(
                message,
                StatusName.Failed,
                retryDelay: RetryDelay.Exactly(TimeSpan.FromHours(1)),
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();
        await _AssertOutcomeAsync(
            operations.ForceReprocessAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.Active,
            "scheduled retries remain active even when orphaned"
        );

        await _LeaseAsync(storage, message);
        (await storage.ChangeReceiveStateAsync(message, StatusName.Failed, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        (await _QueryGenerationAsync(operations, incarnation))
            .Items.Should()
            .ContainSingle()
            .Which.IsOrphaned.Should()
            .Be(orphaned);
        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Succeeded), AbortToken),
            InboxOperationOutcome.StateConflict
        );
        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.Applied
        );
        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.StateConflict
        );
        await _AssertOutcomeAsync(
            operations.PurgeAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.Held
        );

        var replay = await operations.ForceReprocessAsync(_Request(incarnation, StatusName.Failed), AbortToken);
        replay.Outcome.Should().Be(InboxOperationOutcome.Applied, "a hold currently blocks purge, not force-reprocess");
        replay.ChildGeneration.Should().Be(1);
        await _AssertOutcomeAsync(
            operations.ForceReprocessAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.StateConflict
        );
        await _AssertOutcomeAsync(
            operations.ReleaseHoldAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.Applied
        );
        await _AssertOutcomeAsync(
            operations.ReleaseHoldAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.StateConflict
        );
        await _AssertOutcomeAsync(
            operations.PurgeAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.Applied
        );
        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.NotFound
        );
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_reject_generation_overflow_without_blocking_hold(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var message = await _AdmitSucceededAsync(storage, lane, long.MaxValue);
        var operations = storage.GetInboxOperationsApi();
        var incarnation = message.InboxGeneration!.IncarnationId;
        await _AssertOutcomeAsync(
            operations.ForceReprocessAsync(_Request(incarnation, StatusName.Succeeded), AbortToken),
            InboxOperationOutcome.StateConflict
        );
        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Succeeded), AbortToken),
            InboxOperationOutcome.Applied
        );
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_hold_unclaimed_scheduled_orphan(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var message = await _AdmitOrphanAsync(storage, lane);

        await _AssertOutcomeAsync(
            storage
                .GetInboxOperationsApi()
                .HoldAsync(_Request(message.InboxGeneration!.IncarnationId, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Applied
        );
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_release_and_purge_unclaimed_orphan_with_scheduled_retry(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var message = await _AdmitOrphanAsync(storage, lane);
        var operations = storage.GetInboxOperationsApi();
        var incarnation = message.InboxGeneration!.IncarnationId;

        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(Guid.NewGuid(), StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.NotFound
        );
        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Failed), AbortToken),
            InboxOperationOutcome.StateConflict
        );
        await _AssertOutcomeAsync(
            operations.ForceReprocessAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Active
        );
        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Applied
        );
        await _AssertOutcomeAsync(
            operations.PurgeAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Held
        );
        await _AssertOutcomeAsync(
            operations.ReleaseHoldAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Applied
        );
        await _AssertOutcomeAsync(
            operations.PurgeAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Applied
        );
        (
            await storage.LeaseReceiveAndReserveAttemptAsync(
                message,
                TimeSpan.FromMinutes(5),
                message.InlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (await storage.ConfirmReceivedInboxRoutableAsync(message, AbortToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(MessageLane.Bus, false)]
    [InlineData(MessageLane.Bus, true)]
    [InlineData(MessageLane.Queue, false)]
    [InlineData(MessageLane.Queue, true)]
    public async Task should_block_orphan_operations_during_live_claim(MessageLane lane, bool held)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var message = await _AdmitOrphanAsync(storage, lane);
        var operations = storage.GetInboxOperationsApi();
        var incarnation = message.InboxGeneration!.IncarnationId;
        if (held)
        {
            await _AssertOutcomeAsync(
                operations.HoldAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
                InboxOperationOutcome.Applied
            );
        }

        await _LeaseAsync(storage, message);

        await _AssertOutcomeAsync(
            operations.HoldAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Active
        );
        await _AssertOutcomeAsync(
            operations.ReleaseHoldAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Active
        );
        await _AssertOutcomeAsync(
            operations.PurgeAsync(_Request(incarnation, StatusName.Scheduled), AbortToken),
            InboxOperationOutcome.Active
        );
        (await storage.ConfirmReceivedInboxRoutableAsync(message, AbortToken)).Should().BeTrue();
        (await storage.ChangeReceiveStateAsync(message, StatusName.Succeeded, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        var result = await _QueryGenerationAsync(operations, incarnation);
        result.Items.Should().ContainSingle().Which.IsHeld.Should().Be(held);
        result.Items.Single().IsOrphaned.Should().BeFalse();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_allow_exactly_one_recovery_claim_or_purge(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        for (var iteration = 0; iteration < 12; iteration++)
        {
            var message = await _AdmitOrphanAsync(storage, lane);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var claim = Task.Run(
                async () =>
                {
                    await start.Task.Bounded();
                    return await storage.LeaseReceiveAndReserveAttemptAsync(
                        message,
                        TimeSpan.FromMinutes(5),
                        message.InlineAttempts,
                        AbortToken
                    );
                },
                AbortToken
            );
            var purge = Task.Run(
                async () =>
                {
                    await start.Task.Bounded();
                    return await storage
                        .GetInboxOperationsApi()
                        .PurgeAsync(_Request(message.InboxGeneration!.IncarnationId, StatusName.Scheduled), AbortToken);
                },
                AbortToken
            );
            start.SetResult();
            await _AssertRecoveryPurgeAsync(storage, message, claim, purge);
        }
    }

    protected static async Task _AssertRecoveryPurgeAsync(
        IDataStorage storage,
        MediumMessage message,
        Task<bool> claim,
        Task<InboxOperationResult> purge
    )
    {
        var claimed = await claim.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
        var purged = await purge.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
        purged.Outcome.Should().Be(claimed ? InboxOperationOutcome.Active : InboxOperationOutcome.Applied);
        (await storage.ConfirmReceivedInboxRoutableAsync(message, AbortToken)).Should().Be(claimed);
        var rows = await _QueryGenerationAsync(storage.GetInboxOperationsApi(), message.InboxGeneration!.IncarnationId);
        rows.Items.Should().HaveCount(claimed ? 1 : 0);
    }

    [Fact]
    public async Task should_preserve_receipt_creation_time_and_replay_after_generation_purge()
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var message = await _AdmitSucceededAsync(storage, MessageLane.Bus);
        var operations = storage.GetInboxOperationsApi();
        var request = _Request(message.InboxGeneration!.IncarnationId, StatusName.Succeeded);
        var original = await operations.HoldAsync(request, AbortToken);
        original.Outcome.Should().Be(InboxOperationOutcome.Applied);
        await _AssertOutcomeAsync(
            operations.ReleaseHoldAsync(_Request(request.ExpectedIncarnationId, StatusName.Succeeded), AbortToken),
            InboxOperationOutcome.Applied
        );
        await _AssertOutcomeAsync(
            operations.PurgeAsync(_Request(request.ExpectedIncarnationId, StatusName.Succeeded), AbortToken),
            InboxOperationOutcome.Applied
        );

        var replay = await operations.HoldAsync(request, AbortToken);
        replay.Should().Be(original with { IsReplay = true });
        replay.CreatedAt.Should().Be(original.CreatedAt);
    }

    private static async Task<IDataStorage> _InitStorageAsync(ServiceProvider provider)
    {
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        return provider.GetRequiredService<IDataStorage>();
    }

    private static async Task<MediumMessage> _AdmitSucceededAsync(
        IDataStorage storage,
        MessageLane lane,
        long generation = 0
    )
    {
        var message = await _AdmitAsync(storage, lane, generation);
        await _LeaseAsync(storage, message);
        (await storage.ChangeReceiveStateAsync(message, StatusName.Succeeded, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        return message;
    }

    private static async Task<MediumMessage> _AdmitOrphanAsync(IDataStorage storage, MessageLane lane)
    {
        var message = await _AdmitAsync(storage, lane);
        await _LeaseAsync(storage, message);
        (await storage.DeferReceivedInboxOrphanAsync(message, AbortToken)).Should().BeTrue();
        return message;
    }

    [Fact]
    public async Task should_make_force_reprocessed_child_immediately_due_for_retry_pickup()
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var operations = storage.GetInboxOperationsApi();
        var parent = await _AdmitAsync(storage, MessageLane.Bus);
        await _LeaseAsync(storage, parent);
        (
            await storage.ChangeReceiveStateAsync(
                parent,
                StatusName.Failed,
                retryDelay: null,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        var forced = await operations.ForceReprocessAsync(
            _Request(parent.InboxGeneration!.IncarnationId, StatusName.Failed),
            AbortToken
        );
        forced.Outcome.Should().Be(InboxOperationOutcome.Applied);

        var due = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)).ToList();
        due.Should().ContainSingle(message => message.StorageId == forced.ChildStorageId!.Value);
    }

    [Fact]
    public async Task should_refuse_undefined_lane_on_inbox_queries_even_when_empty()
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var operations = storage.GetInboxOperationsApi();
        var invalidLane = (MessageLane)99;
        var invalidQuery = new InboxGenerationQuery { Lane = invalidLane };
        var scope = new MessageOperationScope
        {
            Kind = MessageOperationKind.Delete,
            Query = new MessageListQuery { MessageType = MessageType.Subscribe, Lane = invalidLane },
            HighWaterMark = DateTimeOffset.UnixEpoch,
        };

        var queryAct = async () => await operations.QueryAsync(invalidQuery, _Authorization(), AbortToken);
        var countAct = async () =>
            await operations.CountAsync(invalidQuery, _Authorization(), cancellationToken: AbortToken);
        var scopeCountAct = async () => await operations.CountOperationScopeAsync(scope, cancellationToken: AbortToken);
        var scopeReadAct = async () =>
            await operations.ReadOperationScopeAsync(scope, afterId: null, chunkSize: 10, AbortToken);

        await queryAct.Should().ThrowAsync<InvalidOperationException>();
        await countAct.Should().ThrowAsync<InvalidOperationException>();
        await scopeCountAct.Should().ThrowAsync<InvalidOperationException>();
        await scopeReadAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_return_empty_page_with_total_count_when_inbox_page_offset_exceeds_int_max()
    {
        await using var provider = _CreateProvider();
        var storage = await _InitStorageAsync(provider);
        var operations = storage.GetInboxOperationsApi();
        await _AdmitAsync(storage, MessageLane.Bus);
        await _AdmitAsync(storage, MessageLane.Bus);

        var page = await operations.QueryAsync(
            new InboxGenerationQuery { CurrentPage = 20_000_000, PageSize = 200 },
            _Authorization(),
            AbortToken
        );

        page.Items.Should().BeEmpty();
        page.TotalItems.Should().Be(2);
        page.Index.Should().Be(20_000_000);
        page.Size.Should().Be(200);
    }

    private static ValueTask<IndexPage<InboxGenerationView>> _QueryGenerationAsync(
        IInboxOperationsApi operations,
        Guid incarnationId
    ) =>
        operations.QueryAsync(new InboxGenerationQuery { IncarnationId = incarnationId }, _Authorization(), AbortToken);

    private static async Task _AssertOutcomeAsync(
        ValueTask<InboxOperationResult> operation,
        InboxOperationOutcome expected,
        string because = ""
    ) => (await operation).Outcome.Should().Be(expected, because);

    protected ServiceProvider _CreateProvider(TimeProvider? timeProvider = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }

        services.AddHeadlessMessaging(ConfigureStorage);
        return services.BuildServiceProvider();
    }

    protected static async ValueTask<MediumMessage> _AdmitAsync(
        IDataStorage storage,
        MessageLane lane,
        long generation = 0
    )
    {
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Guid.NewGuid().ToString(),
                [Headers.MessageName] = "operations.contract",
                [Headers.ConsumerIdentity] = "operations.consumer",
            },
            "payload"
        );
        var admission = await storage.AdmitReceivedMessageAsync(
            "operations.contract",
            "operations.consumer",
            "v1",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Content = string.Empty,
                Lane = lane,
                Origin = origin,
            },
            generation,
            cancellationToken: AbortToken
        );
        return admission.Message;
    }

    protected static async ValueTask _LeaseAsync(IDataStorage storage, MediumMessage message)
    {
        var originalAttempts = message.InlineAttempts++;
        (
            await storage.LeaseReceiveAndReserveAttemptAsync(
                message,
                TimeSpan.FromMinutes(5),
                originalAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    protected static InboxOperationRequest _Request(Guid incarnation, StatusName status) =>
        new(Guid.NewGuid(), incarnation, status, "verify existing operation policy", _Authorization());

    protected static OperatorAuthorizationContext _Authorization() =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "policy-operator")], "test")));
}
