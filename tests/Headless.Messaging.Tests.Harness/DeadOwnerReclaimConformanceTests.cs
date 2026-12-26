// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Context;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tests.Guarantees;
using Tests.Helpers;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

/// <summary>
/// Cross-provider end-to-end conformance for messaging dead-owner recovery. Hosts a real
/// <c>DeadOwnerRecoveryBridge&lt;MessagingDeadOwnerReclaimer&gt;</c> (resolved through the messaging DI graph, since
/// the bridge type is internal to Coordination) against a real provider store and a
/// <see cref="ControlledNodeMembership"/>, then asserts outbox/inbox row outcomes. One scenario replaces the controlled
/// membership with the provider's real coordination store, so a node is declared dead by the store's clock.
/// </summary>
/// <remarks>
/// Each provider supplies its store via <see cref="ConfigureStorage"/>; the scenarios are owned here so they are
/// not copy-pasted per provider (CLAUDE.md harness rule). Only the bridge hosted service is started — the
/// Bootstrapper and processing servers are left unstarted so no transport is required.
/// </remarks>
[PublicAPI]
public abstract class DeadOwnerReclaimConformanceTests : TestBase
{
    private static readonly TimeSpan _ReconcileInterval = TimeSpan.FromMilliseconds(100);
    private static long _messageCounter;

    private readonly List<IHostedService> _startedBridges = [];
    private readonly List<ServiceProvider> _providers = [];

    /// <summary>The membership the primary bridge host runs under and that stamps the owner column when leasing.</summary>
    protected ControlledNodeMembership Membership { get; } = new();

    /// <summary>Registers the provider store on the messaging setup (e.g. <c>setup.UseInMemoryStorage()</c>).</summary>
    protected abstract void ConfigureStorage(MessagingSetupBuilder setup);

    /// <summary>Clears the store before a test seeds it (a no-op for per-instance InMemory; TRUNCATE for shared SQL DBs).</summary>
    protected virtual Task ResetStorageAsync(IDataStorage storage) => Task.CompletedTask;

    /// <summary>
    /// Whether a second concurrent bridge host shares the <em>same</em> <see cref="IDataStorage"/> instance
    /// (InMemory, whose state is per-instance) instead of a separate instance over the same database (SQL providers
    /// naturally share through the connection string).
    /// </summary>
    protected virtual bool SharesStorageInstanceForConcurrency => false;

    /// <summary>
    /// Selects the real coordination provider over the store's database (e.g. <c>setup.UsePostgreSql(...)</c>), or
    /// <see langword="null"/> for a store that has none, which skips the real-membership scenario.
    /// </summary>
    protected virtual Action<HeadlessCoordinationSetupBuilder>? CoordinationProvider => null;

    /// <summary>
    /// Creates an unopened connection to the store's database, or returns <see langword="null"/> for a store whose rows
    /// no transaction can hold, which skips the scenarios with a held row.
    /// </summary>
    protected virtual DbConnection? CreateStorageConnection() => null;

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var bridge in _startedBridges)
        {
            try
            {
                await bridge.StopAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Best-effort teardown; a bridge that never fully started must not mask the test result.
                Logger.LogDebug(ex, "Ignoring bridge stop failure during conformance teardown");
            }
        }

        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    [Guarantee("MSG-COORD-01")]
    [Fact]
    public virtual async Task should_reclaim_dead_owner_published_and_received_rows()
    {
        // A Dead owner's in-flight rows are re-dispatched, not skipped.
        var (_, storage) = await _StartPrimaryStackAsync();
        var (owner, rows) = await _SeedOwnedRowsAsync(storage, "dead-node", incarnation: 5, _FutureLease());
        _SetSnapshots((owner, NodeLivenessState.Dead));

        await _StartBridgeAsync(_providers[0]);

        await _AssertRetriableAsync(
            storage,
            rows,
            expected: true,
            "the dead owner's row must be reclaimed and re-dispatched"
        );
    }

    [Guarantee("MSG-COORD-01")]
    [Fact]
    public virtual async Task should_not_reclaim_suspected_owner_rows()
    {
        // A Suspected owner is never reclaimed through watch or reconcile.
        var (_, storage) = await _StartPrimaryStackAsync();
        var (owner, rows) = await _SeedOwnedRowsAsync(storage, "suspected-node", incarnation: 5, _FutureLease());
        _SetSnapshots((owner, NodeLivenessState.Suspected));

        await _StartBridgeAsync(_providers[0]);
        // A Suspected node also emits a NodeSuspected event — neither path may reclaim it.
        Membership.Emit(new NodeSuspected(owner));
        await Membership.WaitForHandledEventsAsync(1, AbortToken);
        // The loop reads the snapshot once per pass, so the second read from here ends a pass that began after this point.
        await Membership.WaitForSnapshotReadsAsync(Membership.SnapshotReads + 2, AbortToken);

        await _AssertRetriableAsync(storage, rows, expected: false, "a suspected owner's row stays leased");
    }

    [Guarantee("MSG-COORD-02")]
    [Fact]
    public virtual async Task should_reclaim_once_when_surfaced_by_both_event_and_reconcile()
    {
        // A Dead owner surfaced by both a NodeLeft event and the reconcile is reclaimed (dedup, no thrash).
        var (_, storage) = await _StartPrimaryStackAsync();
        var (owner, rows) = await _SeedOwnedRowsAsync(storage, "dead-node", incarnation: 9, _FutureLease());
        _SetSnapshots((owner, NodeLivenessState.Dead));

        await _StartBridgeAsync(_providers[0]);
        Membership.EmitNodeLeft(owner);

        await _AssertRetriableAsync(storage, rows, expected: true);
    }

    [Guarantee("MSG-COORD-03")]
    [Fact]
    public virtual async Task should_fence_a_restarted_incarnation()
    {
        // node@N dead, node@N+1 live (restart) → only the dead incarnation's rows are reclaimed.
        var (_, storage) = await _StartPrimaryStackAsync();
        var (deadOwner, deadRows) = await _SeedOwnedRowsAsync(storage, "restart-node", incarnation: 5, _FutureLease());
        var (liveOwner, liveRows) = await _SeedOwnedRowsAsync(storage, "restart-node", incarnation: 6, _FutureLease());
        _SetSnapshots((deadOwner, NodeLivenessState.Dead), (liveOwner, NodeLivenessState.Alive));

        await _StartBridgeAsync(_providers[0]);

        await _AssertRetriableAsync(storage, deadRows, expected: true);
        await _AssertRetriableAsync(
            storage,
            liveRows,
            expected: false,
            "the restarted incarnation's row must not be reclaimed by the dead incarnation's state"
        );
    }

    [Guarantee("MSG-COORD-07")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_reclaim_a_dead_owners_row_that_another_transaction_holds_when_it_is_freed(
        bool published
    )
    {
        // given: a dead owner with two rows in each table, and an open transaction that holds one of them
        var (provider, storage) = await _StartPrimaryStackAsync();
        var (owner, rows) = await _SeedOwnedRowsAsync(storage, "dead-node", incarnation: 5, _FutureLease());
        var (_, otherRows) = await _SeedOwnedRowsAsync(storage, "dead-node", incarnation: 5, _FutureLease());
        _SetSnapshots((owner, NodeLivenessState.Dead));
        await using var heldRow = await _HoldRowAsync(provider, rows, published);

        // when: the bridge's reclaim waits for the held row
        await _StartBridgeAsync(provider);
        await heldRow.WaitUntilWaitedForAsync(AbortToken);

        // then: the held row holds back neither the rest of its table nor the other table
        await _AssertRetriableAsync(storage, otherRows, expected: true, "only the held row waits");

        // and: it follows once its transaction ends, long before its lease does
        await heldRow.ReleaseAsync(AbortToken);
        (await _BecomesRetriableAsync(storage, published ? rows.Published : rows.Received, published))
            .Should()
            .BeTrue("the dead owner is handled only once none of its rows is left");
    }

    [Guarantee("MSG-COORD-07")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_reclaim_a_dead_owners_row_that_stays_held_past_the_command_timeout(bool published)
    {
        // given: a dead owner's row in an open transaction that outlasts the command timeout of the host that reclaims it.
        // Only that host has the short timeout, so a slow database can't fail the test's own commands.
        var (provider, storage) = await _StartPrimaryStackAsync();
        var (owner, rows) = await _SeedOwnedRowsAsync(storage, "dead-node", incarnation: 5, _FutureLease());
        _SetSnapshots((owner, NodeLivenessState.Dead));
        await using var heldRow = await _HoldRowAsync(provider, rows, published);
        var (reclaimingHost, _) = await _BuildStackAsync(sharedStorage: null, commandTimeout: TimeSpan.FromSeconds(1));

        // when: the bridge gives up on the row at least once. It reads the snapshot once per pass, and a pass that waits
        // for the row ends only with the command timeout.
        await _StartBridgeAsync(reclaimingHost);
        await heldRow.WaitUntilWaitedForAsync(AbortToken);
        await Membership.WaitForSnapshotReadsAsync(Membership.SnapshotReads + 1, AbortToken);

        // then: a later pass reclaims the row
        await heldRow.ReleaseAsync(AbortToken);
        await _AssertRetriableAsync(storage, rows, expected: true, "a failed pass is repeated until no row is left");
    }

    [Guarantee("MSG-COORD-03")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_not_reclaim_a_held_row_when_its_transaction_leases_it_to_a_live_node(
        bool published
    )
    {
        // given: a reclaim that waits for the dead owner's row
        var (provider, storage) = await _StartPrimaryStackAsync();
        var (owner, rows) = await _SeedOwnedRowsAsync(storage, "dead-node", incarnation: 5, _FutureLease());
        var liveOwner = Membership.SetIdentity("live-node", incarnation: 1);
        await using var heldRow = await _HoldRowAsync(provider, rows, published);
        var reclaim = _ReclaimAsync(storage, owner, published);
        await heldRow.WaitUntilWaitedForAsync(AbortToken);

        // when: the transaction that holds the row leases it to a live node
        await heldRow.ChangeLeaseHolderAsync(Membership.OwnerTag(liveOwner), AbortToken);
        await heldRow.ReleaseAsync(AbortToken);

        // then
        (await reclaim).Should().Be(0);
        (await _IsRetriableAsync(storage, published ? rows.Published : rows.Received, published))
            .Should()
            .BeFalse("the reclaim decides on the row as the other transaction left it");
    }

    [Guarantee("MSG-COORD-07")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_reclaim_a_dead_owners_rows_when_another_nodes_row_has_an_uncommitted_change(
        bool published
    )
    {
        // given: a live node's row that an open transaction has changed
        var (provider, storage) = await _StartPrimaryStackAsync();
        var (owner, rows) = await _SeedOwnedRowsAsync(storage, "dead-node", incarnation: 5, _FutureLease());
        var (_, liveRows) = await _SeedOwnedRowsAsync(storage, "live-node", incarnation: 1, _FutureLease());
        var nextOwner = Membership.SetIdentity("live-node", incarnation: 2);
        await using var heldRow = await _HoldRowAsync(provider, liveRows, published);
        await heldRow.ChangeLeaseHolderAsync(Membership.OwnerTag(nextOwner), AbortToken);

        // when
        var reclaimed = await _ReclaimAsync(storage, owner, published);

        // then: the reclaim is done while that transaction is still open
        reclaimed.Should().Be(1);
        (await _IsRetriableAsync(storage, published ? rows.Published : rows.Received, published)).Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_recover_aged_out_owner_via_lease_floor()
    {
        // A dead owner that aged out of the snapshot before reclaim still recovers once its lease expires.
        var (_, storage) = await _StartPrimaryStackAsync();
        // Lease already expired and the owner is absent from the snapshot — the bridge cannot act, only the floor.
        var (_, rows) = await _SeedOwnedRowsAsync(storage, "aged-out-node", incarnation: 5, _ExpiredLease());
        _SetSnapshots();

        await _StartBridgeAsync(_providers[0]);

        await _AssertRetriableAsync(
            storage,
            rows,
            expected: true,
            "an expired lease is recovered by the per-row floor even with no bridge reclaim"
        );
    }

    [Guarantee("MSG-COORD-02")]
    [Fact]
    public virtual async Task should_reclaim_once_under_two_concurrent_bridges()
    {
        // Concurrency: two bridge hosts reclaiming the same Dead owner → rows reclaimed, no duplicate-thrash error
        // (the owner-scoped conditional UPDATE is idempotent).
        var (_, storage) = await _StartPrimaryStackAsync();
        var (owner, rows) = await _SeedOwnedRowsAsync(storage, "dead-node", incarnation: 5, _FutureLease());
        _SetSnapshots((owner, NodeLivenessState.Dead));

        // Second host: shares the same store (same InMemory instance, or same SQL database via the connection string).
        var (secondProvider, _) = await _BuildStackAsync(SharesStorageInstanceForConcurrency ? storage : null);

        await _StartBridgeAsync(_providers[0]);
        await _StartBridgeAsync(secondProvider);

        await _AssertRetriableAsync(storage, rows, expected: true);
    }

    [Fact]
    [Guarantee("MSG-COORD-04")]
    public async Task should_reclaim_a_killed_nodes_rows_once_through_a_real_coordination_provider()
    {
        if (CoordinationProvider is not { } coordinationProvider)
        {
            Assert.Skip("This store has no real coordination provider.");
            return;
        }

        // given: two hosts of one cluster on the real membership store, and a doomed node that registered and leased
        // a published and a received row for an hour
        var (doomedIdentity, survivorProvider, survivorStorage, rows) = await _SeedCoordinatedPairAsync(
            coordinationProvider
        );

        // when: the doomed node is killed, so it never beats again, and the survivor runs its dead-owner bridge
        await _StartBridgeAsync(survivorProvider);

        // then: once the store's clock declares the node dead, the survivor claims each of its rows, and only once
        await _AssertRetriableAsync(
            survivorStorage,
            rows,
            expected: true,
            "a killed node's row must return to the retry processor long before its lease ends"
        );
        await _AssertRetriableAsync(
            survivorStorage,
            rows,
            expected: false,
            "the survivor's claim leases the row, so it is not handed out a second time"
        );
        (await survivorProvider.GetRequiredService<INodeMembership>().GetLivenessSnapshotAsync(AbortToken))
            .Should()
            .Contain(node => node.Identity == doomedIdentity && node.State == NodeLivenessState.Dead);
    }

    [Fact]
    public async Task should_reclaim_a_killed_nodes_rows_through_the_derived_reconcile_interval()
    {
        if (CoordinationProvider is not { } coordinationProvider)
        {
            Assert.Skip("This store has no real coordination provider.");
            return;
        }

        // given: no reconcile interval is configured, so it follows the coordination retention window; no host beats,
        // so the doomed node's death reaches the survivor through the reconcile alone, never through a NodeLeft event
        var (_, survivorProvider, survivorStorage, rows) = await _SeedCoordinatedPairAsync(
            coordinationProvider,
            deriveReconcileInterval: true
        );

        // when
        await _StartBridgeAsync(survivorProvider);

        // then: a reconcile tick lands while the node is still observable as Dead, before its entry is pruned
        await _AssertRetriableAsync(
            survivorStorage,
            rows,
            expected: true,
            "the derived reconcile must observe the dead node inside its retention window"
        );
    }

    /// <summary>
    /// Holds the published or the received row of <paramref name="rows"/> in a transaction of its own, and skips the test
    /// on a store without one.
    /// </summary>
    private async Task<HeldMessageRow> _HoldRowAsync(
        IServiceProvider provider,
        (Guid Published, Guid Received) rows,
        bool published
    )
    {
        var connection = CreateStorageConnection();
        Assert.SkipWhen(connection is null, "No transaction can hold a row of this store.");
        var tables = provider.GetRequiredService<IStorageTableNames>();

        return await HeldMessageRow.HoldAsync(
            connection,
            published ? tables.GetPublishedTableName() : tables.GetReceivedTableName(),
            published ? rows.Published : rows.Received,
            AbortToken
        );
    }

    private Task<int> _ReclaimAsync(IDataStorage storage, NodeIdentity owner, bool published)
    {
        string[] owners = [Membership.OwnerTag(owner)];

        return published
            ? storage.ReclaimDeadPublishedOwnersAsync(owners, AbortToken).AsTask()
            : storage.ReclaimDeadReceivedOwnersAsync(owners, AbortToken).AsTask();
    }

    private void _SetSnapshots(params (NodeIdentity Owner, NodeLivenessState State)[] others)
    {
        var local = Membership.SetIdentity("local-node", incarnation: 1);
        Membership.SetSnapshot([
            ControlledNodeMembership.Snapshot(local, NodeLivenessState.Alive),
            .. others.Select(entry => ControlledNodeMembership.Snapshot(entry.Owner, entry.State)),
        ]);
    }

    private async Task _AssertRetriableAsync(
        IDataStorage storage,
        (Guid Published, Guid Received) rows,
        bool expected,
        string because = ""
    )
    {
        var pub = expected
            ? await _BecomesRetriableAsync(storage, rows.Published, published: true)
            : await _IsRetriableAsync(storage, rows.Published, published: true);
        var rec = expected
            ? await _BecomesRetriableAsync(storage, rows.Received, published: false)
            : await _IsRetriableAsync(storage, rows.Received, published: false);
        pub.Should().Be(expected, because);
        rec.Should().Be(expected, because);
    }

    private async Task<(
        NodeIdentity DoomedIdentity,
        IServiceProvider SurvivorProvider,
        IDataStorage SurvivorStorage,
        (Guid Published, Guid Received) Rows
    )> _SeedCoordinatedPairAsync(
        Action<HeadlessCoordinationSetupBuilder> coordinationProvider,
        bool deriveReconcileInterval = false
    )
    {
        var cluster = $"reclaim-{Guid.NewGuid():N}";
        var (doomedProvider, doomedStorage) = await _BuildCoordinatedStackAsync(
            "doomed-node",
            cluster,
            coordinationProvider,
            deriveReconcileInterval
        );
        var (survivorProvider, survivorStorage) = await _BuildCoordinatedStackAsync(
            "survivor-node",
            cluster,
            coordinationProvider,
            deriveReconcileInterval
        );
        await ResetStorageAsync(doomedStorage);
        var doomedIdentity = await doomedProvider.GetRequiredService<INodeMembership>().RegisterAsync(AbortToken);
        var rows = await _SeedLeasedRowsAsync(doomedStorage, "doomed-node", _FutureLease());
        return (doomedIdentity, survivorProvider, survivorStorage, rows);
    }

    private async Task<(IServiceProvider Provider, IDataStorage Storage)> _StartPrimaryStackAsync()
    {
        var stack = await _BuildStackAsync(sharedStorage: null);
        await ResetStorageAsync(stack.Storage);
        return stack;
    }

    private async Task<(IServiceProvider Provider, IDataStorage Storage)> _BuildStackAsync(
        IDataStorage? sharedStorage,
        TimeSpan? commandTimeout = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<INodeMembership>(Membership);
        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.DeadNodeReconcileInterval = _ReconcileInterval;
            setup.Options.CommandTimeout = commandTimeout ?? setup.Options.CommandTimeout;
            ConfigureStorage(setup);
        });

        // Concurrency second host on a per-instance store: override IDataStorage with the shared instance so both
        // bridges act on the same state. AddSingleton appended after AddHeadlessMessaging wins for GetRequiredService.
        if (sharedStorage is not null)
        {
            services.AddSingleton(sharedStorage);
        }

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);

        var storage = provider.GetRequiredService<IDataStorage>();

        if (sharedStorage is null)
        {
            await provider.ApplyMessagingSchemaAsync(AbortToken);
        }

        return (provider, storage);
    }

    private async Task _StartBridgeAsync(IServiceProvider provider)
    {
        // Resolve only the dead-owner recovery bridge from the hosted-service graph (the type is internal to
        // Coordination, so it is matched by the public IDeadOwnerRecoveryBridge marker) and start just it —
        // the Bootstrapper and processing servers stay unstarted, so no transport is required.
        var bridge = provider.GetServices<IHostedService>().First(host => host is IDeadOwnerRecoveryBridge);

        await bridge.StartAsync(AbortToken);
        _startedBridges.Add(bridge);
    }

    private async Task<(NodeIdentity Owner, (Guid Published, Guid Received) Rows)> _SeedOwnedRowsAsync(
        IDataStorage storage,
        string nodeId,
        long incarnation,
        TimeSpan leaseDuration
    )
    {
        // The store stamps Owner from the membership identity at lease time, so set it to the owner-to-seed first.
        var owner = Membership.SetIdentity(nodeId, incarnation);
        return (owner, await _SeedLeasedRowsAsync(storage, $"{nodeId}-{incarnation}", leaseDuration));
    }

    /// <summary>Seeds a published and a received retry row leased by whatever identity the storage's membership holds.</summary>
    private async Task<(Guid Published, Guid Received)> _SeedLeasedRowsAsync(
        IDataStorage storage,
        string rowPrefix,
        TimeSpan leaseDuration
    )
    {
        var published = await storage.StoreMessageAsync(
            $"{rowPrefix}-pub-{_NextId()}",
            _CreateMessage(),
            cancellationToken: AbortToken
        );
        await storage.ChangePublishStateAsync(
            published,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        (await storage.LeasePublishAsync(published, leaseDuration, AbortToken))
            .Should()
            .BeTrue("the seeded published row must be actively leased before reclaim runs");

        var received = await storage.StoreReceivedMessageAsync(
            $"{rowPrefix}-rec-{_NextId()}",
            $"{rowPrefix}-grp",
            _CreateMessage(),
            AbortToken
        );
        await storage.ChangeReceiveStateAsync(
            received,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        (await storage.LeaseReceiveAsync(received, leaseDuration, AbortToken))
            .Should()
            .BeTrue("the seeded received row must be actively leased before reclaim runs");

        return (published.StorageId, received.StorageId);
    }

    /// <summary>
    /// Builds a host whose membership is the real coordination provider, under <paramref name="nodeId"/> in
    /// <paramref name="cluster"/>. Its liveness thresholds are short so a node that stops beating reads as dead within
    /// about a second of the store's clock.
    /// </summary>
    private async Task<(IServiceProvider Provider, IDataStorage Storage)> _BuildCoordinatedStackAsync(
        string nodeId,
        string cluster,
        Action<HeadlessCoordinationSetupBuilder> coordinationProvider,
        bool deriveReconcileInterval = false
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddHeadlessHostIdentity(options => options.HostName = nodeId);
        services.AddHeadlessCoordination(setup =>
        {
            coordinationProvider(setup);
            setup.ConfigureOptions(options =>
            {
                options.ClusterName = cluster;
                options.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
                options.SuspicionThreshold = TimeSpan.FromMilliseconds(500);
                options.DeadThreshold = TimeSpan.FromSeconds(1);

                if (deriveReconcileInterval)
                {
                    // A dead identity stays observable for two seconds, so the derived reconcile runs every second.
                    options.DeadRetentionWindow = TimeSpan.FromSeconds(2);
                }
            });
            // Only the dead-owner bridge ever starts, and a killed node is one that stops beating, so no host beats.
            setup.DisableMembershipHeartbeat();
        });
        services.AddHeadlessMessaging(setup =>
        {
            // The reconcile also bounds its snapshot read, which reaches the real store here.
            setup.Options.DeadNodeReconcileInterval = deriveReconcileInterval ? null : TimeSpan.FromMilliseconds(250);
            ConfigureStorage(setup);
        });

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        await provider.ApplyMessagingSchemaAsync(AbortToken);

        return (provider, provider.GetRequiredService<IDataStorage>());
    }

    private async Task<bool> _BecomesRetriableAsync(IDataStorage storage, Guid storageId, bool published)
    {
        try
        {
            await Eventually.UntilAsync(
                _ => _IsRetriableAsync(storage, storageId, published),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: AbortToken
            );

            return true;
        }
        catch (TimeoutException)
        {
            return await _IsRetriableAsync(storage, storageId, published);
        }
    }

    private async Task<bool> _IsRetriableAsync(IDataStorage storage, Guid storageId, bool published)
    {
        // GetXxxMessagesOfNeedRetryAsync only returns rows whose lease is at/under now (reclaimed or floor-expired);
        // future-leased rows are excluded, so a single call is a faithful "is this row recoverable now?" probe.
        var retriable = published
            ? await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)
            : await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);

        return retriable.Any(message => message.StorageId == storageId);
    }

    private static TimeSpan _FutureLease() => TimeSpan.FromHours(1);

    /// <summary>
    /// A lease short enough to expire before the bridge looks at the row; a grant rejects a duration that is not
    /// positive, and the polling probe waits past this one.
    /// </summary>
    private static TimeSpan _ExpiredLease() => TimeSpan.FromMilliseconds(20);

    private static long _NextId() => Interlocked.Increment(ref _messageCounter);

    private static Message _CreateMessage()
    {
        var id = $"conformance-{Interlocked.Increment(ref _messageCounter)}";
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { MessagingHeaders.MessageId, id },
            { MessagingHeaders.MessageName, "TestMessage" },
            {
                MessagingHeaders.SentTime,
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture)
            },
        };

        return new Message(headers, new { Data = "test" });
    }
}
