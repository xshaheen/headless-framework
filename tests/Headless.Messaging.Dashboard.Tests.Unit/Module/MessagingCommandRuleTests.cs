// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Tests.Module;

/// <summary>The Messaging command rules that depend on how the node is deployed or which store holds a row.</summary>
public sealed class MessagingCommandRuleTests : TestBase
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly MessagingMetricsEventListener _metrics = new();

    protected override async ValueTask DisposeAsyncCore()
    {
        _metrics.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_disable_circuit_and_node_commands_when_discovery_is_kubernetes()
    {
        // given
        await using var main = _MainStore(out var primary);
        await using var services = _Services(kubernetes: true);
        var module = _Module(_Stores(primary), services);

        // when
        var answers = await module.GetAllowedCommandsAsync(
            new DashboardAllowedCommandsRequest
            {
                Targets =
                [
                    MessagingViews.Ref(
                        MessagingViews.CircuitKind,
                        MessagingViews.CircuitId("node-a", MessagingRows.Consumer)
                    ),
                    MessagingViews.Ref(MessagingViews.NodeKind, "node-a"),
                ],
                User = _Operator(),
            },
            AbortToken
        );

        // then
        answers.Should().HaveCount(3);
        answers.Should().OnlyContain(answer => answer.DisabledReason == MessagingCommands.OnePodOnly);
    }

    [Fact]
    public async Task should_allow_reset_circuit_when_discovery_names_the_current_node()
    {
        // given
        await using var main = _MainStore(out var primary);
        await using var services = _Services(kubernetes: false);
        var module = _Module(_Stores(primary), services);

        // when
        var answers = await module.GetAllowedCommandsAsync(
            new DashboardAllowedCommandsRequest
            {
                Targets =
                [
                    MessagingViews.Ref(
                        MessagingViews.CircuitKind,
                        MessagingViews.CircuitId("node-a", MessagingRows.Consumer)
                    ),
                ],
                User = _Operator(),
            },
            AbortToken
        );

        // then
        answers
            .Single(answer =>
                string.Equals(answer.CommandId, MessagingCommands.ResetCircuitId, StringComparison.Ordinal)
            )
            .DisabledReason.Should()
            .BeNull();
        answers
            .Single(answer =>
                string.Equals(answer.CommandId, MessagingCommands.ForceOpenCircuitId, StringComparison.Ordinal)
            )
            .DisabledReason.Should()
            .Be(MessagingCommands.AlreadyOpen);
    }

    [Fact]
    public async Task should_disable_scheduled_commands_when_the_row_is_in_an_additional_outbox()
    {
        // given
        await using var main = _MainStore(out var primary);
        var storageId = Guid.NewGuid();
        var outbox = Substitute.For<IDataStorage>();
        var monitoring = Substitute.For<IMonitoringApi>();
        var row = MessagingRows.Medium("invoice-1");
        row.StorageId = storageId;
        row.StatusName = StatusName.Delayed;
        monitoring.GetPublishedMessageAsync(storageId, Arg.Any<CancellationToken>()).Returns(row);
        outbox.GetMonitoringApi().Returns(monitoring);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary, outbox), services);
        var id = $"node-a~billing~{storageId:D}";

        // when
        var answers = await module.GetAllowedCommandsAsync(
            new DashboardAllowedCommandsRequest
            {
                Targets = [MessagingViews.Ref(MessagingViews.PublishedKind, id)],
                User = _Operator(),
            },
            AbortToken
        );
        var dispatch = await module.ExecuteAsync(_Request(MessagingCommands.DispatchNowId, id), AbortToken);

        // then
        answers
            .Where(answer => answer.CommandId is MessagingCommands.DispatchNowId or MessagingCommands.RevokeId)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(answer => answer.DisabledReason == MessagingCommands.NotSupportedForOutboxes);
        dispatch.Refusal.Should().Be(MessagingCommands.NotSupportedForOutboxes);
        outbox.DidNotReceive().GetScheduledDeliveryOperationsApi();
    }

    [Fact]
    public async Task should_report_the_failure_on_the_row_when_the_re_send_receipt_write_fails()
    {
        // given
        await using var main = _MainStore(out var real);
        var row = await MessagingRows.PublishedAsync(real, "invoice-1", StatusName.Failed, AbortToken);
        var primary = Substitute.For<IDataStorage>();
        primary.GetMonitoringApi().Returns(real.GetMonitoringApi());
        var published = Substitute.For<IPublishedOperationsApi>();
        published
            .ResendAsync(Arg.Any<PublishedOperationRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The receipt could not be written."));
        primary.GetPublishedOperationsApi().Returns(published);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary), services);
        var id = $"node-a~primary~{row.StorageId:D}";

        // when
        var result = await module.ExecuteAsync(_Request(MessagingCommands.ResendId, id), AbortToken);

        // then
        result.Refusal.Should().BeNull();
        var failed = result.Rows.Should().ContainSingle().Subject;
        failed.Outcome.Should().Be(DashboardRowOutcome.Failed);
        failed.Reason.Should().Be("The receipt could not be written.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_only_the_row_whose_write_times_out_when_a_command_runs_on_several_rows(
        bool asOperation
    )
    {
        // given: the store gives up on the first write by itself; the caller is still waiting
        await using var main = _MainStore(out var real);
        var slow = await MessagingRows.PublishedAsync(real, "invoice-1", StatusName.Failed, AbortToken);
        var other = await MessagingRows.PublishedAsync(real, "invoice-2", StatusName.Failed, AbortToken);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var primary = _FailingResend(real, slow.StorageId, () => new TaskCanceledException("The write timed out."));
        var module = _Module(_Stores(primary), services);

        // when
        var rows = asOperation
            ? (await _ResendFailedAsync(module, AbortToken)).Rows
            : (await module.ExecuteAsync(_ResendRequest(slow, other), AbortToken)).Rows;

        // then
        rows.Select(row => (row.Id, row.Outcome, row.Reason))
            .Should()
            .BeEquivalentTo([
                ($"node-a~primary~{slow.StorageId:D}", DashboardRowOutcome.Failed, "The write timed out."),
                ($"node-a~primary~{other.StorageId:D}", DashboardRowOutcome.Done, (string?)null),
            ]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_cancel_the_command_and_reach_no_later_row_when_the_caller_cancels(
        bool asOperation,
        bool asCancellation
    )
    {
        // given: the caller leaves during the first write; a store may report that as its own exception
        using var request = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        await using var main = _MainStore(out var real);
        var first = await MessagingRows.PublishedAsync(real, "invoice-1", StatusName.Failed, AbortToken);
        var second = await MessagingRows.PublishedAsync(real, "invoice-2", StatusName.Failed, AbortToken);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var primary = _FailingResend(real, storageId: null, () =>
        {
            request.Cancel();

            return asCancellation
                ? new OperationCanceledException(request.Token)
                : new InvalidOperationException("The command was cancelled by the user.");
        });
        var module = _Module(_Stores(primary), services);

        // when
        var act = async () =>
        {
            if (asOperation)
            {
                _ = await _ResendFailedAsync(module, request.Token);
            }
            else
            {
                _ = await module.ExecuteAsync(_ResendRequest(first, second), request.Token);
            }
        };

        // then
        if (asCancellation)
        {
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        await primary
            .GetPublishedOperationsApi()
            .Received(1)
            .ResendAsync(Arg.Any<PublishedOperationRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(MessagingCommands.ResendId, MessagingOperationType.Resend)]
    [InlineData(MessagingCommands.DeleteId, MessagingOperationType.Purge)]
    public async Task should_change_the_row_on_the_outbox_and_record_its_receipt_in_the_main_store_when_the_row_is_in_an_additional_outbox(
        string commandId,
        MessagingOperationType expectedType
    )
    {
        // given
        await using var main = _MainStore(out var primary);
        await using var billing = _MainStore(out var backing);
        var row = await MessagingRows.PublishedAsync(backing, "invoice-1", StatusName.Failed, AbortToken);
        var outbox = _Outbox(backing);
        var stores = _Stores(primary, outbox);
        var published = new RecordingEventPublisher();
        await using var services = new ServiceCollection()
            .AddSingleton(_ => new MessagingChangePublisher(
                stores,
                published,
                NullLogger<MessagingChangePublisher>.Instance
            ))
            .BuildServiceProvider();
        var module = _Module(stores, services);
        var id = $"node-a~billing~{row.StorageId:D}";

        // when
        var result = await module.ExecuteAsync(_Request(commandId, id), AbortToken);

        // then
        result.Refusal.Should().BeNull();
        var done = result.Rows.Should().ContainSingle().Subject;
        done.Outcome.Should().Be(DashboardRowOutcome.Done);
        done.Reason.Should().BeNull();
        await ((IAdditionalOutboxOperations)outbox)
            .Received(1)
            .ApplyPublishedWithoutReceiptAsync(
                expectedType,
                Arg.Is<PublishedOperationRequest>(write => write.StorageId == row.StorageId),
                Arg.Any<CancellationToken>()
            );
        var receipt = (await _PublishedReceiptsAsync(primary)).Should().ContainSingle().Subject;
        receipt.OperationType.Should().Be(expectedType);
        receipt.Outcome.Should().Be(InboxOperationOutcome.Applied);
        receipt.StorageId.Should().Be(row.StorageId);
        receipt.Actor.Should().Be("ops");
        receipt.Reason.Should().Be("operator check");
        receipt.OutboxName.Should().Be("billing");

        // then: only a delete leaves no row behind, so only it tells the views the row is gone
        var removed = published.Changes.Where(change => change.Projection is null).Select(change => change.Target.Id);
        string[] expected = expectedType == MessagingOperationType.Purge ? [id] : [];
        removed.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task should_refuse_and_tell_no_view_the_row_is_gone_when_a_resend_changes_it_before_the_delete_writes()
    {
        // given
        await using var main = _MainStore(out var primary);
        await using var billing = _MainStore(out var backing);
        var row = await MessagingRows.PublishedAsync(backing, "invoice-1", StatusName.Failed, AbortToken);
        var outbox = _Outbox(backing);
        var operations = backing.GetPublishedOperationsApi();
        ((IAdditionalOutboxOperations)outbox)
            .ApplyPublishedWithoutReceiptAsync(
                MessagingOperationType.Purge,
                Arg.Any<PublishedOperationRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => resendThenPurgeAsync(call.Arg<PublishedOperationRequest>()));
        var stores = _Stores(primary, outbox);
        var published = new RecordingEventPublisher();
        await using var services = new ServiceCollection()
            .AddSingleton(_ => new MessagingChangePublisher(
                stores,
                published,
                NullLogger<MessagingChangePublisher>.Instance
            ))
            .BuildServiceProvider();
        var module = _Module(stores, services);

        // when
        var result = await module.ExecuteAsync(
            _Request(MessagingCommands.DeleteId, $"node-a~billing~{row.StorageId:D}"),
            AbortToken
        );

        // then
        result.Refusal.Should().NotBeNull();
        (await backing.GetMonitoringApi().GetPublishedMessageAsync(row.StorageId, AbortToken)).Should().NotBeNull();
        published.Changes.Should().BeEmpty();

        async ValueTask<PublishedOperationResult> resendThenPurgeAsync(PublishedOperationRequest write)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await operations.ResendAsync(write with { OperationId = Guid.NewGuid() }, AbortToken);

            return await operations.PurgeAsync(write, AbortToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_the_row_done_and_note_the_missing_receipt_when_the_main_store_receipt_write_fails_for_an_outbox_row(
        bool timesOut
    )
    {
        // given
        await using var main = _MainStore(out var real);
        await using var billing = _MainStore(out var backing);
        var row = await MessagingRows.PublishedAsync(backing, "invoice-1", StatusName.Failed, AbortToken);
        var primary = Substitute.For<IDataStorage, IAdditionalOutboxOperations>();
        primary.GetMonitoringApi().Returns(real.GetMonitoringApi());
        ((IAdditionalOutboxOperations)primary)
            .RecordOutboxReceiptAsync(
                Arg.Any<string>(),
                Arg.Any<PublishedOperationResult>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(
                timesOut
                    ? new TaskCanceledException("The ledger is unreachable.")
                    : new InvalidOperationException("The ledger is unreachable.")
            );
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary, _Outbox(backing)), services);
        var id = $"node-a~billing~{row.StorageId:D}";

        // when
        var result = await module.ExecuteAsync(_Request(MessagingCommands.ResendId, id), AbortToken);

        // then: the outbox already re-sent the row, so the change stands and the gap is reported beside it
        var done = result.Rows.Should().ContainSingle().Subject;
        done.Outcome.Should().Be(DashboardRowOutcome.Done);
        done.Reason.Should().Be("The receipt was not recorded: The ledger is unreachable.");
        var resent = await backing.GetMonitoringApi().GetPublishedMessageAsync(row.StorageId, AbortToken);
        resent!.NextRetryAt.Should().NotBeNull();
    }

    [Fact]
    public async Task should_record_the_receipt_and_tell_the_views_the_row_is_gone_when_the_caller_leaves_after_the_outbox_delete()
    {
        // given: the caller leaves once the outbox has deleted the row, before the main store records the receipt
        using var request = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        await using var main = _MainStore(out var primary);
        await using var billing = _MainStore(out var backing);
        var row = await MessagingRows.PublishedAsync(backing, "invoice-1", StatusName.Failed, AbortToken);
        var outbox = _Outbox(backing);
        var operations = backing.GetPublishedOperationsApi();
        ((IAdditionalOutboxOperations)outbox)
            .ApplyPublishedWithoutReceiptAsync(
                MessagingOperationType.Purge,
                Arg.Any<PublishedOperationRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => purgeThenLeaveAsync(call.Arg<PublishedOperationRequest>()));
        var stores = _Stores(primary, outbox);
        var published = new RecordingEventPublisher();
        await using var services = new ServiceCollection()
            .AddSingleton(_ => new MessagingChangePublisher(
                stores,
                published,
                NullLogger<MessagingChangePublisher>.Instance
            ))
            .BuildServiceProvider();
        var module = _Module(stores, services);
        var id = $"node-a~billing~{row.StorageId:D}";

        // when
        var result = await module.ExecuteAsync(_Request(MessagingCommands.DeleteId, id), request.Token);

        // then
        var done = result.Rows.Should().ContainSingle().Subject;
        done.Outcome.Should().Be(DashboardRowOutcome.Done);
        done.Reason.Should().BeNull();
        (await _PublishedReceiptsAsync(primary)).Should().ContainSingle().Which.StorageId.Should().Be(row.StorageId);
        published
            .Changes.Where(change => change.Projection is null)
            .Select(change => change.Target.Id)
            .Should()
            .Equal(id);

        async ValueTask<PublishedOperationResult> purgeThenLeaveAsync(PublishedOperationRequest write)
        {
            var applied = await operations.PurgeAsync(write, AbortToken);
            await request.CancelAsync();

            return applied;
        }
    }

    [Fact]
    public async Task should_skip_the_row_as_not_supported_when_the_outbox_storage_cannot_write_without_a_receipt()
    {
        // given
        await using var main = _MainStore(out var primary);
        await using var billing = _MainStore(out var backing);
        var row = await MessagingRows.PublishedAsync(backing, "invoice-1", StatusName.Failed, AbortToken);
        var outbox = Substitute.For<IDataStorage>();
        outbox.GetMonitoringApi().Returns(backing.GetMonitoringApi());
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary, outbox), services);
        var id = $"node-a~billing~{row.StorageId:D}";

        // when
        var result = await module.ExecuteAsync(_Request(MessagingCommands.ResendId, id), AbortToken);

        // then
        result.Refusal.Should().Be(MessagingCommands.NotSupportedForOutboxes);
        var skipped = result.Rows.Should().ContainSingle().Subject;
        skipped.Outcome.Should().Be(DashboardRowOutcome.Skipped);
        skipped.Reason.Should().Be(MessagingCommands.NotSupportedForOutboxes);
        (await _PublishedReceiptsAsync(primary)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_prepare_before_counting_when_an_additional_outbox_lacks_outbox_operations()
    {
        // given: an additional outbox that exposes published operations for counting but cannot write without a receipt
        await using var main = _MainStore(out var primary);
        await using var billing = _MainStore(out var backing);
        await MessagingRows.PublishedAsync(backing, "invoice-1", StatusName.Failed, AbortToken);
        var outbox = Substitute.For<IDataStorage>();
        outbox.GetMonitoringApi().Returns(backing.GetMonitoringApi());
        outbox.GetPublishedOperationsApi().Returns(backing.GetPublishedOperationsApi());
        outbox
            .GetLatestMessageChangeMarkerAsync(Arg.Any<CancellationToken>())
            .Returns(call => backing.GetLatestMessageChangeMarkerAsync(call.Arg<CancellationToken>()));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary, outbox), services);
        using var filter = JsonDocument.Parse("""{ "store": "billing", "status": "Failed" }""");

        // when
        var act = () =>
            module.PrepareAsync(
                new DashboardOperationScopeRequest
                {
                    CommandId = MessagingCommands.ResendId,
                    Filter = filter.RootElement,
                    CountLimit = 100,
                    SampleSize = 5,
                    User = _Operator(),
                    CanReadPayload = true,
                },
                AbortToken
            );

        // then
        await act.Should()
            .ThrowAsync<ArgumentException>()
            .WithMessage($"*{MessagingCommands.NotSupportedForOutboxes}*");
        _ = outbox.DidNotReceive().GetPublishedOperationsApi();
        await outbox.DidNotReceiveWithAnyArgs().GetLatestMessageChangeMarkerAsync(AbortToken);
    }

    [Theory]
    [InlineData(MessagingCommands.ResendId)]
    [InlineData(MessagingCommands.ReExecuteId)]
    public async Task should_refuse_prepare_before_counting_when_the_store_lacks_operations_api(string commandId)
    {
        // given: a store whose operations API throws NotSupportedException
        var primary = Substitute.For<IDataStorage>();
        primary.GetPublishedOperationsApi().Throws(new NotSupportedException("No published operations."));
        primary.GetInboxOperationsApi().Throws(new NotSupportedException("No inbox operations."));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary), services);
        using var filter = JsonDocument.Parse("""{ "status": "Failed" }""");

        // when
        var act = () =>
            module.PrepareAsync(
                new DashboardOperationScopeRequest
                {
                    CommandId = commandId,
                    Filter = filter.RootElement,
                    CountLimit = 100,
                    SampleSize = 5,
                    User = _Operator(),
                    CanReadPayload = true,
                },
                AbortToken
            );

        // then: named after the request, which is how the dashboard tells a refusal from a failure
        await act.Should()
            .ThrowAsync<ArgumentException>()
            .WithMessage($"*{MessagingCommands.NotSupportedByStore}*")
            .WithParameterName("request");
        await primary.DidNotReceiveWithAnyArgs().GetLatestMessageChangeMarkerAsync(AbortToken);
    }

    [Theory]
    [InlineData(MessagingCommands.ResendId)]
    [InlineData(MessagingCommands.ReExecuteId)]
    public async Task should_refuse_prepare_when_change_marker_read_is_not_supported(string commandId)
    {
        // given: a store that exposes the operations API but throws NotSupportedException on the change marker read
        var primary = Substitute.For<IDataStorage>();
        primary.GetPublishedOperationsApi().Returns(Substitute.For<IPublishedOperationsApi>());
        primary.GetInboxOperationsApi().Returns(Substitute.For<IInboxOperationsApi>());
        primary
            .GetLatestMessageChangeMarkerAsync(Arg.Any<CancellationToken>())
            .Returns<ValueTask<DateTimeOffset?>>(_ => throw new NotSupportedException("No change marker support."));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary), services);
        using var filter = JsonDocument.Parse("""{ "status": "Failed" }""");

        // when
        var act = () =>
            module.PrepareAsync(
                new DashboardOperationScopeRequest
                {
                    CommandId = commandId,
                    Filter = filter.RootElement,
                    CountLimit = 100,
                    SampleSize = 5,
                    User = _Operator(),
                    CanReadPayload = true,
                },
                AbortToken
            );

        // then
        await act.Should()
            .ThrowAsync<ArgumentException>()
            .WithMessage($"*{MessagingCommands.NotSupportedByStore}*")
            .WithParameterName("request");
    }

    [Theory]
    [InlineData(MessagingCommands.ResendId, true)]
    [InlineData(MessagingCommands.DeleteId, true)]
    [InlineData(MessagingCommands.ReExecuteId, false)]
    [InlineData(MessagingCommands.PurgeId, false)]
    public async Task should_report_not_supported_by_store_when_primary_store_lacks_operations_api_for_row_command(
        string commandId,
        bool isPublished
    )
    {
        // given: a primary store whose monitoring API returns the row but whose operations API throws NotSupportedException
        await using var main = _MainStore(out var real);
        var row = isPublished
            ? await MessagingRows.PublishedAsync(real, "invoice-1", StatusName.Failed, AbortToken)
            : await MessagingCommandHost.InboxFailureAsync(real, "order-1", AbortToken);
        var primary = Substitute.For<IDataStorage>();
        primary.GetMonitoringApi().Returns(real.GetMonitoringApi());
        primary.GetPublishedOperationsApi().Throws(new NotSupportedException("No published operations."));
        primary.GetInboxOperationsApi().Throws(new NotSupportedException("No inbox operations."));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary), services);
        var id = $"node-a~primary~{row.StorageId:D}";

        // when
        var result = await module.ExecuteAsync(_Request(commandId, id), AbortToken);

        // then: primary store reports NotSupportedByStore, not NotSupportedForOutboxes
        result.Refusal.Should().Be(MessagingCommands.NotSupportedByStore);
        var skipped = result.Rows.Should().ContainSingle().Subject;
        skipped.Outcome.Should().Be(DashboardRowOutcome.Skipped);
        skipped.Reason.Should().Be(MessagingCommands.NotSupportedByStore);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_skip_operation_row_with_store_specific_reason_when_write_is_not_supported(
        bool isAdditionalOutbox
    )
    {
        // given: a store whose scope read works but whose per-row write throws NotSupportedException
        await using var main = _MainStore(out var primaryReal);
        await using var billing = _MainStore(out var outboxReal);
        var primaryRow = await MessagingRows.PublishedAsync(primaryReal, "invoice-1", StatusName.Failed, AbortToken);
        var outboxRow = await MessagingRows.PublishedAsync(outboxReal, "invoice-2", StatusName.Failed, AbortToken);

        var primary = isAdditionalOutbox
            ? primaryReal
            : _FailingResend(primaryReal, primaryRow.StorageId, () => new NotSupportedException("Write unsupported."));
        var outbox = _Outbox(outboxReal);

        if (isAdditionalOutbox)
        {
            ((IAdditionalOutboxOperations)outbox)
                .ApplyPublishedWithoutReceiptAsync(
                    Arg.Any<MessagingOperationType>(),
                    Arg.Any<PublishedOperationRequest>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns<ValueTask<PublishedOperationResult>>(_ =>
                    throw new NotSupportedException("Outbox write unsupported.")
                );
        }

        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary, outbox), services);
        var filterJson = isAdditionalOutbox
            ? """{ "store": "billing", "status": "Failed" }"""
            : """{ "status": "Failed" }""";
        var scope = await _PrepareAsync(module, filterJson);
        using var json = JsonDocument.Parse(filterJson);

        // when
        var chunk = await module.RunChunkAsync(
            new DashboardOperationChunkRequest
            {
                CommandId = MessagingCommands.ResendId,
                Filter = json.RootElement.Clone(),
                HighWaterMark = scope.HighWaterMark,
                ChunkSize = 500,
                Reason = "operator check",
                User = _Operator(),
                CanReadPayload = true,
            },
            AbortToken
        );

        // then
        var expectedReason = isAdditionalOutbox
            ? MessagingCommands.NotSupportedForOutboxes
            : MessagingCommands.NotSupportedByStore;
        var expectedId = isAdditionalOutbox
            ? $"node-a~billing~{outboxRow.StorageId:D}"
            : $"node-a~primary~{primaryRow.StorageId:D}";
        var skipped = chunk.Rows.Should().ContainSingle().Subject;
        skipped.Id.Should().Be(expectedId);
        skipped.Outcome.Should().Be(DashboardRowOutcome.Skipped);
        skipped.Reason.Should().Be(expectedReason);
    }

    [Theory]
    [InlineData("""{ "status": 999 }""", "status")]
    [InlineData("""{ "status": -2 }""", "status")]
    [InlineData("""{ "lane": 99 }""", "lane")]
    public async Task should_refuse_operation_filter_with_undefined_integer_enum(string filterJson, string field)
    {
        // given
        await using var main = _MainStore(out var primary);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary), services);
        using var json = JsonDocument.Parse(filterJson);

        // when
        var prepare = () =>
            module.PrepareAsync(
                new DashboardOperationScopeRequest
                {
                    CommandId = MessagingCommands.ResendId,
                    Filter = json.RootElement,
                    CountLimit = 100,
                    SampleSize = 5,
                    User = _Operator(),
                    CanReadPayload = true,
                },
                AbortToken
            );
        var runChunk = () =>
            module.RunChunkAsync(
                new DashboardOperationChunkRequest
                {
                    CommandId = MessagingCommands.ResendId,
                    Filter = json.RootElement,
                    HighWaterMark = "0",
                    ChunkSize = 500,
                    Reason = "operator check",
                    User = _Operator(),
                    CanReadPayload = true,
                },
                AbortToken
            );

        // then
        await prepare.Should().ThrowAsync<ArgumentException>().WithMessage($"*unknown {field}*");
        await runChunk.Should().ThrowAsync<ArgumentException>().WithMessage($"*unknown {field}*");
    }

    [Fact]
    public async Task should_resolve_operator_from_fallback_claims_and_secondary_identity_and_reject_padded_placeholders()
    {
        // given: failed published rows that require a named operator for audited re-send
        await using var main = _MainStore(out var primary);
        var rowPlaceholderName = await MessagingRows.PublishedAsync(primary, "order-1", StatusName.Failed, AbortToken);
        var rowSecondarySub = await MessagingRows.PublishedAsync(primary, "order-2", StatusName.Failed, AbortToken);
        var rowPaddedAnon = await MessagingRows.PublishedAsync(primary, "order-3", StatusName.Failed, AbortToken);
        var rowPaddedHost = await MessagingRows.PublishedAsync(primary, "order-4", StatusName.Failed, AbortToken);
        var rowTrimmedName = await MessagingRows.PublishedAsync(primary, "order-5", StatusName.Failed, AbortToken);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary), services);

        var placeholderNameWithId = new ClaimsPrincipal(
            new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "host-user"), new Claim(ClaimTypes.NameIdentifier, "  alice  ")],
                "test"
            )
        );
        var secondaryIdentitySub = new ClaimsPrincipal([
            new ClaimsIdentity([], "primary"),
            new ClaimsIdentity([new Claim("sub", "bob")], "secondary"),
        ]);
        var paddedAnonymous = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.Name, " anonymous ")], "test")
        );
        var paddedHostUser = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.Name, " host-user ")], "test")
        );
        var trimmedName = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "  carol  ")], "test"));

        // when
        var placeholderResult = await module.ExecuteAsync(
            _Request(MessagingCommands.ResendId, $"node-a~primary~{rowPlaceholderName.StorageId:D}") with
            {
                User = placeholderNameWithId,
            },
            AbortToken
        );
        var secondaryResult = await module.ExecuteAsync(
            _Request(MessagingCommands.ResendId, $"node-a~primary~{rowSecondarySub.StorageId:D}") with
            {
                User = secondaryIdentitySub,
            },
            AbortToken
        );
        var anonResult = await module.ExecuteAsync(
            _Request(MessagingCommands.ResendId, $"node-a~primary~{rowPaddedAnon.StorageId:D}") with
            {
                User = paddedAnonymous,
            },
            AbortToken
        );
        var hostResult = await module.ExecuteAsync(
            _Request(MessagingCommands.ResendId, $"node-a~primary~{rowPaddedHost.StorageId:D}") with
            {
                User = paddedHostUser,
            },
            AbortToken
        );
        var trimmedResult = await module.ExecuteAsync(
            _Request(MessagingCommands.ResendId, $"node-a~primary~{rowTrimmedName.StorageId:D}") with
            {
                User = trimmedName,
            },
            AbortToken
        );

        // then
        placeholderResult.Refusal.Should().BeNull();
        placeholderResult.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        secondaryResult.Refusal.Should().BeNull();
        secondaryResult.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);
        trimmedResult.Refusal.Should().BeNull();
        trimmedResult.Rows.Should().ContainSingle().Which.Outcome.Should().Be(DashboardRowOutcome.Done);

        anonResult.Refusal.Should().Be(MessagingCommands.NeedsNamedOperator);
        hostResult.Refusal.Should().Be(MessagingCommands.NeedsNamedOperator);

        var receipts = await _PublishedReceiptsAsync(primary);
        receipts.Select(static receipt => receipt.Actor).Should().BeEquivalentTo(["alice", "bob", "carol"]);
    }

    [Fact]
    public async Task should_refuse_a_content_operation_scope_and_chunk_and_change_no_row_when_the_user_may_not_read_payloads()
    {
        // given: a failed row whose body holds the searched text
        await using var main = _MainStore(out var primary);
        await MessagingRows.PublishedAsync(primary, "invoice-1", StatusName.Failed, AbortToken);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary), services);
        using var filter = JsonDocument.Parse("""{ "status": "Failed", "content": "amount" }""");

        // when
        var scope = () =>
            module.PrepareAsync(
                new DashboardOperationScopeRequest
                {
                    CommandId = MessagingCommands.ResendId,
                    Filter = filter.RootElement,
                    CountLimit = 100,
                    SampleSize = 5,
                    User = _Operator(),
                    CanReadPayload = false,
                },
                AbortToken
            );
        var chunk = () =>
            module.RunChunkAsync(
                new DashboardOperationChunkRequest
                {
                    CommandId = MessagingCommands.ResendId,
                    Filter = filter.RootElement,
                    HighWaterMark = "0",
                    ChunkSize = 500,
                    Reason = "billing broker recovered",
                    User = _Operator(),
                    CanReadPayload = false,
                },
                AbortToken
            );

        // then
        await scope.Should().ThrowAsync<ArgumentException>().WithMessage("Needs payload permission*");
        await chunk.Should().ThrowAsync<ArgumentException>().WithMessage("Needs payload permission*");
        (await _PublishedReceiptsAsync(primary)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_run_a_re_send_operation_over_the_outbox_with_receipts_in_the_main_store_when_the_filter_names_the_outbox()
    {
        // given
        await using var main = _MainStore(out var primary);
        await using var billing = _MainStore(out var backing);
        var first = await MessagingRows.PublishedAsync(backing, "invoice-1", StatusName.Failed, AbortToken);
        var second = await MessagingRows.PublishedAsync(backing, "invoice-2", StatusName.Failed, AbortToken);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary, _Outbox(backing)), services);
        using var filter = JsonDocument.Parse("""{ "store": "billing", "status": "Failed" }""");

        // when
        var scope = await module.PrepareAsync(
            new DashboardOperationScopeRequest
            {
                CommandId = MessagingCommands.ResendId,
                Filter = filter.RootElement,
                CountLimit = 100,
                SampleSize = 5,
                User = _Operator(),
                CanReadPayload = true,
            },
            AbortToken
        );
        var chunk = await module.RunChunkAsync(
            new DashboardOperationChunkRequest
            {
                CommandId = MessagingCommands.ResendId,
                Filter = filter.RootElement,
                HighWaterMark = scope.HighWaterMark,
                ChunkSize = 500,
                Reason = "billing broker recovered",
                User = _Operator(),
                CanReadPayload = true,
            },
            AbortToken
        );

        // then
        scope.Count.Should().Be(2);
        chunk.NextCursor.Should().BeNull();
        chunk.Rows.Should().HaveCount(2).And.OnlyContain(row => row.Outcome == DashboardRowOutcome.Done);
        chunk
            .Rows.Select(row => row.Id)
            .Should()
            .BeEquivalentTo($"node-a~billing~{first.StorageId:D}", $"node-a~billing~{second.StorageId:D}");
        (await _PublishedReceiptsAsync(primary))
            .Should()
            .OnlyContain(static receipt => receipt.OutboxName == "billing")
            .And.Subject.Select(receipt => receipt.StorageId)
            .Should()
            .BeEquivalentTo([first.StorageId, second.StorageId]);
    }

    [Fact]
    public async Task should_refuse_a_received_row_operation_when_the_filter_names_an_additional_outbox()
    {
        // given
        await using var main = _MainStore(out var primary);
        await using var billing = _MainStore(out var backing);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary, _Outbox(backing)), services);
        using var filter = JsonDocument.Parse("""{ "store": "billing" }""");

        // when
        var prepare = async () =>
            await module.PrepareAsync(
                new DashboardOperationScopeRequest
                {
                    CommandId = MessagingCommands.ReExecuteId,
                    Filter = filter.RootElement,
                    CountLimit = 100,
                    SampleSize = 5,
                    User = _Operator(),
                    CanReadPayload = true,
                },
                AbortToken
            );

        // then
        await prepare.Should().ThrowAsync<ArgumentException>().WithMessage("Store 'billing' is an additional outbox*");
    }

    [Fact]
    public async Task should_scope_an_operation_to_the_lane_message_id_and_added_range_the_filter_carries()
    {
        // given: two failures for good on the main store
        await using var main = _MainStore(out var primary);
        await MessagingRows.PublishedAsync(primary, "invoice-1", StatusName.Failed, AbortToken);
        await MessagingRows.PublishedAsync(primary, "invoice-2", StatusName.Failed, AbortToken);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary), services);

        // when: one filter names a message id, one a lane no row travels on, one a range that ends before every row
        var byId = await _PrepareAsync(module, """{ "status": "Failed", "messageId": "invoice-2" }""");
        var byLane = await _PrepareAsync(module, """{ "status": "Failed", "lane": "Queue" }""");
        var byRange = await _PrepareAsync(
            module,
            """{ "status": "Failed", "from": "2000-01-01T00:00:00Z", "before": "2000-01-02T00:00:00Z" }"""
        );

        // then
        byId.Count.Should().Be(1);
        byLane.Count.Should().Be(0);
        byRange.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_refuse_an_operation_filter_whose_range_ends_before_it_starts()
    {
        // given
        await using var main = _MainStore(out var primary);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var module = _Module(_Stores(primary), services);

        // when
        var prepare = async () =>
            await _PrepareAsync(
                module,
                """{ "status": "Failed", "from": "2026-11-02T00:00:00Z", "before": "2026-11-01T00:00:00Z" }"""
            );

        // then
        await prepare.Should().ThrowAsync<ArgumentException>().WithMessage("*'before' is not later than its 'from'*");
    }

    private static async Task<DashboardOperationScope> _PrepareAsync(MessagingModule module, string filter)
    {
        using var json = JsonDocument.Parse(filter);

        return await module.PrepareAsync(
            new DashboardOperationScopeRequest
            {
                CommandId = MessagingCommands.ResendId,
                Filter = json.RootElement.Clone(),
                CountLimit = 100,
                SampleSize = 5,
                User = _Operator(),
                CanReadPayload = true,
            },
            AbortToken
        );
    }

    // The main store, whose re-send of one row, or of every row when no id is given, throws.
    private static IDataStorage _FailingResend(IDataStorage real, Guid? storageId, Func<Exception> failure)
    {
        var storage = Substitute.For<IDataStorage>();
        var operations = real.GetPublishedOperationsApi();
        var published = Substitute.For<IPublishedOperationsApi>();
        published
            .ResendAsync(Arg.Any<PublishedOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var write = call.Arg<PublishedOperationRequest>();

                return storageId is null || write.StorageId == storageId
                    ? ValueTask.FromException<PublishedOperationResult>(failure())
                    : operations.ResendAsync(write, call.Arg<CancellationToken>());
            });
        published
            .CountOperationScopeAsync(Arg.Any<MessageOperationScope>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                operations.CountOperationScopeAsync(
                    call.Arg<MessageOperationScope>(),
                    call.Arg<int>(),
                    call.Arg<CancellationToken>()
                )
            );
        published
            .ReadOperationScopeAsync(
                Arg.Any<MessageOperationScope>(),
                Arg.Any<Guid?>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                operations.ReadOperationScopeAsync(
                    call.Arg<MessageOperationScope>(),
                    call.ArgAt<Guid?>(1),
                    call.Arg<int>(),
                    call.Arg<CancellationToken>()
                )
            );
        storage.GetMonitoringApi().Returns(real.GetMonitoringApi());
        storage.GetPublishedOperationsApi().Returns(published);
        storage
            .GetLatestMessageChangeMarkerAsync(Arg.Any<CancellationToken>())
            .Returns(call => real.GetLatestMessageChangeMarkerAsync(call.Arg<CancellationToken>()));

        return storage;
    }

    private static DashboardCommandRequest _ResendRequest(params MediumMessage[] rows) =>
        _Request(MessagingCommands.ResendId, "") with
        {
            Ids = [.. rows.Select(row => $"node-a~primary~{row.StorageId:D}")],
        };

    private static async Task<DashboardOperationChunk> _ResendFailedAsync(
        MessagingModule module,
        CancellationToken cancellationToken
    )
    {
        const string filter = """{ "status": "Failed" }""";
        var scope = await _PrepareAsync(module, filter);
        using var json = JsonDocument.Parse(filter);

        return await module.RunChunkAsync(
            new DashboardOperationChunkRequest
            {
                CommandId = MessagingCommands.ResendId,
                Filter = json.RootElement.Clone(),
                HighWaterMark = scope.HighWaterMark,
                ChunkSize = 500,
                Reason = "operator check",
                User = _Operator(),
                CanReadPayload = true,
            },
            cancellationToken
        );
    }

    // A second in-memory store stands in for the outbox's database: its own API performs the write, while the ledger
    // the tests read is the main store's.
    private static IDataStorage _Outbox(IDataStorage backing)
    {
        var outbox = Substitute.For<IDataStorage, IAdditionalOutboxOperations>();
        var published = backing.GetPublishedOperationsApi();
        outbox.GetMonitoringApi().Returns(backing.GetMonitoringApi());
        outbox.GetPublishedOperationsApi().Returns(published);
        outbox
            .GetLatestMessageChangeMarkerAsync(Arg.Any<CancellationToken>())
            .Returns(call => backing.GetLatestMessageChangeMarkerAsync(call.Arg<CancellationToken>()));
        ((IAdditionalOutboxOperations)outbox)
            .ApplyPublishedWithoutReceiptAsync(
                Arg.Any<MessagingOperationType>(),
                Arg.Any<PublishedOperationRequest>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                call.Arg<MessagingOperationType>() == MessagingOperationType.Resend
                    ? published.ResendAsync(call.Arg<PublishedOperationRequest>(), call.Arg<CancellationToken>())
                    : published.PurgeAsync(call.Arg<PublishedOperationRequest>(), call.Arg<CancellationToken>())
            );

        return outbox;
    }

    private static async Task<IReadOnlyList<MessagingOperationReceiptView>> _PublishedReceiptsAsync(
        IDataStorage storage
    )
    {
        var page = await storage
            .GetInboxOperationsApi()
            .QueryReceiptsAsync(
                new MessagingOperationReceiptQuery { TargetKind = MessagingOperationTargetKind.Published },
                new OperatorAuthorizationContext(_Operator()),
                AbortToken
            );

        return page.Items;
    }

    private ServiceProvider _MainStore(out IDataStorage storage)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });
        var provider = services.BuildServiceProvider();
        storage = provider.GetRequiredService<IDataStorage>();

        return provider;
    }

    // Kubernetes discovery registers no current-node identity; every other discovery provider registers one.
    private static ServiceProvider _Services(bool kubernetes)
    {
        var monitor = Substitute.For<ICircuitBreakerMonitor>();
        monitor.GetSnapshot(MessagingRows.Consumer).Returns(MessagingCommandHost.Snapshot(CircuitBreakerState.Open));
        var services = new ServiceCollection()
            .AddSingleton(monitor)
            .AddSingleton(Substitute.For<IRetryProcessorMonitor>())
            .AddSingleton(Substitute.For<INodeDiscoveryProvider>());

        if (!kubernetes)
        {
            services.AddSingleton(new CurrentNodeIdentity("node-a"));
        }

        return services.BuildServiceProvider();
    }

    private static MessagingStores _Stores(IDataStorage primary, IDataStorage? outbox = null)
    {
        MessagingStore[] stores = outbox is null
            ? [new("primary", primary, HoldsReceived: true)]
            : [new("primary", primary, HoldsReceived: true), new("billing", outbox, HoldsReceived: false)];

        return new MessagingStores("node-a", stores, TimeSpan.FromSeconds(5));
    }

    private MessagingModule _Module(MessagingStores stores, IServiceProvider services) =>
        new(stores, _metrics, new MessagingDashboardOptions { NodeName = "node-a" }, services);

    private static DashboardCommandRequest _Request(string commandId, string id) =>
        new()
        {
            CommandId = commandId,
            Ids = [id],
            Arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal),
            Reason = "operator check",
            Channel = DashboardChannels.Ui,
            User = _Operator(),
        };

    private static ClaimsPrincipal _Operator() => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ops")], "test"));
}
