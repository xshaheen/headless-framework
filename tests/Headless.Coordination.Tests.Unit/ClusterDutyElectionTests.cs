// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Coordination;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class ClusterDutyElectionTests : TestBase
{
    private const string _Duty = "jobs.stall-reclaim";
    private static readonly TimeSpan _Interval = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task should_run_each_interval_on_the_top_ranked_host_only()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b", "node-c");
        var top = _RankedHosts(cluster, _Duty)[0];

        // a cold cluster lets the next host run once while the holder's first progress is still unpublished
        await cluster.RunAsync(loops, _Interval, AbortToken);

        // when
        var runs = await cluster.RunAsync(loops, 10 * _Interval, AbortToken);

        // then
        runs.Should().HaveCount(10);
        runs.Should().OnlyContain(run => run.Host == top);
    }

    [Fact]
    public void should_spread_duties_across_hosts_and_move_only_the_duties_a_departed_host_held()
    {
        // given
        NodeIdentity[] hosts = [_Identity("node-a"), _Identity("node-b"), _Identity("node-c")];
        string[] duties = ["duty-0", "duty-1", "duty-2", "duty-3", "duty-4"];
        var holders = duties.ToDictionary(duty => duty, duty => _Holder(duty, hosts));
        var departed = holders["duty-0"];

        // when
        var remaining = hosts.Where(host => host != departed).ToArray();
        var holdersAfter = duties.ToDictionary(duty => duty, duty => _Holder(duty, remaining));

        // then
        holders.Values.Distinct().Should().HaveCountGreaterThan(1);

        foreach (var duty in duties)
        {
            if (holders[duty] == departed)
            {
                holdersAfter[duty].Should().NotBe(departed);
            }
            else
            {
                holdersAfter[duty].Should().Be(holders[duty], "a duty the departed host did not hold stays put");
            }
        }
    }

    [Fact]
    public async Task should_elect_only_among_hosts_that_declared_the_duty()
    {
        // given a duty that node-c would hold if it declared it
        var duty = _DutyTopRankedBy("node-c", "node-a", "node-b");
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, duty, "node-a", "node-b");
        var nodeC = await cluster.AddHostAsync("node-c", cancellationToken: AbortToken);
        using var otherDuty = nodeC.Election.Declare("messaging.collector", _Interval);
        await cluster.RunAsync(loops, _Interval, AbortToken);

        // when
        var runs = await cluster.RunAsync(loops, 5 * _Interval, AbortToken);

        // then
        runs.Should().HaveCount(5);
        runs.Select(run => run.Host).Distinct().Should().ContainSingle().Which.Should().NotBe(nodeC);
    }

    [Fact]
    public async Task should_take_over_a_hung_holder_within_the_bound_and_hand_back_once_it_progresses()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b", "node-c");
        var ranked = _RankedHosts(cluster, _Duty);
        var warmUp = await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        var holderLoop = loops.Single(loop => loop.Host == ranked[0]);

        // when the holder's loop hangs after its last run while its heartbeat continues
        var logCountBeforeHang = cluster.Logs.Entries.Count;
        holderLoop.Mode = DutyLoopMode.Hung;
        var hungAt = warmUp.Last(run => run.Host == ranked[0]).At;
        var duringHang = await cluster.RunAsync(loops, 10 * _Interval, AbortToken);

        // then the next-ranked host takes over within the bound, keeps running at the normal interval, and the host
        // below it never runs
        duringHang.Should().HaveCountGreaterThanOrEqualTo(6).And.OnlyContain(run => run.Host == ranked[1]);
        duringHang[0].At.Should().BeLessThanOrEqualTo(hungAt + _HungBound(cluster.Options));

        for (var i = 1; i < duringHang.Count; i++)
        {
            (duringHang[i].At - duringHang[i - 1].At).Should().Be(_Interval);
        }

        cluster
            .Logs.Entries.Skip(logCountBeforeHang)
            .Where(entry => entry.EventId.Id == 16 && entry.Level == LogLevel.Warning)
            .Should()
            .ContainSingle();

        // when the holder makes progress again
        holderLoop.Mode = DutyLoopMode.Healthy;
        await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        var afterRecovery = await cluster.RunAsync(loops, 10 * _Interval, AbortToken);

        // then only the holder runs and the standby says it stepped back
        afterRecovery.Should().HaveCount(10).And.OnlyContain(run => run.Host == ranked[0]);
        cluster.Logs.Entries.Should().Contain(entry => entry.EventId.Id == 17 && entry.Level == LogLevel.Information);
    }

    [Fact]
    public async Task should_take_over_from_a_holder_whose_every_run_fails()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b", "node-c");
        var ranked = _RankedHosts(cluster, _Duty);
        var warmUp = await cluster.RunAsync(loops, 2 * _Interval, AbortToken);

        // when
        loops.Single(loop => loop.Host == ranked[0]).Mode = DutyLoopMode.Failing;
        var failingSince = warmUp.Last(run => run.Host == ranked[0]).At;
        var runs = await cluster.RunAsync(loops, 10 * _Interval, AbortToken);

        // then
        runs.Should().Contain(run => run.Host == ranked[1]);
        runs.First(run => run.Host == ranked[1])
            .At.Should()
            .BeLessThanOrEqualTo(failingSince + _HungBound(cluster.Options));

        runs.Should().NotContain(run => run.Host == ranked[2]);
    }

    [Fact]
    public async Task should_keep_the_takeover_bound_when_a_host_joins_during_a_hang()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b", "node-c");
        var ranked = _RankedHosts(cluster, _Duty);
        var warmUp = await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        loops.Single(loop => loop.Host == ranked[0]).Mode = DutyLoopMode.Hung;
        var hungAt = warmUp.Last(run => run.Host == ranked[0]).At;
        var runs = await cluster.RunAsync(loops, 2 * _Interval, AbortToken);

        // when a host that ranks below the hung holder declares the duty just before the takeover window ends
        var joinerName = _NodeRankedBelow(_Duty, ranked[0]);
        var joiner = await cluster.AddHostAsync(joinerName, cancellationToken: AbortToken);
        var joinerLoop = new DutyLoop(joiner, joiner.Election.Declare(_Duty, _Interval), _Interval)
        {
            NextDueAt = cluster.Elapsed + _Interval,
        };
        runs.AddRange(await cluster.RunAsync([.. loops, joinerLoop], 8 * _Interval, AbortToken));

        // then a host other than the hung holder still runs the duty within the bound
        runs.Should().NotBeEmpty();
        runs[0].Host.Should().NotBe(ranked[0]);
        runs[0].At.Should().BeLessThanOrEqualTo(hungAt + _HungBound(cluster.Options));
    }

    [Fact]
    public async Task should_hand_the_duty_to_the_next_host_once_the_holder_stops_heartbeating()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b", "node-c");
        var ranked = _RankedHosts(cluster, _Duty);
        await cluster.RunAsync(loops, 2 * _Interval, AbortToken);

        // when the holder's process stops
        ranked[0].Running = false;
        loops.Single(loop => loop.Host == ranked[0]).Mode = DutyLoopMode.Hung;
        var stoppedAt = cluster.Elapsed;
        var runs = await cluster.RunAsync(loops, 5 * _Interval, AbortToken);

        // then the next host holds it as soon as the store reads the holder as suspected
        var options = cluster.Options;
        runs.Should().NotBeEmpty().And.OnlyContain(run => run.Host == ranked[1]);
        runs[0]
            .At.Should()
            .BeLessThanOrEqualTo(stoppedAt + options.SuspicionThreshold + options.HeartbeatInterval + _Interval);
    }

    [Theory]
    [InlineData("duty-0")]
    [InlineData("duty-1")]
    [InlineData("duty-2")]
    public async Task should_read_the_holder_from_the_snapshot_as_the_host_that_runs_the_duty(string dutyName)
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, dutyName, "node-a", "node-b", "node-c");
        await cluster.RunAsync(loops, 2 * _Interval, AbortToken);

        // when
        var runs = await cluster.RunAsync(loops, 3 * _Interval, AbortToken);
        var holder = ClusterDutyRank.Holder(dutyName, await cluster.Store.ReadLivenessAsync(AbortToken));

        // then
        runs.Should().NotBeEmpty().And.OnlyContain(run => run.Host.Identity == holder);

        // when the holder's process stops and the store no longer reads it as alive
        var stopped = loops.Single(loop => loop.Host.Identity == holder);
        stopped.Host.Running = false;
        stopped.Mode = DutyLoopMode.Hung;
        await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        var runsAfter = await cluster.RunAsync(loops, 3 * _Interval, AbortToken);
        var holderAfter = ClusterDutyRank.Holder(dutyName, await cluster.Store.ReadLivenessAsync(AbortToken));

        // then
        holderAfter.Should().NotBeNull().And.NotBe(holder);
        runsAfter.Should().NotBeEmpty().And.OnlyContain(run => run.Host.Identity == holderAfter);
    }

    [Fact]
    public async Task should_keep_naming_a_hung_host_as_the_holder_while_another_host_runs_the_duty()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b", "node-c");
        var ranked = _RankedHosts(cluster, _Duty);
        await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        loops.Single(loop => loop.Host == ranked[0]).Mode = DutyLoopMode.Hung;

        // when
        var runs = await cluster.RunAsync(loops, 10 * _Interval, AbortToken);
        var holder = ClusterDutyRank.Holder(_Duty, await cluster.Store.ReadLivenessAsync(AbortToken));

        // then
        runs.Should().NotBeEmpty().And.OnlyContain(run => run.Host == ranked[1]);
        holder.Should().Be(ranked[0].Identity);
    }

    [Fact]
    public async Task should_read_no_holder_when_no_alive_host_declares_the_duty()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b");
        await cluster.RunAsync(loops, _Interval, AbortToken);

        // when every host stops beating
        cluster.Advance(cluster.Options.SuspicionThreshold + TimeSpan.FromSeconds(1));
        var snapshot = await cluster.Store.ReadLivenessAsync(AbortToken);

        // then
        snapshot.Should().OnlyContain(node => node.DutyAges.ContainsKey(_Duty));
        ClusterDutyRank.Holder(_Duty, snapshot).Should().BeNull();
    }

    [Fact]
    public async Task should_run_when_the_host_does_not_heartbeat_even_though_its_snapshot_is_fresh()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b");
        await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        var silent = await cluster.AddHostAsync("node-silent", heartbeatEnabled: false, cancellationToken: AbortToken);
        using var duty = silent.Election.Declare(_Duty, _Interval);

        // when
        await cluster.BeatAllAsync(AbortToken);

        // then
        silent.Membership.TryGetLatestLivenessRead(out _, out _).Should().BeTrue();
        duty.ShouldRun().Should().BeTrue();
    }

    [Fact]
    public async Task should_run_before_the_first_liveness_read()
    {
        using var cluster = new DutyElectionCluster();
        var host = await cluster.AddHostAsync("node-a", cancellationToken: AbortToken);
        using var duty = host.Election.Declare(_Duty, _Interval);

        duty.ShouldRun().Should().BeTrue();
    }

    [Fact]
    public async Task should_run_when_its_latest_liveness_read_is_older_than_the_dead_threshold()
    {
        // given a standby host that skips while its read is fresh
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b");
        await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        var standby = loops.Single(loop => loop.Host == _RankedHosts(cluster, _Duty)[1]).Duty;
        standby.ShouldRun().Should().BeFalse();

        // when
        cluster.Advance(cluster.Options.DeadThreshold + TimeSpan.FromSeconds(1));

        // then
        standby.ShouldRun().Should().BeTrue();
    }

    [Fact]
    public async Task should_run_when_no_live_host_has_published_the_duty()
    {
        // given hosts that beat before anyone declared the duty
        using var cluster = new DutyElectionCluster();
        var nodeA = await cluster.AddHostAsync("node-a", cancellationToken: AbortToken);
        await cluster.AddHostAsync("node-b", cancellationToken: AbortToken);
        await cluster.BeatAllAsync(AbortToken);

        // when
        using var duty = nodeA.Election.Declare(_Duty, _Interval);

        // then
        duty.ShouldRun().Should().BeTrue();
    }

    [Fact]
    public async Task should_skip_until_its_own_beat_publishes_the_duty_while_other_hosts_hold_it()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b");
        await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        var late = await cluster.AddHostAsync("node-late", cancellationToken: AbortToken);
        await late.BeatAsync(AbortToken);

        // when
        using var duty = late.Election.Declare(_Duty, _Interval);

        // then
        duty.ShouldRun().Should().BeFalse();
        cluster.Logs.Entries.Should().Contain(entry => entry.EventId.Id == 19);
    }

    [Fact]
    public async Task should_elect_one_host_when_their_app_clocks_disagree()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var ahead = await cluster.AddHostAsync(
            "node-a",
            appClockOffset: TimeSpan.FromMinutes(10),
            cancellationToken: AbortToken
        );
        var behind = await cluster.AddHostAsync(
            "node-b",
            appClockOffset: TimeSpan.FromMinutes(-10),
            cancellationToken: AbortToken
        );
        DutyLoop[] loops =
        [
            new(ahead, ahead.Election.Declare(_Duty, _Interval), _Interval),
            new(behind, behind.Election.Declare(_Duty, _Interval), _Interval),
        ];
        await cluster.BeatAllAsync(AbortToken);
        await cluster.RunAsync(loops, _Interval, AbortToken);

        // when
        var runs = await cluster.RunAsync(loops, 10 * _Interval, AbortToken);

        // then
        runs.Should().HaveCount(10);
        runs.Select(run => run.Host).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task should_publish_a_declared_duty_until_its_handle_is_disposed()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var host = await cluster.AddHostAsync("node-a", cancellationToken: AbortToken);
        var duty = host.Election.Declare(_Duty, _Interval);

        // when, then
        var redeclare = () => host.Election.Declare(_Duty, _Interval);
        redeclare.Should().Throw<InvalidOperationException>();

        await host.BeatAsync(AbortToken);
        (await _PublishedAsync(host)).Should().ContainKey(_Duty);

        duty.Dispose();
        await host.BeatAsync(AbortToken);
        (await _PublishedAsync(host)).Should().NotContainKey(_Duty);

        var askDisposed = () => duty.ShouldRun();
        askDisposed.Should().Throw<ObjectDisposedException>();

        using var again = host.Election.Declare(_Duty, _Interval);
        again.Name.Should().Be(_Duty);
    }

    [Fact]
    public async Task should_publish_a_duty_that_never_progressed_as_at_least_one_takeover_window_old()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var host = await cluster.AddHostAsync("node-a", cancellationToken: AbortToken);
        using var duty = host.Election.Declare(_Duty, _Interval);
        var takeoverWindow = _Interval + _Interval + cluster.Options.DeadThreshold;

        // when
        await host.BeatAsync(AbortToken);
        var beforeProgress = (await _PublishedAsync(host))[_Duty];
        duty.RecordProgress();
        cluster.Advance(TimeSpan.FromSeconds(2));
        await host.BeatAsync(AbortToken);
        var afterProgress = (await _PublishedAsync(host))[_Duty];

        // then
        beforeProgress.Should().BeGreaterThanOrEqualTo(takeoverWindow);
        afterProgress.Should().Be(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" padded")]
    [InlineData("padded ")]
    public async Task should_reject_an_unusable_duty_name(string name)
    {
        using var cluster = new DutyElectionCluster();
        var host = await cluster.AddHostAsync("node-a", cancellationToken: AbortToken);
        IClusterDutyElection[] elections = [host.Election, new LocalClusterDutyElection()];

        foreach (var election in elections)
        {
            var declare = () => election.Declare(name, _Interval);
            declare.Should().Throw<ArgumentException>();
        }
    }

    [Theory]
    [InlineData(0x0000)]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public async Task should_reject_a_duty_name_with_unportable_characters(int invalidCodeUnit)
    {
        var name = "jobs.cleanup" + (char)invalidCodeUnit;
        using var cluster = new DutyElectionCluster();
        var host = await cluster.AddHostAsync("node-a", cancellationToken: AbortToken);
        IClusterDutyElection[] elections = [host.Election, new LocalClusterDutyElection()];

        foreach (var election in elections)
        {
            var declare = () => election.Declare(name, _Interval);
            declare.Should().Throw<ArgumentException>();
        }
    }

    [Fact]
    public async Task should_reject_a_long_duty_name_or_a_negative_interval_and_accept_a_zero_one()
    {
        using var cluster = new DutyElectionCluster();
        var host = await cluster.AddHostAsync("node-a", cancellationToken: AbortToken);
        IClusterDutyElection[] elections = [host.Election, new LocalClusterDutyElection()];

        foreach (var election in elections)
        {
            var tooLong = () => election.Declare(new string('d', 201), _Interval);
            var negativeInterval = () => election.Declare(_Duty, TimeSpan.FromSeconds(-1));

            tooLong.Should().Throw<ArgumentException>();
            negativeInterval.Should().Throw<ArgumentOutOfRangeException>();

            using var backToBack = election.Declare(_Duty, TimeSpan.Zero);
            backToBack.ShouldRun().Should().BeTrue();
        }
    }

    [Fact]
    public void should_always_run_a_local_duty_and_allow_it_again_after_dispose()
    {
        // given
        var election = new LocalClusterDutyElection();
        var duty = election.Declare(_Duty, _Interval);

        // when, then
        duty.ShouldRun().Should().BeTrue();
        duty.RecordProgress();
        duty.ShouldRun().Should().BeTrue();

        var redeclare = () => election.Declare(_Duty, _Interval);
        redeclare.Should().Throw<InvalidOperationException>();

        duty.Dispose();
        var askDisposed = () => duty.ShouldRun();
        askDisposed.Should().Throw<ObjectDisposedException>();

        using var again = election.Declare(_Duty, _Interval);
        again.ShouldRun().Should().BeTrue();
    }

    [Fact]
    public async Task should_let_the_third_host_take_over_only_once_both_hosts_above_it_stall()
    {
        // given
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b", "node-c");
        var ranked = _RankedHosts(cluster, _Duty);
        var warmUp = await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        var hungAt = warmUp.Last(run => run.Host == ranked[0]).At;

        // when the two hosts ranked above it hang while they keep beating
        loops.Single(loop => loop.Host == ranked[0]).Mode = DutyLoopMode.Hung;
        loops.Single(loop => loop.Host == ranked[1]).Mode = DutyLoopMode.Hung;
        var runs = await cluster.RunAsync(loops, 10 * _Interval, AbortToken);

        // then rank 2 waits out two takeover windows, then takes over within the bound
        var takeoverWindow = _Interval + _Interval + cluster.Options.DeadThreshold;
        runs.Should().NotBeEmpty().And.OnlyContain(run => run.Host == ranked[2]);
        runs[0].At.Should().BeGreaterThan(hungAt + (2 * takeoverWindow));
        runs[0]
            .At.Should()
            .BeLessThanOrEqualTo(hungAt + (2 * takeoverWindow) + cluster.Options.HeartbeatInterval + _Interval);
    }

    [Fact]
    public async Task should_skip_without_a_live_identity_while_others_hold_the_duty_and_run_once_its_read_is_stale()
    {
        // given a host that left membership but still reads a fresh snapshot of the hosts that hold the duty
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b", "node-c");
        await cluster.RunAsync(loops, 2 * _Interval, AbortToken);
        var leaving = loops[0];
        await leaving.Host.Membership.LeaveAsync(AbortToken);
        await leaving.Host.Membership.GetLivenessSnapshotAsync(AbortToken);
        leaving.Host.Membership.Identity.Should().BeNull();

        // when, then
        leaving.Duty.ShouldRun().Should().BeFalse();

        cluster.Advance(cluster.Options.DeadThreshold + TimeSpan.FromSeconds(1));
        leaving.Duty.ShouldRun().Should().BeTrue();
    }

    [Fact]
    public async Task should_not_underestimate_peer_age_when_a_non_heartbeat_read_refreshes_the_snapshot_between_beats()
    {
        // given a hung holder whose last beat published an age 5 seconds short of the takeover window
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b");
        var ranked = _RankedHosts(cluster, _Duty);
        var holder = loops.Single(loop => loop.Host == ranked[0]).Duty;
        var standby = loops.Single(loop => loop.Host == ranked[1]).Duty;

        holder.RecordProgress();

        // 85s after holder's last progress, beating every HeartbeatInterval so both nodes stay Alive
        for (var elapsed = 0; elapsed < 85; elapsed += 5)
        {
            cluster.Advance(TimeSpan.FromSeconds(5));
            await cluster.BeatAllAsync(AbortToken);
        }

        standby.ShouldRun().Should().BeFalse();

        // when 10s pass (true age = 95s > 90s) and another caller reads the snapshot before the next heartbeat
        cluster.Advance(TimeSpan.FromSeconds(10));
        await ranked[1].Membership.GetLivenessSnapshotAsync(AbortToken);

        // then the standby still sees the peer past the takeover window instead of losing the 10s since its beat
        standby.ShouldRun().Should().BeTrue();
    }

    [Fact]
    public async Task should_keep_accurate_peer_age_when_the_holder_beats_after_the_standby()
    {
        // given the standby beats first, then the hung holder beats 4s later with an age 2s short of the window
        using var cluster = new DutyElectionCluster();
        var loops = await _DeclareOnAsync(cluster, _Duty, "node-a", "node-b");
        var ranked = _RankedHosts(cluster, _Duty);
        var holder = loops.Single(loop => loop.Host == ranked[0]).Duty;
        var standby = loops.Single(loop => loop.Host == ranked[1]).Duty;

        holder.RecordProgress();

        for (var elapsed = 0; elapsed < 80; elapsed += 5)
        {
            cluster.Advance(TimeSpan.FromSeconds(5));
            await cluster.BeatAllAsync(AbortToken);
        }

        cluster.Advance(TimeSpan.FromSeconds(4));
        await ranked[1].BeatAsync(AbortToken);

        cluster.Advance(TimeSpan.FromSeconds(4));
        await ranked[0].BeatAsync(AbortToken);
        await ranked[1].Membership.GetLivenessSnapshotAsync(AbortToken);
        standby.ShouldRun().Should().BeFalse();

        // when 3 more seconds pass (true age = 91s > 90s) and the standby reads the snapshot before beating again
        cluster.Advance(TimeSpan.FromSeconds(3));
        await ranked[1].Membership.GetLivenessSnapshotAsync(AbortToken);

        // then anchoring to the later beat estimate still takes over rather than subtracting (selfBeat - peerBeat)
        standby.ShouldRun().Should().BeTrue();
    }

    // The takeover bound for a holder whose loop hangs while it keeps beating: the takeover window, then one beat to
    // publish, then one interval until the standby next asks.
    private static TimeSpan _HungBound(CoordinationOptions options)
    {
        return _Interval + _Interval + options.DeadThreshold + options.HeartbeatInterval + _Interval;
    }

    private static async Task<List<DutyLoop>> _DeclareOnAsync(
        DutyElectionCluster cluster,
        string duty,
        params string[] nodes
    )
    {
        List<DutyLoop> loops = [];

        foreach (var node in nodes)
        {
            var host = await cluster.AddHostAsync(node, cancellationToken: AbortToken);
            loops.Add(new DutyLoop(host, host.Election.Declare(duty, _Interval), _Interval));
        }

        await cluster.BeatAllAsync(AbortToken);

        return loops;
    }

    private static List<DutyElectionHost> _RankedHosts(DutyElectionCluster cluster, string duty)
    {
        return
        [
            .. cluster
                .Hosts.OrderByDescending(host => ClusterDutyRank.Score(duty, host.Identity.ToString()))
                .ThenBy(host => host.Identity.ToString(), StringComparer.Ordinal),
        ];
    }

    private static NodeIdentity _Holder(string duty, IReadOnlyList<NodeIdentity> hosts)
    {
        var snapshot = hosts.Select(_Row).ToList();

        return hosts.Single(host => ClusterDutyRank.Of(duty, host, snapshot) == 0);
    }

    private static string _DutyTopRankedBy(string node, params string[] others)
    {
        for (var i = 0; ; i++)
        {
            var duty = string.Create(CultureInfo.InvariantCulture, $"duty-{i}");
            var score = ClusterDutyRank.Score(duty, _Identity(node).ToString());

            if (others.All(other => ClusterDutyRank.Score(duty, _Identity(other).ToString()) < score))
            {
                return duty;
            }
        }
    }

    private static string _NodeRankedBelow(string duty, DutyElectionHost host)
    {
        var score = ClusterDutyRank.Score(duty, host.Identity.ToString());

        for (var i = 0; ; i++)
        {
            var node = string.Create(CultureInfo.InvariantCulture, $"node-joiner-{i}");

            if (ClusterDutyRank.Score(duty, _Identity(node).ToString()) < score)
            {
                return node;
            }
        }
    }

    private static async Task<IReadOnlyDictionary<string, TimeSpan>> _PublishedAsync(DutyElectionHost host)
    {
        var snapshot = await host.Membership.GetLivenessSnapshotAsync(AbortToken);

        return snapshot.Single(row => row.Identity == host.Identity).DutyAges;
    }

    private static NodeIdentity _Identity(string node)
    {
        return new NodeIdentity(new NodeId(node), new NodeIncarnation(1));
    }

    private static NodeLivenessSnapshot _Row(NodeIdentity identity)
    {
        return new NodeLivenessSnapshot(
            identity,
            NodeLivenessState.Alive,
            Role: null,
            new Dictionary<string, string>(StringComparer.Ordinal),
            DateTimeOffset.UnixEpoch
        );
    }
}
