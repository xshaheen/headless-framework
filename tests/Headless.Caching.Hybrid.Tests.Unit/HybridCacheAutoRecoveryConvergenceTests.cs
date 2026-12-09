// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Two-instance auto-recovery convergence suite. Two <see cref="HybridCache"/> nodes share one L2 backend
/// (each behind its own faultable facade) and one synchronous in-memory backplane bus, all driven by a single
/// <see cref="FakeTimeProvider"/> so every replay pass is deterministic.
/// </summary>
public sealed class HybridCacheAutoRecoveryConvergenceTests : TestBase
{
    private static readonly TimeSpan _Delay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _Ttl = TimeSpan.FromMinutes(30);

    [Fact]
    public async Task should_converge_on_last_writer_value_when_full_outage_writes_replay_oldest_writer_first()
    {
        // given — L2 and backplane both down for both nodes; A writes v-a, then B writes v-b 1s later
        await using var harness = new TwoNodeConvergenceHarness();
        var (a, b) = (harness.A, harness.B);
        harness.SetOutage(FakeBackplaneState.Down, l2FailWrites: true);
        var key = Faker.Random.AlphaNumeric(10);
        await harness.SeedDivergentWritesAsync(key, "v-a", "v-b", _Ttl, AbortToken);

        // then — each node holds its own L1 value and queued a SetEntry (failed publish never displaces value op)
        a.Cache.RecoveryQueue!.Count.Should().Be(1);
        b.Cache.RecoveryQueue!.Count.Should().Be(1);
        a.Cache.RecoveryQueue.GetKind(key).Should().Be(HybridCacheRecoveryKind.SetEntry);
        b.Cache.RecoveryQueue.GetKind(key).Should().Be(HybridCacheRecoveryKind.SetEntry);
        (await a.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-a");
        (await b.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");

        // when — both recover and the older writer (A) replays first
        harness.SetOutage(FakeBackplaneState.Up, l2FailWrites: false);
        await a.Cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — A's older invalidation must not conflict-drop B's newer pending write or wipe B's L1
        (await harness.SharedL2Backend.GetAsync<string>(key, AbortToken))
            .Value.Should()
            .Be("v-a");
        b.Cache.RecoveryQueue.Count.Should().Be(1, "A's older invalidation must not conflict-drop B's newer write");
        (await b.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");

        await b.Cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — last writer wins: B overwrites L2 and clears A's L1, so every tier converges on v-b
        a.Cache.RecoveryQueue.Count.Should().Be(0);
        b.Cache.RecoveryQueue.Count.Should().Be(0);
        a.L2.UpsertAttempts.Should().Be(1, "only the initial live write goes through the plain upsert");
        b.L2.UpsertAttempts.Should().Be(1, "only the initial live write goes through the plain upsert");
        a.L2.SetEntryAttempts.Should().Be(1, "the replay carries the original write stamps through SetEntry");
        b.L2.SetEntryAttempts.Should().Be(1, "the replay carries the original write stamps through SetEntry");
        (await a.L1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse("B's republish cleared A's L1");
        await harness.AssertConvergedAsync(key, "v-b", AbortToken);
    }

    [Fact]
    public async Task should_converge_on_last_writer_value_when_full_outage_writes_replay_newest_writer_first()
    {
        // given — same full-outage divergence as the oldest-first test
        await using var harness = new TwoNodeConvergenceHarness();
        var (a, b) = (harness.A, harness.B);
        harness.SetOutage(FakeBackplaneState.Down, l2FailWrites: true);
        var key = Faker.Random.AlphaNumeric(10);
        await harness.SeedDivergentWritesAsync(key, "v-a", "v-b", _Ttl, AbortToken);

        // when — both recover and the newer writer (B) replays first
        harness.SetOutage(FakeBackplaneState.Up, l2FailWrites: false);
        await b.Cache.RecoveryQueue!.ProcessAsync(AbortToken);

        // then — B's newer invalidation conflict-drops A's older queued write and clears A's L1
        a.Cache.RecoveryQueue!.Count.Should().Be(0, "A's older queued write lost the timestamp conflict check");
        (await a.L1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();

        await a.Cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — convergence is replay-order independent and v-a is never resurrected
        a.L2.UpsertAttempts.Should().Be(1, "the conflict-dropped write must never be replayed");
        a.L2.SetEntryAttempts.Should().Be(0, "the conflict-dropped write must never be replayed");
        await harness.AssertConvergedAsync(key, "v-b", AbortToken);
    }

    [Fact]
    public async Task should_stay_diverged_while_l2_down_after_backplane_restore_then_converge_on_last_recovered_writer()
    {
        // given — L2 down for both nodes and backplane partitioned (Lossy)
        await using var harness = new TwoNodeConvergenceHarness();
        var (a, b) = (harness.A, harness.B);
        harness.SetOutage(FakeBackplaneState.Lossy, l2FailWrites: true);
        var key = Faker.Random.AlphaNumeric(10);
        await harness.SeedDivergentWritesAsync(key, "v-a", "v-b", _Ttl, AbortToken);

        a.Cache.RecoveryQueue!.Count.Should().Be(1);
        b.Cache.RecoveryQueue!.Count.Should().Be(1);
        a.L2.UpsertAttempts.Should().Be(1);
        b.L2.UpsertAttempts.Should().Be(1);

        // when — only backplane recovers and one cadence elapses
        harness.Bus.State = FakeBackplaneState.Up;
        harness.Time.Advance(_Delay);

        // then — replays keep failing and each node still serves its own value
        a.Cache.RecoveryQueue.Count.Should().Be(1);
        b.Cache.RecoveryQueue.Count.Should().Be(1);
        a.L2.SetEntryAttempts.Should().Be(1, "exactly one failed replay attempt ran");
        b.L2.SetEntryAttempts.Should().Be(1, "exactly one failed replay attempt ran");
        (await a.Cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-a");
        (await b.Cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");

        // and — failure barrier is honored before the next cadence elapses
        await a.Cache.RecoveryQueue.ProcessAsync(AbortToken);
        await b.Cache.RecoveryQueue.ProcessAsync(AbortToken);
        a.L2.SetEntryAttempts.Should().Be(1, "no replay attempt is allowed before the barrier elapses");
        b.L2.SetEntryAttempts.Should().Be(1, "no replay attempt is allowed before the barrier elapses");

        // when — A's L2 recovers first
        a.L2.FailWrites = false;
        harness.Time.Advance(_Delay);

        // then — A lands in L2 while B keeps its newer pending write and L1 copy
        (await harness.SharedL2Backend.GetAsync<string>(key, AbortToken))
            .Value.Should()
            .Be("v-a");
        a.Cache.RecoveryQueue.Count.Should().Be(0);
        b.Cache.RecoveryQueue.Count.Should().Be(1);
        b.L2.SetEntryAttempts.Should().Be(2);
        (await b.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");

        // when — B's L2 recovers last
        b.L2.FailWrites = false;
        harness.Time.Advance(_Delay);

        // then — B wins L2 and clears A's stale L1 so both converge immediately
        b.Cache.RecoveryQueue.Count.Should().Be(0);
        (await a.L1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        await harness.AssertConvergedAsync(key, "v-b", AbortToken);
    }

    [Fact]
    public async Task should_drop_queued_write_and_converge_on_peer_value_when_newer_foreign_write_wins_the_key()
    {
        // given — only A's L2 connection is down; B's L2 and the backplane are healthy
        await using var harness = new TwoNodeConvergenceHarness();
        var (a, b) = (harness.A, harness.B);
        a.L2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        await a.Cache.UpsertAsync(key, "v-a", _Ttl, AbortToken);
        a.Cache.RecoveryQueue!.Count.Should().Be(1);
        a.L2.UpsertAttempts.Should().Be(1);

        // when — B writes the same key before A's replay; B's invalidation reaches A
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await b.Cache.UpsertAsync(key, "v-b", _Ttl, AbortToken);

        // then — A's queued item is conflict-dropped and its L1 invalidated
        a.Cache.RecoveryQueue.Count.Should().Be(0);
        (await a.L1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();

        // when — A's L2 recovers and replays
        await harness.RecoverAndReplayAsync(a, _Delay, AbortToken);

        // then — v-a is never resurrected and A converges on v-b
        a.L2.UpsertAttempts.Should().Be(1, "the conflict-dropped write must never be replayed");
        (await harness.SharedL2Backend.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");
        (await a.Cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");
    }

    [Fact]
    public async Task should_not_replay_a_queued_upsert_that_a_peer_clear_invalidated_during_the_outage()
    {
        // given — only A's L2 connection is down; A writes a value that queues for replay
        await using var harness = new TwoNodeConvergenceHarness();
        var (a, b) = (harness.A, harness.B);
        a.L2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        await a.Cache.UpsertAsync(key, "v-a", _Ttl, AbortToken);
        a.Cache.RecoveryQueue!.Count.Should().Be(1);

        // when — B clears after A's write; A's L1 is invalidated, then A's L2 recovers and replays
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await b.Cache.ClearAsync(AbortToken);
        (await a.Cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        await harness.RecoverAndReplayAsync(a, _Delay, AbortToken);

        // then — cleared write is not replayed and the clear holds everywhere
        a.L2.UpsertAttempts.Should().Be(1, "the cleared write must not be replayed");
        a.L2.SetEntryAttempts.Should().Be(0, "the cleared write must not be replayed");
        (await harness.SharedL2Backend.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await a.Cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await b.Cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_order_replayed_upsert_against_unseen_l2_clear_by_original_write_time(bool clearAfterWrite)
    {
        // given — shared L2 clear happens directly on L2 (no broadcast to A) either after or before A's queued write
        await using var harness = new TwoNodeConvergenceHarness();
        var (a, b) = (harness.A, harness.B);
        var key = Faker.Random.AlphaNumeric(10);

        if (!clearAfterWrite)
        {
            await harness.SharedL2Backend.ClearAsync(AbortToken);
            harness.Time.Advance(TimeSpan.FromSeconds(1));
        }

        a.L2.FailWrites = true;
        await a.Cache.UpsertAsync(key, "v-a", _Ttl, AbortToken);
        a.Cache.RecoveryQueue!.Count.Should().Be(1);

        if (clearAfterWrite)
        {
            harness.Time.Advance(TimeSpan.FromSeconds(1));
            await harness.SharedL2Backend.ClearAsync(AbortToken);
            harness.Time.Advance(TimeSpan.FromSeconds(1));
        }

        // when — A's L2 recovers and replays
        await harness.RecoverAndReplayAsync(a, _Delay, AbortToken);

        // then — original write time decides whether the clear or the replayed value wins
        a.Cache.RecoveryQueue.Count.Should().Be(0);
        a.L2.SetEntryAttempts.Should().Be(1, "the queued write replayed once, through SetEntry");

        if (clearAfterWrite)
        {
            (await harness.SharedL2Backend.GetAsync<string>(key, AbortToken))
                .HasValue.Should()
                .BeFalse("the clear was issued after the original write");
            (await b.Cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        }
        else
        {
            (await harness.SharedL2Backend.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-a");
            (await b.Cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-a");
        }
    }

    [Fact]
    public async Task should_drop_peer_stale_l1_copy_when_factory_write_publishes_invalidation()
    {
        // given — every dependency healthy; B holds a stale L1-only copy of the key
        await using var harness = new TwoNodeConvergenceHarness();
        var (a, b) = (harness.A, harness.B);
        var key = Faker.Random.AlphaNumeric(10);
        await b.L1.UpsertAsync(key, "stale", TimeSpan.FromMinutes(5), AbortToken);

        // when — A produces the fresh value through the factory path
        var result = await a.Cache.GetOrAddAsync(key, _ => new ValueTask<string?>("fresh"), _Ttl, AbortToken);

        // then — B's stale L1 copy is dropped and B's next read converges and re-fills L1
        result.Value.Should().Be("fresh");
        b.Cache.InvalidateCacheCalls.Should().Be(1);
        (await b.L1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await b.Cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("fresh");
        (await b.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("fresh");
    }

    [Fact]
    public async Task should_give_up_loudly_after_max_retries_with_bounded_attempts_and_leave_instances_divergent()
    {
        // given — A's L2 stays down past the retry budget; backplane is healthy
        await using var harness = new TwoNodeConvergenceHarness(static o => o.AutoRecoveryMaxRetries = 2);
        var (a, b) = (harness.A, harness.B);
        a.L2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        await a.Cache.UpsertAsync(key, "v-a", _Ttl, AbortToken);
        a.L2.UpsertAttempts.Should().Be(1);
        a.Cache.RecoveryQueue!.Count.Should().Be(1);

        // when — first failed replay pass leaves one retry; second exhausts the budget
        harness.Time.Advance(_Delay);
        a.L2.SetEntryAttempts.Should().Be(1);
        a.Cache.RecoveryQueue.Count.Should().Be(1);

        harness.Time.Advance(_Delay);

        // then — item dropped loudly with bounded attempts and permanent divergence
        a.L2.SetEntryAttempts.Should().Be(2);
        a.Cache.RecoveryQueue.Count.Should().Be(0);
        a.Logs.Entries.Should()
            .ContainSingle(e => e.Level == LogLevel.Warning && e.EventId.Name == "AutoRecoveryItemDroppedAfterRetries");

        harness.Time.Advance(_Delay);
        harness.Time.Advance(_Delay);
        a.L2.UpsertAttempts.Should().Be(1, "only the initial live write goes through the plain upsert");
        a.L2.SetEntryAttempts.Should().Be(2, "auto-recovery gave up; no further replay attempts are made");
        (await a.Cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-a");
        (await b.Cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await harness.SharedL2Backend.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_stay_divergent_when_auto_recovery_disabled_and_backplane_recovers_after_outage()
    {
        // given — negative control: auto-recovery OFF on both nodes, backplane down, L2 healthy
        await using var harness = new TwoNodeConvergenceHarness(static o => o.EnableAutoRecovery = false);
        var (a, b) = (harness.A, harness.B);
        harness.Bus.State = FakeBackplaneState.Down;
        var key = Faker.Random.AlphaNumeric(10);

        await a.Cache.UpsertAsync(key, "v-seed", _Ttl, AbortToken);
        await b.Cache.GetOrAddAsync(key, _ => new ValueTask<string?>("v-seed"), _Ttl, AbortToken);
        (await a.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-seed");
        (await b.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-seed");

        // when — divergent writes during backplane outage, then backplane recovers and time advances
        await harness.SeedDivergentWritesAsync(key, "v-a", "v-b", _Ttl, AbortToken);
        a.Cache.RecoveryQueue.Should().BeNull("auto-recovery is disabled, so no replay machinery exists");
        b.Cache.RecoveryQueue.Should().BeNull();
        (await a.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-a");
        (await b.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");

        harness.Bus.State = FakeBackplaneState.Up;
        harness.Time.Advance(_Delay);
        harness.Time.Advance(_Delay);

        // then — disabled auto-recovery does not replay or republish; instances stay divergent
        a.Cache.RecoveryQueue.Should().BeNull();
        b.Cache.RecoveryQueue.Should().BeNull();
        (await a.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-a", "no republish ever evicted A's L1");
        (await b.L1.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");
        (await a.Cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-a", "A serves its divergent L1 copy");
        (await b.Cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");
        (await harness.SharedL2Backend.GetAsync<string>(key, AbortToken)).Value.Should().Be("v-b");
    }
}

/// <summary>One node of the two-instance harness: the cache, its private L1, its L2 facade, and its log capture.</summary>
internal sealed record ConvergenceNode(
    HybridCache Cache,
    InMemoryCache L1,
    TogglableRemoteCache L2,
    RecordingLoggerProvider Logs
);

/// <summary>
/// Deterministic two-instance harness: nodes A and B with auto-recovery enabled, each with its own L1, both
/// behind per-instance faultable facades over one shared L2 backend, one shared synchronous backplane bus, and
/// one shared <see cref="FakeTimeProvider"/> driving both recovery timer loops.
/// </summary>
internal sealed class TwoNodeConvergenceHarness : IAsyncDisposable
{
    public TwoNodeConvergenceHarness(Action<HybridCacheOptions>? configure = null)
    {
        SharedL2Backend = new InMemoryCache(Time, new InMemoryCacheOptions { CloneValues = true });
        A = _CreateNode("node-a", configure);
        B = _CreateNode("node-b", configure);
        Bus.Attach(A.Cache);
        Bus.Attach(B.Cache);
    }

    public FakeTimeProvider Time { get; } = new();

    public InMemoryCache SharedL2Backend { get; }

    public FakeBackplane Bus { get; } = new();

    public ConvergenceNode A { get; }

    public ConvergenceNode B { get; }

    public void SetOutage(FakeBackplaneState busState, bool l2FailWrites)
    {
        Bus.State = busState;
        A.L2.FailWrites = l2FailWrites;
        B.L2.FailWrites = l2FailWrites;
    }

    public async ValueTask SeedDivergentWritesAsync(
        string key,
        string valueA,
        string valueB,
        TimeSpan ttl,
        CancellationToken cancellationToken
    )
    {
        await A.Cache.UpsertAsync(key, valueA, ttl, cancellationToken);
        Time.Advance(TimeSpan.FromSeconds(1));
        await B.Cache.UpsertAsync(key, valueB, ttl, cancellationToken);
    }

    public async ValueTask RecoverAndReplayAsync(
        ConvergenceNode node,
        TimeSpan delay,
        CancellationToken cancellationToken
    )
    {
        node.L2.FailWrites = false;
        Time.Advance(delay);
        await node.Cache.RecoveryQueue!.ProcessAsync(cancellationToken);
    }

    public async ValueTask AssertConvergedAsync(string key, string expected, CancellationToken cancellationToken)
    {
        (await A.Cache.GetAsync<string>(key, cancellationToken)).Value.Should().Be(expected);
        (await B.Cache.GetAsync<string>(key, cancellationToken)).Value.Should().Be(expected);
        (await SharedL2Backend.GetAsync<string>(key, cancellationToken)).Value.Should().Be(expected);
    }

    private ConvergenceNode _CreateNode(string instanceId, Action<HybridCacheOptions>? configure)
    {
        var options = new HybridCacheOptions { EnableAutoRecovery = true, InstanceId = instanceId };
        configure?.Invoke(options);

#pragma warning disable CA2000 // Ownership transfers to ConvergenceNode and is disposed in TwoNodeConvergenceHarness.DisposeAsync.
        var l1 = new InMemoryCache(Time, new InMemoryCacheOptions { CloneValues = true });
        var l2 = new TogglableRemoteCache(SharedL2Backend);
        var logs = new RecordingLoggerProvider();
        var cache = new HybridCache(l1, l2, Bus, options, logs.CreateLogger<HybridCache>(), Time);
#pragma warning restore CA2000
        return new ConvergenceNode(cache, l1, l2, logs);
    }

    public async ValueTask DisposeAsync()
    {
        await A.Cache.DisposeAsync();
        await B.Cache.DisposeAsync();
        A.L1.Dispose();
        B.L1.Dispose();
        A.L2.Dispose();
        B.L2.Dispose();
        A.Logs.Dispose();
        B.Logs.Dispose();
        SharedL2Backend.Dispose();
    }
}
