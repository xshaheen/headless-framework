// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Transactions;
using Headless.Idempotency;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Tests;

/// <summary>
/// The provider-neutral contract of durable idempotency, run against a real database that holds the record table, whose
/// rows carry their own lease. A provider leaf derives from it, supplies its <see cref="IIdempotencyFixture" />, and
/// overrides every test with <c>[Fact]</c>.
/// </summary>
/// <remarks>
/// Each test uses its own freshly named keys, so tests never share a row. Lease expiry and the passing of retention
/// are produced by moving a row's instants into the database's past rather than by waiting.
/// </remarks>
public abstract class IdempotencyConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IIdempotencyFixture
{
    /// <summary>A lease duration no test outlives, so an admitted attempt stays live unless a test ages its lease.</summary>
    protected static readonly TimeSpan LongLease = TimeSpan.FromMinutes(5);

    /// <summary>The retention most tests admit with.</summary>
    protected static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    protected static readonly IdempotencyFingerprint Fingerprint = IdempotencyFingerprint.Compute("request-a");

    protected static readonly IdempotencyFingerprint OtherFingerprint = IdempotencyFingerprint.Compute("request-b");

    protected const string Contract = "test-result.v1";

    protected const string RecoveryContract = "test-recovery.v1";

    protected TFixture Fixture { get; } = fixture;

    private void _SkipUnlessEnlistedAdmission()
    {
        Assert.SkipUnless(
            Fixture.SupportsEnlistedAdmission,
            "The provider refuses an admission inside a caller's unit; its own tests assert the refusal."
        );
    }

    #region Admission races

    [Fact]
    public virtual async Task should_admit_exactly_one_of_many_parallel_autonomous_admissions()
    {
        await using var hostA = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        for (var round = 0; round < 3; round++)
        {
            var key = CreateKey();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var racers = Enumerable
                .Range(0, 16)
                .Select(i =>
                    Task.Run(
                        async () =>
                        {
                            await start.Task.Bounded();

                            return await (i % 2 == 0 ? hostA : hostB).Operations.AdmitAsync(
                                key,
                                Fingerprint,
                                leaseDuration: LongLease,
                                retention: Retention,
                                cancellationToken: AbortToken
                            );
                        },
                        AbortToken
                    )
                )
                .ToList();

            start.SetResult();
            var results = await Task.WhenAll(racers);

            var admitted = results.Where(static r => r.IsAdmitted).ToList();
            admitted.Should().ContainSingle($"round {round} has one winner");
            admitted[0].IsTakeover.Should().BeFalse();
            results
                .Where(static r => !r.IsAdmitted)
                .Should()
                .AllSatisfy(r =>
                    r.Disposition.Should().BeOneOf(IdempotentDisposition.InFlight, IdempotentDisposition.Replay)
                );

            var stored = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
            stored!.Status.Should().Be(IdempotencyRecordStatus.Pending);
            stored.Generation.Should().Be(admitted[0].Generation);
            stored.LeaseExpiresAt.Should().NotBeNull();
        }
    }

    [Fact]
    public virtual async Task should_admit_a_key_once_when_a_callers_transaction_scope_rolls_back()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        IdempotentAdmission first;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            first = await AdmitAsync(host, key);
        }

        var second = await AdmitAsync(host, key);

        first.IsAdmitted.Should().BeTrue();
        second.Disposition.Should().Be(IdempotentDisposition.InFlight, "the first attempt is still running");
        second.Generation.Should().Be(first.Generation);
    }

    [Fact]
    public virtual async Task should_admit_exactly_once_and_complete_exactly_once_under_parallel_racers()
    {
        const int racers = 12;
        var key = CreateKey();
        await using var hostA = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        // Every racer is released at once, half through each host, so the store alone decides who wins.
        var admitStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitting = Enumerable
            .Range(0, racers)
            .Select(i =>
                Task.Run(
                    async () =>
                    {
                        await admitStart.Task.Bounded();

                        return await (i % 2 == 0 ? hostA : hostB).Operations.AdmitAsync(
                            key,
                            Fingerprint,
                            leaseDuration: LongLease,
                            retention: Retention,
                            cancellationToken: AbortToken
                        );
                    },
                    AbortToken
                )
            )
            .ToList();

        admitStart.SetResult();
        var admissions = await Task.WhenAll(admitting);

        var admitted = admissions.Where(static a => a.IsAdmitted).ToList();
        admitted.Should().ContainSingle("exactly one racer is admitted");
        var winner = admitted[0];
        admissions
            .Where(static a => !a.IsAdmitted)
            .Should()
            .HaveCount(racers - 1)
            .And.AllSatisfy(a =>
            {
                a.Disposition.Should().Be(IdempotentDisposition.InFlight, "nothing completed while they raced");
                a.Generation.Should().Be(winner.Generation, "every loser sees the winner holding the key");
            });

        // Every racer then completes the one admitted attempt, each with its own result.
        var completeStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completing = Enumerable
            .Range(0, racers)
            .Select(i =>
                Task.Run(
                    async () =>
                    {
                        await completeStart.Task.Bounded();

                        try
                        {
                            await (i % 2 == 0 ? hostA : hostB).Operations.CompleteAsync(
                                winner,
                                Payload($"racer-{i}"),
                                Contract,
                                cancellationToken: AbortToken
                            );

                            return (Racer: i, Refusal: (IdempotentLeaseStatus?)null);
                        }
                        catch (StaleAdmissionException e)
                        {
                            return (Racer: i, Refusal: e.Reason);
                        }
                    },
                    AbortToken
                )
            )
            .ToList();

        completeStart.SetResult();
        var completions = await Task.WhenAll(completing);

        var completed = completions.Where(static c => c.Refusal is null).ToList();
        completed.Should().ContainSingle("exactly one completion is stored");
        completions
            .Where(static c => c.Refusal is not null)
            .Should()
            .HaveCount(racers - 1)
            .And.AllSatisfy(c => c.Refusal.Should().Be(IdempotentLeaseStatus.Completed));

        var stored = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        stored!.Status.Should().Be(IdempotencyRecordStatus.Completed);
        stored.Generation.Should().Be(winner.Generation);
        Text(stored.Result!).Should().Be($"racer-{completed[0].Racer}", "the one stored result is the winner's");
    }

    public virtual async Task should_serialize_parallel_enlisted_admissions_and_replay_the_winner()
    {
        _SkipUnlessEnlistedAdmission();
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Each racer admits inside its own unit and, when admitted, completes and commits in that same unit. Every
        // other racer waits on the record the winner inserted or locked until the winner commits, then replays.
        var racers = Enumerable
            .Range(0, 8)
            .Select(_ =>
                Task.Run(
                    async () =>
                    {
                        await start.Task.Bounded();
                        IdempotentAdmission admission = null!;
                        await Fixture.RunUnitAsync(
                            host,
                            async unit =>
                            {
                                admission = await unit.Idempotency.AdmitAsync(
                                    key,
                                    Fingerprint,
                                    leaseDuration: LongLease,
                                    retention: Retention,
                                    cancellationToken: AbortToken
                                );

                                if (admission.IsAdmitted)
                                {
                                    await unit.Idempotency.CompleteAsync(
                                        admission,
                                        Payload("winner"),
                                        Contract,
                                        cancellationToken: AbortToken
                                    );
                                }
                            },
                            AbortToken
                        );

                        return admission;
                    },
                    AbortToken
                )
            )
            .ToList();

        start.SetResult();
        var results = await Task.WhenAll(racers);

        results.Where(static r => r.IsAdmitted).Should().ContainSingle();
        results
            .Where(static r => !r.IsAdmitted)
            .Should()
            .HaveCount(7)
            .And.AllSatisfy(r =>
            {
                r.Disposition.Should().Be(IdempotentDisposition.Replay);
                Text(r.Result!.Payload).Should().Be("winner");
            });
    }

    public virtual async Task should_admit_a_blocked_admission_when_the_enlisted_winner_rolls_back()
    {
        _SkipUnlessEnlistedAdmission();
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        Task<IdempotentAdmission> pending = null!;
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                var won = await unit.Idempotency.AdmitAsync(
                    key,
                    Fingerprint,
                    leaseDuration: LongLease,
                    retention: Retention,
                    cancellationToken: AbortToken
                );
                won.IsAdmitted.Should().BeTrue();

#pragma warning disable HF2005 // The rival admission runs outside the unit on purpose, to wait on the record that the unit holds.
                pending = host
                    .Operations.AdmitAsync(
                        key,
                        Fingerprint,
                        leaseDuration: LongLease,
                        retention: Retention,
                        cancellationToken: AbortToken
                    )
                    .AsTask();
#pragma warning restore HF2005
                var first = await Task.WhenAny(
                    pending,
                    // real-wait: a call blocked on a database lock raises no signal; staying pending is the check
                    Task.Delay(IdempotencyFixtureExtensions.BlockedObservationWindow, AbortToken)
                );

                first.Should().NotBeSameAs(pending, "the admission waits on the record the open unit inserted");

                await unit.RollbackAsync();
            },
            AbortToken
        );
        var next = await pending.WaitAsync(IdempotencyFixtureExtensions.ReleaseTimeout, AbortToken);

        next.IsAdmitted.Should().BeTrue("the rolled-back winner left no record and no lease");
        next.IsTakeover.Should().BeFalse();
        await host.Operations.CompleteAsync(next, Payload("after-rollback"), Contract, cancellationToken: AbortToken);
    }

    #endregion

    #region Outcomes

    [Fact]
    public virtual async Task should_return_conflict_for_a_different_fingerprint_and_keep_the_stored_result()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var admitted = await AdmitAsync(host, key);
        await host.Operations.CompleteAsync(admitted, Payload("stored"), Contract, cancellationToken: AbortToken);
        var before = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);

        var conflict = await host.Operations.AdmitAsync(
            key,
            OtherFingerprint,
            retention: Retention,
            cancellationToken: AbortToken
        );

        conflict.Disposition.Should().Be(IdempotentDisposition.Conflict);
        conflict.StoredFingerprint.Should().Be(Fingerprint);
        conflict.Result.Should().BeNull();

        var contractConflict = await host.Operations.AdmitAsync(
            key,
            Fingerprint,
            expectedContract: "other-result.v1",
            retention: Retention,
            cancellationToken: AbortToken
        );

        contractConflict.Disposition.Should().Be(IdempotentDisposition.Conflict);
        contractConflict.StoredContract.Should().Be(Contract);

        var after = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        after!.Status.Should().Be(IdempotencyRecordStatus.Completed);
        after.Result.Should().Equal(before!.Result);
        after.Fingerprint.Should().Equal(Fingerprint.Hash.ToArray());
        after.RetentionUntil.Should().Be(before.RetentionUntil, "a refused admission writes nothing");

        var replay = await host.Operations.AdmitAsync(
            key,
            Fingerprint,
            expectedContract: Contract,
            retention: Retention,
            cancellationToken: AbortToken
        );

        replay.Disposition.Should().Be(IdempotentDisposition.Replay);
        Text(replay.Result!.Payload).Should().Be("stored");
        replay.Result.Contract.Should().Be(Contract);
    }

    [Fact]
    public virtual async Task should_round_trip_arbitrary_binary_result_bytes_exactly()
    {
        // Every byte value, repeated past a 4 KiB page: a store that text-encodes, truncates at a NUL, or trims
        // trailing bytes changes this payload; UTF-8 text payloads cannot expose that.
        var payload = new byte[256 * 1200];

        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 256);
        }

        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var admitted = await AdmitAsync(host, key);
        await host.Operations.CompleteAsync(admitted, payload, Contract, cancellationToken: AbortToken);

        var stored = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        stored!.Result.Should().Equal(payload);

        var replay = await host.Operations.AdmitAsync(
            key,
            Fingerprint,
            expectedContract: Contract,
            retention: Retention,
            cancellationToken: AbortToken
        );

        replay.Disposition.Should().Be(IdempotentDisposition.Replay);
        replay.Result!.Payload.ToArray().Should().Equal(payload);
    }

    public virtual async Task should_leave_no_record_when_an_enlisted_admission_rolls_back()
    {
        _SkipUnlessEnlistedAdmission();
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                var admission = await unit.Idempotency.AdmitAsync(
                    key,
                    Fingerprint,
                    leaseDuration: LongLease,
                    retention: Retention,
                    cancellationToken: AbortToken
                );
                admission.IsAdmitted.Should().BeTrue();
                unit.IsRetryPrevented.Should().BeFalse("replaying an owned unit re-runs the admission");
                await unit.RollbackAsync();
            },
            AbortToken
        );

        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken)).Should().BeNull();

        var next = await AdmitAsync(host, key);

        next.IsAdmitted.Should().BeTrue();
        next.IsTakeover.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_replay_within_retention_and_admit_fresh_once_it_passes()
    {
        var key = CreateKey();
        var retention = TimeSpan.FromDays(7);
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var first = await host.Operations.AdmitAsync(
            key,
            Fingerprint,
            leaseDuration: LongLease,
            retention: retention,
            cancellationToken: AbortToken
        );
        await host.Operations.CompleteAsync(first, Payload("kept"), Contract, cancellationToken: AbortToken);
        var original = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);

        // A day and an hour later: past what a cache entry with a one-day TTL would have kept, inside retention.
        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), TimeSpan.FromHours(25), AbortToken);
        var replay = await host.Operations.AdmitAsync(
            key,
            Fingerprint,
            retention: retention,
            cancellationToken: AbortToken
        );

        replay.Disposition.Should().Be(IdempotentDisposition.Replay);
        Text(replay.Result!.Payload).Should().Be("kept");

        // Past retention the stored outcome no longer binds the key, even for another fingerprint.
        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), retention, AbortToken);
        var fresh = await host.Operations.AdmitAsync(
            key,
            OtherFingerprint,
            leaseDuration: LongLease,
            retention: retention,
            cancellationToken: AbortToken
        );

        fresh.IsAdmitted.Should().BeTrue();
        fresh.IsTakeover.Should().BeFalse("a completed record past retention names no unfinished attempt");
        fresh.Generation.Should().BeGreaterThan(first.Generation!.Value);

        var reset = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        reset!.Status.Should().Be(IdempotencyRecordStatus.Pending);
        reset.Result.Should().BeNull();
        reset.ResultContract.Should().BeNull();
        reset.Fingerprint.Should().Equal(OtherFingerprint.Hash.ToArray());
        reset.Generation.Should().Be(fresh.Generation);
        reset
            .RetentionUntil.Should()
            .BeOnOrAfter(original!.RetentionUntil, "the reset renews the full retention the shifts took away");
    }

    [Fact]
    public virtual async Task should_refuse_the_expired_attempt_completion_after_a_takeover()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var first = await AdmitAsync(host, key);
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        var second = await AdmitAsync(host, key);

        second.IsAdmitted.Should().BeTrue();
        second.IsTakeover.Should().BeTrue("the first attempt ended without completing or releasing");
        second.Generation.Should().BeGreaterThan(first.Generation!.Value);

        var late = async () =>
            await host.Operations.CompleteAsync(first, Payload("first"), Contract, cancellationToken: AbortToken);

        var refused = (await late.Should().ThrowAsync<StaleAdmissionException>()).Which;
        refused.Generation.Should().Be(first.Generation);
        refused.Reason.Should().Be(IdempotentLeaseStatus.Stale);

        await host.Operations.CompleteAsync(second, Payload("second"), Contract, cancellationToken: AbortToken);
        await late.Should().ThrowAsync<StaleAdmissionException>("the first attempt stays refused after the completion");

        var stored = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        stored!.Status.Should().Be(IdempotencyRecordStatus.Completed);
        stored.Generation.Should().Be(second.Generation);
        stored.LeaseExpiresAt.Should().BeNull("a completed record holds no lease");
        Text(stored.Result!).Should().Be("second");

        var replay = await AdmitAsync(host, key);
        Text(replay.Result!.Payload).Should().Be("second");
    }

    [Fact]
    public virtual async Task should_admit_again_at_once_after_a_release()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var first = await AdmitAsync(host, key);

        (await host.Operations.ReleaseAsync(first, AbortToken)).Should().Be(IdempotentLeaseStatus.Released);

        var released = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        released!.Status.Should().Be(IdempotencyRecordStatus.Pending);
        released.Generation.Should().BeNull();
        released.LeaseExpiresAt.Should().BeNull();

        var next = await AdmitAsync(host, key);

        next.IsAdmitted.Should().BeTrue("a released key needs no lease expiry before the next admission");
        next.IsTakeover.Should().BeFalse("a release is not a crash");
        next.Generation.Should().BeGreaterThan(first.Generation!.Value);
        (await host.Operations.ReleaseAsync(first, AbortToken))
            .Should()
            .Be(IdempotentLeaseStatus.Stale, "the released attempt no longer owns the record");
    }

    [Fact]
    public virtual async Task should_keep_records_of_different_tenants_and_the_host_scope_independent()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        IdempotentAdmission tenantA;
        IdempotentAdmission tenantB;

        using (host.CurrentTenant.Change("tenant-a"))
        {
            tenantA = await AdmitAsync(host, key);
        }

        using (host.CurrentTenant.Change("tenant-b"))
        {
            tenantB = await AdmitAsync(host, key);
        }

        var hostScope = await AdmitAsync(host, key);

        tenantA.IsAdmitted.Should().BeTrue();
        tenantB.IsAdmitted.Should().BeTrue();
        hostScope.IsAdmitted.Should().BeTrue("the host scope is its own key namespace");
        tenantA.Key.TenantId.Should().Be("tenant-a");
        hostScope.Key.TenantId.Should().BeNull();

        await host.Operations.CompleteAsync(tenantA, Payload("a"), Contract, cancellationToken: AbortToken);

        using (host.CurrentTenant.Change("tenant-a"))
        {
            Text((await AdmitAsync(host, key)).Result!.Payload).Should().Be("a");
        }

        using (host.CurrentTenant.Change("tenant-b"))
        {
            (await AdmitAsync(host, key)).Disposition.Should().Be(IdempotentDisposition.InFlight);
        }

        (await Fixture.ReadRecordAsync(new IdempotencyRecordKey("tenant-a", key), AbortToken))!
            .Status.Should()
            .Be(IdempotencyRecordStatus.Completed);
        (await Fixture.ReadRecordAsync(new IdempotencyRecordKey("tenant-b", key), AbortToken))!
            .Generation.Should()
            .Be(tenantB.Generation);
        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken))!.Generation.Should().Be(hostScope.Generation);
    }

    [Fact]
    public virtual async Task should_refuse_keys_no_provider_stores_unchanged_before_any_write()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var admitted = await AdmitAsync(host, key);
        var before = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);

        // SQL Server compares nvarchar with trailing spaces padded away, so "k " would land on the record of "k" (a
        // read of "k " there even returns it), and a padded admission would report the unpadded key in flight.
        // PostgreSQL fails the statement on NUL, and SqlClient sends an unpaired surrogate as U+FFFD, so SQL Server
        // would merge keys that differ only in which lone surrogate they carry.
        foreach (var unportable in (string[])[key + " ", " " + key, key + "\t", key + "\0", key + (char)0xD800])
        {
            var admit = async () => await AdmitAsync(host, unportable);

            await admit.Should().ThrowAsync<ArgumentException>();
        }

        var stored = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        stored.Should().BeEquivalentTo(before, "a refused key writes nothing");
        stored!.Generation.Should().Be(admitted.Generation);
        (await Fixture.ReadRecordAsync(HostKey(" " + key), AbortToken))
            .Should()
            .BeNull("a leading space is never padded away, so no record exists under it");
    }

    [Fact]
    public virtual async Task should_refuse_a_second_completion_by_the_same_attempt()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var admitted = await AdmitAsync(host, key);
        await host.Operations.CompleteAsync(admitted, Payload("first"), Contract, cancellationToken: AbortToken);
        var before = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);

        var again = async () =>
            await host.Operations.CompleteAsync(admitted, Payload("second"), Contract, cancellationToken: AbortToken);

        (await again.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Completed);

        var after = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        Text(after!.Result!).Should().Be("first", "the stored result is never overwritten");
        after.RetentionUntil.Should().Be(before!.RetentionUntil, "a refused completion writes nothing");
    }

    [Fact]
    public virtual async Task should_renew_only_while_the_attempt_owns_the_key()
    {
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        // Live: the expiry moves forward by the database clock.
        var liveKey = CreateKey();
        var live = await AdmitAsync(host, liveKey);
        var renewed = await host.Operations.RenewAsync(live, TimeSpan.FromMinutes(30), AbortToken);

        renewed.IsRenewed.Should().BeTrue();
        renewed.ExpiresAt.Should().BeAfter(live.LeaseExpiresAt!.Value);
        (await Fixture.ReadRecordAsync(HostKey(liveKey), AbortToken))!
            .LeaseExpiresAt.Should()
            .BeCloseTo(renewed.ExpiresAt!.Value, TimeSpan.FromMicroseconds(1));

        // Expired: not extended, and the past expiry is reported.
        var expiredKey = CreateKey();
        var expired = await AdmitAsync(host, expiredKey);
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(expiredKey), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        var refused = await host.Operations.RenewAsync(expired, LongLease, AbortToken);

        refused.Status.Should().Be(IdempotentLeaseStatus.Expired);
        refused.ExpiresAt.Should().NotBeNull();

        // Taken over: the expired attempt is stale once another admission drew a newer generation.
        var takeover = await AdmitAsync(host, expiredKey);
        takeover.IsTakeover.Should().BeTrue();
        (await host.Operations.RenewAsync(expired, LongLease, AbortToken))
            .Should()
            .Be(new IdempotentLeaseRenewal(IdempotentLeaseStatus.Stale, ExpiresAt: null));

        // Completed and released attempts report so.
        await host.Operations.CompleteAsync(takeover, Payload("done"), Contract, cancellationToken: AbortToken);
        (await host.Operations.RenewAsync(takeover, LongLease, AbortToken))
            .Status.Should()
            .Be(IdempotentLeaseStatus.Completed);

        var releasedKey = CreateKey();
        var released = await AdmitAsync(host, releasedKey);
        await host.Operations.ReleaseAsync(released, AbortToken);
        (await host.Operations.RenewAsync(released, LongLease, AbortToken))
            .Status.Should()
            .Be(IdempotentLeaseStatus.Released);
    }

    /// <summary>
    /// Only the generation that ended a record can learn how it ended: an older attempt renewing after a newer one
    /// released the key is told it is stale, not that its own attempt was released.
    /// </summary>
    [Fact]
    public virtual async Task should_answer_stale_to_an_older_attempt_renewing_after_a_newer_one_released()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var older = await AdmitAsync(host, key);
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        var newer = await AdmitAsync(host, key);
        newer.IsTakeover.Should().BeTrue();
        (await host.Operations.ReleaseAsync(newer, AbortToken)).Should().Be(IdempotentLeaseStatus.Released);

        (await host.Operations.RenewAsync(older, LongLease, AbortToken))
            .Should()
            .Be(new IdempotentLeaseRenewal(IdempotentLeaseStatus.Stale, ExpiresAt: null));
        (await host.Operations.RenewAsync(newer, LongLease, AbortToken))
            .Status.Should()
            .Be(IdempotentLeaseStatus.Released, "the generation that released the key still sees its own release");

        var tagOlder = async () => await host.Operations.AddTagAsync(older, "subject:older", AbortToken);
        (await tagOlder.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Stale);

        var tagNewer = async () => await host.Operations.AddTagAsync(newer, "subject:newer", AbortToken);
        (await tagNewer.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Released);
    }

    /// <summary>
    /// An attempt ends once: after a release it can no longer complete, after a completion a release reports the
    /// completion and keeps the result, and a repeated release reports the release again, all without writing.
    /// </summary>
    [Fact]
    public virtual async Task should_end_an_attempt_once_whichever_verb_comes_second()
    {
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        // Released, then completed: refused, and the record stays released.
        var releasedKey = CreateKey();
        var released = await AdmitAsync(host, releasedKey);
        await host.Operations.ReleaseAsync(released, AbortToken);
        var releasedBefore = await Fixture.ReadRecordAsync(HostKey(releasedKey), AbortToken);

        var complete = async () =>
            await host.Operations.CompleteAsync(released, Payload("late"), Contract, cancellationToken: AbortToken);

        (await complete.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Released);
        (await Fixture.ReadRecordAsync(HostKey(releasedKey), AbortToken))
            .Should()
            .BeEquivalentTo(releasedBefore, "a refused completion writes nothing");

        // Released twice: the second release reports success and writes nothing.
        (await host.Operations.ReleaseAsync(released, AbortToken)).Should().Be(IdempotentLeaseStatus.Released);
        (await Fixture.ReadRecordAsync(HostKey(releasedKey), AbortToken))
            .Should()
            .BeEquivalentTo(releasedBefore, "a repeated release writes nothing");

        // Completed, then released: the completion stands.
        var completedKey = CreateKey();
        var completed = await AdmitAsync(host, completedKey);
        await host.Operations.CompleteAsync(completed, Payload("done"), Contract, cancellationToken: AbortToken);
        var completedBefore = await Fixture.ReadRecordAsync(HostKey(completedKey), AbortToken);

        (await host.Operations.ReleaseAsync(completed, AbortToken)).Should().Be(IdempotentLeaseStatus.Completed);
        var completedAfter = await Fixture.ReadRecordAsync(HostKey(completedKey), AbortToken);
        completedAfter.Should().BeEquivalentTo(completedBefore, "a release after a completion writes nothing");
        Text(completedAfter!.Result!).Should().Be("done");
    }

    /// <summary>
    /// A fence inside a unit that began while the lease was live must still refuse once the lease expired: every
    /// decision reads the database clock after the row lock, never a clock frozen at transaction start.
    /// </summary>
    public virtual async Task should_refuse_a_fence_in_a_long_enlisted_unit_once_the_lease_expired()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var lease = TimeSpan.FromSeconds(1);

        var admitted = await host.Operations.AdmitAsync(
            key,
            Fingerprint,
            leaseDuration: lease,
            retention: Retention,
            cancellationToken: AbortToken
        );

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await Fixture.TouchAsync(unit, AbortToken);

                // real-wait: the database clock itself must pass the lease while this unit's open transaction stays frozen at its start; shifting the stored lease would not move that clock
                await Task.Delay(lease + TimeSpan.FromMilliseconds(500), AbortToken);

                var fence = async () => await unit.Idempotency.FenceAsync(admitted, AbortToken);

                (await fence.Should().ThrowAsync<StaleAdmissionException>())
                    .Which.Reason.Should()
                    .Be(IdempotentLeaseStatus.Expired);

                await unit.RollbackAsync();
            },
            AbortToken
        );
    }

    /// <summary>
    /// The store's own fence refuses a write whose lease ran out and reports the typed refusal: completion and the
    /// recovery point throw <see cref="StaleAdmissionException" /> with reason <see cref="IdempotentLeaseStatus.Expired" />,
    /// and release returns <see cref="IdempotentLeaseStatus.Expired" />.
    /// </summary>
    public virtual async Task should_refuse_a_store_write_whose_lease_expired_as_a_stale_admission()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var store = host.Services.GetRequiredService<IIdempotencyRecordStore>();
        var lease = TimeSpan.FromSeconds(1);

        var admitted = await host.Operations.AdmitAsync(
            key,
            Fingerprint,
            leaseDuration: lease,
            retention: Retention,
            cancellationToken: AbortToken
        );
        var recordKey = new IdempotencyRecordKey(admitted.Key.TenantId ?? string.Empty, admitted.Key.Key);
        var result = Encoding.UTF8.GetBytes("done");
        var generation = admitted.Generation!.Value;

        // Aged before the unit begins: a SQLite unit holds the database's single write lock from its start.
        await Fixture.ShiftLeaseIntoPastAsync(recordKey, lease + TimeSpan.FromMinutes(1), AbortToken);
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                var complete = async () =>
                    await store.CompleteAsync(unit, recordKey, generation, result, Contract, Retention, AbortToken);
                var recoveryPoint = async () =>
                    await store.SetRecoveryPointAsync(
                        unit,
                        recordKey,
                        generation,
                        "step",
                        result,
                        RecoveryContract,
                        AbortToken
                    );

                foreach (var write in new[] { complete, recoveryPoint })
                {
                    var refused = (await write.Should().ThrowAsync<StaleAdmissionException>()).Which;
                    refused.Reason.Should().Be(IdempotentLeaseStatus.Expired);
                    refused.Generation.Should().Be(generation);
                }

                (await store.ReleaseAsync(unit, recordKey, generation, Retention, AbortToken))
                    .Should()
                    .Be(IdempotentLeaseStatus.Expired);

                await unit.RollbackAsync();
            },
            AbortToken
        );
    }

    #endregion

    #region Fencing

    public virtual async Task should_make_an_admission_wait_for_an_enlisted_fence_and_then_replay()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var admitted = await AdmitAsync(host, key);

        Task<IdempotentAdmission> pending = null!;
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Idempotency.FenceAsync(admitted, AbortToken);

                pending = AdmitAsync(host, key);
                var first = await Task.WhenAny(
                    pending,
                    // real-wait: a call blocked on a database lock raises no signal; staying pending is the check
                    Task.Delay(IdempotencyFixtureExtensions.BlockedObservationWindow, AbortToken)
                );

                first.Should().NotBeSameAs(pending, "the admission waits on the record the fence holds");

                await unit.Idempotency.CompleteAsync(
                    admitted,
                    Payload("fenced"),
                    Contract,
                    cancellationToken: AbortToken
                );
            },
            AbortToken
        );
        var next = await pending.WaitAsync(IdempotencyFixtureExtensions.ReleaseTimeout, AbortToken);

        next.Disposition.Should().Be(IdempotentDisposition.Replay);
        Text(next.Result!.Payload).Should().Be("fenced");
    }

    public virtual async Task should_not_deadlock_admissions_racing_an_enlisted_fence_then_complete()
    {
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        // The fence holds the record's update-intent lock while the unit completes, so every admission waits on that
        // one row and then replays. A shared-lock fence would deadlock here: a waiting admission queues for the
        // update lock, and the fencing unit's own completion then waits behind it. Any deadlock surfaces as an
        // exception out of Task.WhenAll.
        for (var round = 0; round < 10; round++)
        {
            var key = CreateKey();
            var admitted = await AdmitAsync(host, key);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var complete = Task.Run(
                async () =>
                {
                    await start.Task.Bounded();
                    await Fixture.RunUnitAsync(
                        host,
                        async unit =>
                        {
                            await unit.Idempotency.FenceAsync(admitted, AbortToken);
                            await Task.Yield();
                            await unit.Idempotency.CompleteAsync(
                                admitted,
                                Payload("done"),
                                Contract,
                                cancellationToken: AbortToken
                            );
                        },
                        AbortToken
                    );
                },
                AbortToken
            );

            var admissions = Enumerable
                .Range(0, 4)
                .Select(_ =>
                    Task.Run(
                        async () =>
                        {
                            await start.Task.Bounded();

                            return await AdmitAsync(host, key);
                        },
                        AbortToken
                    )
                )
                .ToList();

            start.SetResult();
            await complete;
            var results = await Task.WhenAll(admissions);

            results
                .Should()
                .AllSatisfy(r =>
                    r.Disposition.Should().BeOneOf(IdempotentDisposition.InFlight, IdempotentDisposition.Replay)
                );
            (await Fixture.ReadRecordAsync(HostKey(key), AbortToken))!
                .Status.Should()
                .Be(IdempotencyRecordStatus.Completed);
        }
    }

    #endregion

    #region Peek

    [Fact]
    public virtual async Task should_peek_absent_pending_released_completed_and_respect_retention_and_tenant_scope()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        (await host.Operations.PeekAsync(key, AbortToken)).Should().Be(IdempotencyPeekStatus.Absent);

        var released = await AdmitAsync(host, key);

        (await host.Operations.PeekAsync(key, AbortToken)).Should().Be(IdempotencyPeekStatus.Pending);

        await host.Operations.ReleaseAsync(released, AbortToken);

        (await host.Operations.PeekAsync(key, AbortToken))
            .Should()
            .Be(IdempotencyPeekStatus.Released, "a waiter must see that a released key is free to take");

        await AdmitAsync(host, key);
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);

        (await host.Operations.PeekAsync(key, AbortToken))
            .Should()
            .Be(IdempotencyPeekStatus.Released, "no attempt holds a key whose lease expired");

        var admitted = await AdmitAsync(host, key);

        (await host.Operations.PeekAsync(key, AbortToken)).Should().Be(IdempotencyPeekStatus.Pending);

        await host.Operations.CompleteAsync(admitted, Payload("done"), Contract, cancellationToken: AbortToken);

        (await host.Operations.PeekAsync(key, AbortToken)).Should().Be(IdempotencyPeekStatus.Completed);

        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), Retention + TimeSpan.FromHours(1), AbortToken);

        (await host.Operations.PeekAsync(key, AbortToken))
            .Should()
            .Be(IdempotencyPeekStatus.Absent, "a record past its retention peeks as absent");

        using (host.CurrentTenant.Change("tenant-a"))
        {
            (await host.Operations.PeekAsync(key, AbortToken))
                .Should()
                .Be(IdempotencyPeekStatus.Absent, "a peek is scoped to the current tenant");
        }
    }

    [Fact]
    public virtual async Task should_peek_pending_when_a_live_lease_outlives_retention()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        _ = await AdmitAsync(host, key);
        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), Retention + TimeSpan.FromHours(1), AbortToken);

        (await host.Operations.PeekAsync(key, AbortToken))
            .Should()
            .Be(IdempotencyPeekStatus.Pending, "a live attempt keeps its record active past retention");

        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);

        (await host.Operations.PeekAsync(key, AbortToken))
            .Should()
            .Be(IdempotencyPeekStatus.Absent, "once the lease expires past retention the record is absent");
    }

    /// <summary>
    /// Holds the record under a write lock that outlives its own statement (an enlisted, uncommitted completion), so
    /// only a provider whose reads never wait behind that lock returns before the unit ends.
    /// </summary>
    public virtual async Task should_peek_without_waiting_on_an_uncommitted_write_to_the_record()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var admitted = await AdmitAsync(host, key);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Idempotency.FenceAsync(admitted, AbortToken);
                await unit.Idempotency.CompleteAsync(
                    admitted,
                    Payload("done"),
                    Contract,
                    cancellationToken: AbortToken
                );

                // The unit stays open for the whole wait, so a peek that queued behind the record's row lock could only finish
                // by the ceiling failing this test: a peek never takes or waits on that lock.
                var peek = await host.Operations.PeekAsync(key, AbortToken).Bounded();

                peek.Should().Be(IdempotencyPeekStatus.Pending, "the completing transaction has not committed yet");
            },
            AbortToken
        );

        (await host.Operations.PeekAsync(key, AbortToken)).Should().Be(IdempotencyPeekStatus.Completed);
    }

    [Fact]
    public virtual async Task should_read_the_stored_result_only_of_a_completed_record_within_retention_and_tenant_scope()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        (await host.Operations.GetResultAsync(key, AbortToken)).Should().BeNull("no record exists");
        (await host.Operations.PeekAsync(key, AbortToken))
            .Should()
            .Be(IdempotencyPeekStatus.Absent, "reading a result never starts an operation");

        var admitted = await AdmitAsync(host, key);

        (await host.Operations.GetResultAsync(key, AbortToken)).Should().BeNull("the operation is still pending");

        var stored = Payload("done");
        await host.Operations.CompleteAsync(admitted, stored, Contract, cancellationToken: AbortToken);
        var result = await host.Operations.GetResultAsync(key, AbortToken);

        result.Should().NotBeNull();
        result!.Contract.Should().Be(Contract);
        result.Payload.ToArray().Should().Equal(stored.ToArray());

        using (host.CurrentTenant.Change("tenant-a"))
        {
            (await host.Operations.GetResultAsync(key, AbortToken))
                .Should()
                .BeNull("a result read is scoped to the current tenant");
        }

        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), Retention + TimeSpan.FromHours(1), AbortToken);

        (await host.Operations.GetResultAsync(key, AbortToken))
            .Should()
            .BeNull("a record past its retention no longer replays");
    }

    #endregion

    #region Inspect

    [Fact]
    public virtual async Task should_inspect_each_record_state_by_the_store_clock_and_respect_retention_and_tenant_scope()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        (await host.Inspector.InspectAsync(key, AbortToken)).Should().BeNull("no record exists");

        // Pending under a live lease.
        var released = await AdmitAsync(host, key);
        var live = await host.Inspector.InspectAsync(key, AbortToken);

        live.Should().NotBeNull();
        live!.Key.Should().Be(new IdempotencyKey(null, key));
        live.Status.Should().Be(IdempotencyPeekStatus.Pending);
        live.Generation.Should().Be(released.Generation);
        live.Fingerprint.Should().Be(Fingerprint);
        live.LeaseExpiresAt.Should().NotBeNull().And.BeAfter(live.ObservedAt);
        live.IsLeaseExpired.Should().BeFalse();
        live.RetentionUntil.Should().BeAfter(live.ObservedAt);
        live.ResultContract.Should().BeNull();
        live.ResultSizeBytes.Should().BeNull();
        live.RecoveryPoint.Should().BeNull();
        live.RecoveryStateSizeBytes.Should().BeNull();

        if (Fixture.StoresTakeoverCount)
        {
            live.TakeoverCount.Should().Be(0);
        }
        else
        {
            live.TakeoverCount.Should().BeNull("the provider does not count takeovers");
        }

        // Released: no lease, but the released attempt's generation stays visible.
        await host.Operations.ReleaseAsync(released, AbortToken);
        var free = await host.Inspector.InspectAsync(key, AbortToken);

        free!.Status.Should().Be(IdempotencyPeekStatus.Released);
        free.Generation.Should().Be(released.Generation, "the generation names the last admitted attempt");
        free.LeaseExpiresAt.Should().BeNull("no attempt holds the key");
        free.IsLeaseExpired.Should().BeFalse();

        // An attempt that stalled past its lease: still holding it, but expired.
        var stalled = await AdmitAsync(host, key);
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        var expired = await host.Inspector.InspectAsync(key, AbortToken);

        expired!.Status.Should().Be(IdempotencyPeekStatus.Released, "no live attempt holds an expired lease");
        expired.Generation.Should().Be(stalled.Generation);
        expired.LeaseExpiresAt.Should().NotBeNull().And.BeOnOrBefore(expired.ObservedAt);
        expired.IsLeaseExpired.Should().BeTrue();

        // A takeover completes the operation.
        var takeover = await AdmitAsync(host, key);
        takeover.IsTakeover.Should().BeTrue();

        if (Fixture.StoresTakeoverCount)
        {
            (await host.Inspector.InspectAsync(key, AbortToken))!
                .TakeoverCount.Should()
                .Be(1, "one admission took the key over from the stalled attempt");
        }

        var stored = Payload("a stored result body");
        await host.Operations.CompleteAsync(takeover, stored, Contract, cancellationToken: AbortToken);
        var completed = await host.Inspector.InspectAsync(key, AbortToken);

        completed!.Status.Should().Be(IdempotencyPeekStatus.Completed);
        completed.Generation.Should().Be(takeover.Generation, "a completed record keeps the completing generation");
        completed.LeaseExpiresAt.Should().BeNull();
        completed.IsLeaseExpired.Should().BeFalse();
        completed.ResultContract.Should().Be(Contract);
        completed.ResultSizeBytes.Should().Be(stored.Length);
        completed.RecoveryPoint.Should().BeNull();

        if (Fixture.StoresTakeoverCount)
        {
            completed.TakeoverCount.Should().Be(0, "a completion ends the work the takeovers belonged to");
        }

        using (host.CurrentTenant.Change("tenant-a"))
        {
            (await host.Inspector.InspectAsync(key, AbortToken))
                .Should()
                .BeNull("an inspection is scoped to the current tenant");
        }

        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), Retention + TimeSpan.FromHours(1), AbortToken);

        (await host.Inspector.InspectAsync(key, AbortToken))
            .Should()
            .BeNull("a record past its retention inspects as absent");
    }

    [Fact]
    public virtual async Task should_inspect_a_live_attempt_whose_retention_already_elapsed()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var admitted = await host.Operations.AdmitAsync(
            key,
            Fingerprint,
            leaseDuration: LongLease,
            retention: TimeSpan.FromSeconds(1),
            cancellationToken: AbortToken
        );

        // Retention ends long before the lease: the record is kept for the live attempt, so it stays visible.
        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), TimeSpan.FromMinutes(1), AbortToken);
        var snapshot = await host.Inspector.InspectAsync(key, AbortToken);

        snapshot.Should().NotBeNull("a live attempt keeps its record past retention");
        snapshot!.Status.Should().Be(IdempotencyPeekStatus.Pending);
        snapshot.Generation.Should().Be(admitted.Generation);
        snapshot.RetentionUntil.Should().BeOnOrBefore(snapshot.ObservedAt);
        snapshot.LeaseExpiresAt.Should().NotBeNull().And.BeAfter(snapshot.ObservedAt);

        await host.Operations.ReleaseAsync(admitted, AbortToken);

        // Releasing extends retention to now plus the retention, so move it past again.
        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), TimeSpan.FromMinutes(1), AbortToken);

        (await host.Inspector.InspectAsync(key, AbortToken))
            .Should()
            .BeNull("no live attempt holds the record once its retention elapsed");
    }

    [Fact]
    public virtual async Task should_inspect_the_recovery_point_by_name_contract_and_size()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var admitted = await AdmitAsync(host, key);
        var state = Payload("charge-state-1");

        await host.Operations.SetRecoveryPointAsync(admitted, "charged", state, RecoveryContract, AbortToken);
        var snapshot = await host.Inspector.InspectAsync(key, AbortToken);

        snapshot!.Status.Should().Be(IdempotencyPeekStatus.Pending);
        snapshot.RecoveryPoint.Should().Be("charged");
        snapshot.RecoveryContract.Should().Be(RecoveryContract);
        snapshot.RecoveryStateSizeBytes.Should().Be(state.Length);
    }

    [Fact]
    public virtual async Task should_inspect_without_creating_or_changing_the_record()
    {
        var absent = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        (await host.Inspector.InspectAsync(absent, AbortToken)).Should().BeNull();
        (await Fixture.ReadRecordAsync(HostKey(absent), AbortToken))
            .Should()
            .BeNull("inspecting a key never starts an operation");

        var key = CreateKey();
        var admitted = await AdmitAsync(host, key);
        await host.Operations.SetRecoveryPointAsync(admitted, "reserved", Payload("r-1"), RecoveryContract, AbortToken);
        var before = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);

        await host.Inspector.InspectAsync(key, AbortToken);
        await host.Inspector.InspectAsync(key, AbortToken);

        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken))
            .Should()
            .BeEquivalentTo(before, "an inspection writes nothing, not even the lease or retention");
    }

    /// <summary>
    /// Holds the record under a write lock that outlives its own statement (an enlisted, uncommitted completion), so
    /// only a provider whose reads never wait behind that lock returns before the unit ends.
    /// </summary>
    public virtual async Task should_inspect_without_waiting_on_an_uncommitted_write_to_the_record()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var admitted = await AdmitAsync(host, key);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Idempotency.FenceAsync(admitted, AbortToken);
                await unit.Idempotency.CompleteAsync(
                    admitted,
                    Payload("done"),
                    Contract,
                    cancellationToken: AbortToken
                );

                var snapshot = await host.Inspector.InspectAsync(key, AbortToken).Bounded();

                snapshot!
                    .Status.Should()
                    .Be(IdempotencyPeekStatus.Pending, "the completing transaction has not committed yet");
                snapshot.ResultSizeBytes.Should().BeNull();
            },
            AbortToken
        );

        (await host.Inspector.InspectAsync(key, AbortToken))!.Status.Should().Be(IdempotencyPeekStatus.Completed);
    }

    [Fact]
    public virtual async Task should_describe_the_provider_and_the_configured_defaults()
    {
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup.ConfigureOptions(options =>
                {
                    options.DefaultRetention = TimeSpan.FromHours(6);
                    options.DefaultLeaseDuration = TimeSpan.FromMinutes(3);
                    options.PurgeInterval = TimeSpan.FromMinutes(30);
                    options.PurgeBatchSize = 250;
                }),
            cancellationToken: AbortToken
        );

        var description = host.Inspector.Describe();

        description.Provider.Should().StartWith("Headless.Idempotency.");

        if (Fixture.RunsUnitsOnConnections)
        {
            description.Location.Should().NotBeNullOrWhiteSpace("a relational provider names the table it reads");
        }

        description.DefaultRetention.Should().Be(TimeSpan.FromHours(6));
        description.DefaultLeaseDuration.Should().Be(TimeSpan.FromMinutes(3));
        description.PurgeBatchSize.Should().Be(250);
        description.PurgeInterval.Should().Be(Fixture.PurgeDeletesRecords ? TimeSpan.FromMinutes(30) : null);
    }

    #endregion

    #region Purge

    public virtual async Task should_purge_only_records_past_retention_whose_lease_is_not_live()
    {
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var past = Retention + TimeSpan.FromHours(1);

        var completedOld = CreateKey();
        await host.Operations.CompleteAsync(
            await AdmitAsync(host, completedOld),
            Payload("old"),
            Contract,
            cancellationToken: AbortToken
        );
        await Fixture.ShiftRecordIntoPastAsync(HostKey(completedOld), past, AbortToken);

        var releasedOld = CreateKey();
        await host.Operations.ReleaseAsync(await AdmitAsync(host, releasedOld), AbortToken);
        await Fixture.ShiftRecordIntoPastAsync(HostKey(releasedOld), past, AbortToken);

        // An attempt that crashed: its lease expired without a completion or a release.
        var abandonedOld = CreateKey();
        await AdmitAsync(host, abandonedOld);
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(abandonedOld), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        await Fixture.ShiftRecordIntoPastAsync(HostKey(abandonedOld), past, AbortToken);

        // An attempt whose lease outlived the record's retention: it may still complete, so its record stays.
        var liveOld = CreateKey();
        var liveOldAttempt = await AdmitAsync(host, liveOld);
        await Fixture.ShiftRecordIntoPastAsync(HostKey(liveOld), past, AbortToken);

        var inFlight = CreateKey();
        var live = await AdmitAsync(host, inFlight);

        var completedFresh = CreateKey();
        await host.Operations.CompleteAsync(
            await AdmitAsync(host, completedFresh),
            Payload("fresh"),
            Contract,
            cancellationToken: AbortToken
        );

        string[] doomed = [completedOld, releasedOld, abandonedOld];
        string[] kept = [liveOld, inFlight, completedFresh];

        // An age cutoff further back than any of them spares them all.
        await _PurgeAllAsync(host, olderThan: past + TimeSpan.FromHours(1));

        foreach (var key in doomed.Concat(kept))
        {
            (await Fixture.ReadRecordAsync(HostKey(key), AbortToken)).Should().NotBeNull();
        }

        (await host.Store.PurgeAsync(TimeSpan.Zero, limit: 1, AbortToken)).Should().Be(1, "the limit bounds a call");
        await _PurgeAllAsync(host, olderThan: TimeSpan.Zero);

        foreach (var key in doomed)
        {
            (await Fixture.ReadRecordAsync(HostKey(key), AbortToken)).Should().BeNull($"'{key}' is past retention");
        }

        foreach (var key in kept)
        {
            (await Fixture.ReadRecordAsync(HostKey(key), AbortToken)).Should().NotBeNull($"'{key}' is retained");
        }

        (await Fixture.ReadRecordAsync(HostKey(inFlight), AbortToken))!.Generation.Should().Be(live.Generation);
        (await Fixture.ReadRecordAsync(HostKey(liveOld), AbortToken))!
            .Generation.Should()
            .Be(liveOldAttempt.Generation);
    }

    public virtual async Task should_keep_a_live_attempt_record_past_retention_until_its_lease_expires()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var live = await AdmitAsync(host, key);
        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), Retention + TimeSpan.FromHours(1), AbortToken);
        await _PurgeAllAsync(host, olderThan: TimeSpan.Zero);

        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken)).Should().NotBeNull("its lease is still live");

        var other = await host.Operations.AdmitAsync(
            key,
            OtherFingerprint,
            leaseDuration: LongLease,
            retention: Retention,
            cancellationToken: AbortToken
        );

        other
            .Disposition.Should()
            .Be(IdempotentDisposition.Conflict, "a live attempt keeps its record bound even past retention");
        (await AdmitAsync(host, key)).Disposition.Should().Be(IdempotentDisposition.InFlight);

        // Once the lease expires the purge takes the record, and the late attempt can no longer complete.
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        await _PurgeAllAsync(host, olderThan: TimeSpan.Zero);

        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken)).Should().BeNull();

        var complete = async () =>
            await host.Operations.CompleteAsync(live, Payload("late"), Contract, cancellationToken: AbortToken);

        (await complete.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Stale);
    }

    public virtual async Task should_draw_a_higher_generation_after_the_record_was_purged()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var first = await AdmitAsync(host, key);
        await host.Operations.CompleteAsync(first, Payload("first"), Contract, cancellationToken: AbortToken);
        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), Retention + TimeSpan.FromHours(1), AbortToken);
        await _PurgeAllAsync(host, olderThan: TimeSpan.Zero);

        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken)).Should().BeNull();

        var second = await AdmitAsync(host, key);

        second.IsAdmitted.Should().BeTrue();
        second.IsTakeover.Should().BeFalse("the purged record named no unfinished attempt");
        second
            .Generation.Should()
            .BeGreaterThan(first.Generation!.Value, "generations come from one store-wide sequence, not the row");

        // The zombie of the purged record can never match the new one.
        var zombie = async () =>
            await host.Operations.CompleteAsync(first, Payload("zombie"), Contract, cancellationToken: AbortToken);

        await zombie.Should().ThrowAsync<StaleAdmissionException>();
    }

    public virtual async Task should_purge_records_from_the_retention_service()
    {
        var purged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup.ConfigureOptions(options =>
                {
                    options.PurgeInterval = TimeSpan.FromMilliseconds(100);
                    options.DefaultRetention = Retention;
                }),
            services =>
                services.AddLogging(logging =>
                    logging.SetMinimumLevel(LogLevel.Debug).AddProvider(new PurgeLoggerProvider(purged))
                ),
            AbortToken
        );
        var past = Retention + TimeSpan.FromHours(1);

        var completed = CreateKey();
        await host.Operations.CompleteAsync(
            await AdmitAsync(host, completed),
            Payload("old"),
            Contract,
            cancellationToken: AbortToken
        );
        await Fixture.ShiftRecordIntoPastAsync(HostKey(completed), past, AbortToken);

        var inFlight = CreateKey();
        await AdmitAsync(host, inFlight);

        await host.RetentionService.StartAsync(AbortToken);

        try
        {
            // The service logs each round after its delete committed, so the row is gone once a round reports deleting one.
            await purged.Task.Bounded(IdempotencyFixtureExtensions.ReleaseTimeout);

            (await Fixture.ReadRecordAsync(HostKey(completed), AbortToken))
                .Should()
                .BeNull("the retention service purges on its interval");
        }
        finally
        {
            await host.RetentionService.StopAsync(AbortToken);
        }

        (await Fixture.ReadRecordAsync(HostKey(inFlight), AbortToken)).Should().NotBeNull();
    }

    #endregion

    #region Recovery points

    public virtual async Task should_hand_a_takeover_the_last_recovery_point_the_crashed_attempt_committed()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var first = await AdmitAsync(host, key);
        first.RecoveryPoint.Should().BeNull("a first admission has nothing to resume");

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Idempotency.SetRecoveryPointAsync(
                    first,
                    "reserved",
                    Payload("reservation-1"),
                    RecoveryContract,
                    AbortToken
                );
            },
            AbortToken
        );

        // A later point replaces the earlier one; the autonomous form commits on its own.
        await host.Operations.SetRecoveryPointAsync(
            first,
            "charged",
            Payload("charge-1"),
            RecoveryContract,
            AbortToken
        );

        var stored = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        stored!.RecoveryPoint.Should().Be("charged");
        Text(stored.RecoveryState!).Should().Be("charge-1");
        stored.RecoveryContract.Should().Be(RecoveryContract);
        stored.Generation.Should().Be(first.Generation, "a recovery point changes nothing but itself");
        stored.Status.Should().Be(IdempotencyRecordStatus.Pending);

        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        var second = await AdmitAsync(host, key);

        second.IsAdmitted.Should().BeTrue();
        second.IsTakeover.Should().BeTrue();
        second.RecoveryPoint.Should().NotBeNull();
        second.RecoveryPoint!.Name.Should().Be("charged");
        Text(second.RecoveryPoint.State).Should().Be("charge-1");
        second.RecoveryPoint.Contract.Should().Be(RecoveryContract);
        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken))!
            .RecoveryPoint.Should()
            .Be("charged", "the takeover keeps the point until it records its own or completes");
    }

    public virtual async Task should_refuse_a_recovery_point_from_an_attempt_that_lost_the_key_and_write_nothing()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var first = await AdmitAsync(host, key);
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);

        var expired = async () =>
            await host.Operations.SetRecoveryPointAsync(first, "late", Payload("x"), RecoveryContract, AbortToken);

        (await expired.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Expired);
        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken))!.RecoveryPoint.Should().BeNull();

        var second = await AdmitAsync(host, key);
        await host.Operations.SetRecoveryPointAsync(second, "owner", Payload("mine"), RecoveryContract, AbortToken);
        var before = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                var enlisted = async () =>
                    await unit.Idempotency.SetRecoveryPointAsync(
                        first,
                        "zombie",
                        Payload("theirs"),
                        RecoveryContract,
                        AbortToken
                    );

                (await enlisted.Should().ThrowAsync<StaleAdmissionException>())
                    .Which.Reason.Should()
                    .Be(IdempotentLeaseStatus.Stale);
                await unit.RollbackAsync();
            },
            AbortToken
        );

        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken))
            .Should()
            .BeEquivalentTo(before, "a refused recovery point writes nothing");
    }

    public virtual async Task should_not_expose_a_recovery_point_whose_unit_rolled_back()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var first = await AdmitAsync(host, key);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Idempotency.FenceAsync(first, AbortToken);
                await unit.Idempotency.SetRecoveryPointAsync(
                    first,
                    "rolled-back",
                    Payload("never"),
                    RecoveryContract,
                    AbortToken
                );
                await unit.RollbackAsync();
            },
            AbortToken
        );

        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken))!.RecoveryPoint.Should().BeNull();

        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        var second = await AdmitAsync(host, key);

        second.IsTakeover.Should().BeTrue();
        second.RecoveryPoint.Should().BeNull("the point rolled back with the step it recorded");
    }

    public virtual async Task should_clear_the_recovery_point_when_the_operation_completes()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var admitted = await AdmitAsync(host, key);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Idempotency.SetRecoveryPointAsync(
                    admitted,
                    "done",
                    Payload("receipt"),
                    RecoveryContract,
                    AbortToken
                );
                await unit.Idempotency.CompleteAsync(
                    admitted,
                    Payload("result"),
                    Contract,
                    cancellationToken: AbortToken
                );
            },
            AbortToken
        );

        var stored = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        stored!.Status.Should().Be(IdempotencyRecordStatus.Completed);
        stored.RecoveryPoint.Should().BeNull();
        stored.RecoveryState.Should().BeNull();
        stored.RecoveryContract.Should().BeNull();

        var replay = await AdmitAsync(host, key);
        replay.Disposition.Should().Be(IdempotentDisposition.Replay);
        replay.RecoveryPoint.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_keep_the_recovery_point_through_a_release_until_retention_resets_the_record()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var first = await AdmitAsync(host, key);
        await host.Operations.SetRecoveryPointAsync(
            first,
            "shipped",
            Payload("parcel-9"),
            RecoveryContract,
            AbortToken
        );
        (await host.Operations.ReleaseAsync(first, AbortToken)).Should().Be(IdempotentLeaseStatus.Released);

        var released = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        released!.Generation.Should().BeNull();
        released.RecoveryPoint.Should().Be("shipped", "a released attempt may have finished steps worth resuming");

        var second = await AdmitAsync(host, key);

        second.IsTakeover.Should().BeFalse("a release is not a crash");
        second.RecoveryPoint!.Name.Should().Be("shipped");
        Text(second.RecoveryPoint.State).Should().Be("parcel-9");

        (await host.Operations.ReleaseAsync(second, AbortToken)).Should().Be(IdempotentLeaseStatus.Released);
        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), Retention + TimeSpan.FromHours(1), AbortToken);
        var reset = await AdmitAsync(host, key);

        reset.IsAdmitted.Should().BeTrue();
        reset.RecoveryPoint.Should().BeNull("a record reset after its retention starts a new operation");
        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken))!.RecoveryPoint.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_refuse_an_oversized_recovery_state_before_any_write_and_store_one_at_the_limit()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var admitted = await AdmitAsync(host, key);
        var before = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        var oversized = new byte[IdempotencyFieldLimits.RecoveryStateMaxLength + 1];

        var autonomous = async () =>
            await host.Operations.SetRecoveryPointAsync(admitted, "big", oversized, RecoveryContract, AbortToken);

        await autonomous.Should().ThrowAsync<ArgumentException>();

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                var enlisted = async () =>
                    await unit.Idempotency.SetRecoveryPointAsync(
                        admitted,
                        "big",
                        oversized,
                        RecoveryContract,
                        AbortToken
                    );

                await enlisted.Should().ThrowAsync<ArgumentException>();
                await unit.RollbackAsync();
            },
            AbortToken
        );

        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken))
            .Should()
            .BeEquivalentTo(before, "an oversized state is refused before any write");

        var atLimit = new byte[IdempotencyFieldLimits.RecoveryStateMaxLength];
        atLimit.AsSpan().Fill(0x5A);
        var longest = new string('p', IdempotencyFieldLimits.RecoveryPointMaxLength);
        await host.Operations.SetRecoveryPointAsync(admitted, longest, atLimit, RecoveryContract, AbortToken);

        var stored = await Fixture.ReadRecordAsync(HostKey(key), AbortToken);
        stored!.RecoveryPoint.Should().Be(longest);
        stored.RecoveryState.Should().Equal(atLimit);
    }

    [Fact]
    public virtual async Task should_keep_recovery_points_of_different_tenants_independent()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        IdempotentAdmission tenantA;
        IdempotentAdmission tenantB;

        using (host.CurrentTenant.Change("tenant-a"))
        {
            tenantA = await AdmitAsync(host, key);
        }

        using (host.CurrentTenant.Change("tenant-b"))
        {
            tenantB = await AdmitAsync(host, key);
        }

        // The admission carries its own tenant, so the point lands on tenant-a's record whatever tenant is current.
        await host.Operations.SetRecoveryPointAsync(tenantA, "a-step", Payload("a"), RecoveryContract, AbortToken);

        await Fixture.ShiftLeaseIntoPastAsync(
            new IdempotencyRecordKey("tenant-a", key),
            LongLease + TimeSpan.FromMinutes(1),
            AbortToken
        );
        await Fixture.ShiftLeaseIntoPastAsync(
            new IdempotencyRecordKey("tenant-b", key),
            LongLease + TimeSpan.FromMinutes(1),
            AbortToken
        );

        using (host.CurrentTenant.Change("tenant-a"))
        {
            var resumed = await AdmitAsync(host, key);
            resumed.IsTakeover.Should().BeTrue();
            resumed.RecoveryPoint!.Name.Should().Be("a-step");
        }

        using (host.CurrentTenant.Change("tenant-b"))
        {
            var other = await AdmitAsync(host, key);
            other.IsTakeover.Should().BeTrue();
            other.Generation.Should().BeGreaterThan(tenantB.Generation!.Value);
            other.RecoveryPoint.Should().BeNull("tenant-b's record never had a point");
        }

        (await Fixture.ReadRecordAsync(HostKey(key), AbortToken)).Should().BeNull("the host scope has no record");
    }

    #endregion

    #region Tags and result replacement

    [Fact]
    public virtual async Task should_replace_settled_results_by_tag_and_preserve_admission_row_fingerprint_and_retention()
    {
        var keyA1 = CreateKey();
        var keyA2 = CreateKey();
        var keyOtherTag = CreateKey();
        var keyOtherContract = CreateKey();
        var keyPending = CreateKey();
        var keyOtherTenant = CreateKey();
        var subjectTag = $"subject:{Guid.NewGuid():N}";
        var otherTag = $"subject:{Guid.NewGuid():N}";
        const string otherContract = "other-result.v1";

        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        using (host.CurrentTenant.Change("tenant-a"))
        {
            var a1 = await AdmitAsync(host, keyA1);
            await host.Operations.AddTagsAsync(a1, [subjectTag, subjectTag, "shared:tag"], AbortToken);
            await host.Operations.CompleteAsync(a1, Payload("pii-a1"), Contract, cancellationToken: AbortToken);

            var a2 = await AdmitAsync(host, keyA2);
            await host.Operations.AddTagAsync(a2, subjectTag, AbortToken);
            await host.Operations.CompleteAsync(a2, Payload("pii-a2"), Contract, cancellationToken: AbortToken);

            var otherTagged = await AdmitAsync(host, keyOtherTag);
            await host.Operations.AddTagAsync(otherTagged, otherTag, AbortToken);
            await host.Operations.CompleteAsync(
                otherTagged,
                Payload("keep-other-tag"),
                Contract,
                cancellationToken: AbortToken
            );

            var differentContract = await AdmitAsync(host, keyOtherContract);
            await host.Operations.AddTagAsync(differentContract, subjectTag, AbortToken);
            await host.Operations.CompleteAsync(
                differentContract,
                Payload("keep-other-contract"),
                otherContract,
                cancellationToken: AbortToken
            );

            var pending = await AdmitAsync(host, keyPending);
            await host.Operations.AddTagAsync(pending, subjectTag, AbortToken);
        }

        using (host.CurrentTenant.Change("tenant-b"))
        {
            var otherTenant = await AdmitAsync(host, keyOtherTenant);
            await host.Operations.AddTagAsync(otherTenant, subjectTag, AbortToken);
            await host.Operations.CompleteAsync(
                otherTenant,
                Payload("keep-other-tenant"),
                Contract,
                cancellationToken: AbortToken
            );
        }

        var beforeA1 = await Fixture.ReadRecordAsync(new IdempotencyRecordKey("tenant-a", keyA1), AbortToken);
        var beforeA2 = await Fixture.ReadRecordAsync(new IdempotencyRecordKey("tenant-a", keyA2), AbortToken);

        int replaced;
        using (host.CurrentTenant.Change("tenant-a"))
        {
            replaced = await host.Operations.ReplaceResultsByTagAsync(
                subjectTag,
                Payload("erased"),
                Contract,
                expectedContract: Contract,
                cancellationToken: AbortToken
            );
        }

        replaced.Should().Be(2, "only the two settled records in tenant-a with subjectTag and Contract match");

        // Matching settled records keep fingerprint, generation, lease state, and retention while replaying replacement.
        var afterA1 = await Fixture.ReadRecordAsync(new IdempotencyRecordKey("tenant-a", keyA1), AbortToken);
        var afterA2 = await Fixture.ReadRecordAsync(new IdempotencyRecordKey("tenant-a", keyA2), AbortToken);
        afterA1!.Status.Should().Be(IdempotencyRecordStatus.Completed);
        afterA1.Generation.Should().Be(beforeA1!.Generation);
        afterA1.LeaseExpiresAt.Should().BeNull();
        afterA1.Fingerprint.Should().Equal(beforeA1.Fingerprint);
        afterA1.RetentionUntil.Should().Be(beforeA1.RetentionUntil);
        Text(afterA1.Result!).Should().Be("erased");
        afterA2!.Generation.Should().Be(beforeA2!.Generation);
        afterA2.RetentionUntil.Should().Be(beforeA2.RetentionUntil);
        Text(afterA2.Result!).Should().Be("erased");

        using (host.CurrentTenant.Change("tenant-a"))
        {
            var replayA1 = await AdmitAsync(host, keyA1);
            replayA1.Disposition.Should().Be(IdempotentDisposition.Replay);
            Text(replayA1.Result!.Payload).Should().Be("erased");

            var conflictA1 = await host.Operations.AdmitAsync(
                keyA1,
                OtherFingerprint,
                retention: Retention,
                cancellationToken: AbortToken
            );
            conflictA1.Disposition.Should().Be(IdempotentDisposition.Conflict, "original fingerprint stays intact");

            Text((await host.Operations.GetResultAsync(keyOtherTag, AbortToken))!.Payload)
                .Should()
                .Be("keep-other-tag");
            Text((await host.Operations.GetResultAsync(keyOtherContract, AbortToken))!.Payload)
                .Should()
                .Be("keep-other-contract");
            (await host.Operations.PeekAsync(keyPending, AbortToken)).Should().Be(IdempotencyPeekStatus.Pending);
        }

        using (host.CurrentTenant.Change("tenant-b"))
        {
            Text((await host.Operations.GetResultAsync(keyOtherTenant, AbortToken))!.Payload)
                .Should()
                .Be("keep-other-tenant");
        }
    }

    [Fact]
    public virtual async Task should_replace_settled_result_by_key_and_ignore_absent_pending_or_mismatched_contract()
    {
        var absentKey = CreateKey();
        var pendingKey = CreateKey();
        var settledKey = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var pending = await AdmitAsync(host, pendingKey);
        var settled = await AdmitAsync(host, settledKey);
        await host.Operations.CompleteAsync(settled, Payload("original"), Contract, cancellationToken: AbortToken);
        var before = await Fixture.ReadRecordAsync(HostKey(settledKey), AbortToken);

        (
            await host.Operations.ReplaceResultAsync(
                absentKey,
                Payload("scrubbed"),
                Contract,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeFalse();
        (
            await host.Operations.ReplaceResultAsync(
                pendingKey,
                Payload("scrubbed"),
                Contract,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeFalse();
        (
            await host.Operations.ReplaceResultAsync(
                settledKey,
                Payload("scrubbed"),
                Contract,
                expectedContract: "wrong-contract.v1",
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeFalse();
        Text((await host.Operations.GetResultAsync(settledKey, AbortToken))!.Payload).Should().Be("original");

        (
            await host.Operations.ReplaceResultAsync(
                settledKey,
                Payload("scrubbed"),
                Contract,
                expectedContract: Contract,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        var after = await Fixture.ReadRecordAsync(HostKey(settledKey), AbortToken);
        after!.Generation.Should().Be(before!.Generation);
        after.RetentionUntil.Should().Be(before.RetentionUntil);
        after.Fingerprint.Should().Equal(before.Fingerprint);
        Text(after.Result!).Should().Be("scrubbed");

        (await host.Operations.PeekAsync(pendingKey, AbortToken))
            .Should()
            .Be(IdempotencyPeekStatus.Pending, "pending record stayed intact");
        (await host.Operations.ReleaseAsync(pending, AbortToken)).Should().Be(IdempotentLeaseStatus.Released);
    }

    [Fact]
    public virtual async Task should_refuse_tagging_from_stale_or_completed_attempt_and_clear_tags_on_retention_reset()
    {
        var key = CreateKey();
        var oldTag = $"subject:old-{Guid.NewGuid():N}";
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var first = await AdmitAsync(host, key);
        await host.Operations.AddTagAsync(first, oldTag, AbortToken);
        await host.Operations.CompleteAsync(first, Payload("first"), Contract, cancellationToken: AbortToken);

        // Completed attempt can no longer tag.
        var tagAfterComplete = async () => await host.Operations.AddTagAsync(first, "subject:late", AbortToken);
        (await tagAfterComplete.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Completed);

        // A settled record whose retention elapsed (not yet purged) still has its stored payload scrubbed on disk.
        await Fixture.ShiftRecordIntoPastAsync(HostKey(key), Retention + TimeSpan.FromMinutes(1), AbortToken);
        if (await Fixture.ReadRecordAsync(HostKey(key), AbortToken) is not null)
        {
            (
                await host.Operations.ReplaceResultsByTagAsync(
                    oldTag,
                    Payload("wiped-past-retention"),
                    Contract,
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .Be(1);
            Text((await Fixture.ReadRecordAsync(HostKey(key), AbortToken))!.Result!)
                .Should()
                .Be("wiped-past-retention");
        }

        // Reset after retention elapses clears old tags so a fresh operation on the same key is not matched by them.
        var fresh = await host.Operations.AdmitAsync(
            key,
            OtherFingerprint,
            leaseDuration: LongLease,
            retention: Retention,
            cancellationToken: AbortToken
        );
        fresh.IsAdmitted.Should().BeTrue();
        await host.Operations.CompleteAsync(fresh, Payload("fresh-operation"), Contract, cancellationToken: AbortToken);

        (
            await host.Operations.ReplaceResultsByTagAsync(
                oldTag,
                Payload("must-not-match"),
                Contract,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be(0, "old tags were cleared when the record reset past retention");
        Text((await host.Operations.GetResultAsync(key, AbortToken))!.Payload).Should().Be("fresh-operation");

        // Expired attempt after takeover is refused as Stale.
        var staleKey = CreateKey();
        var expired = await AdmitAsync(host, staleKey);
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(staleKey), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        var takeover = await AdmitAsync(host, staleKey);
        takeover.IsTakeover.Should().BeTrue();

        var tagFromStale = async () => await host.Operations.AddTagAsync(expired, "subject:stale", AbortToken);
        (await tagFromStale.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Stale);
    }

    [Fact]
    public virtual async Task should_refuse_invalid_and_unportable_tags_before_any_write()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var admitted = await AdmitAsync(host, key);

        var empty = async () => await host.Operations.AddTagsAsync(admitted, [], AbortToken);
        await empty.Should().ThrowAsync<ArgumentException>();

        var tooMany = async () =>
            await host.Operations.AddTagsAsync(
                admitted,
                Enumerable.Range(0, IdempotencyFieldLimits.MaxTagsPerCall + 1).Select(static i => $"t:{i}").ToArray(),
                AbortToken
            );
        await tooMany.Should().ThrowAsync<ArgumentException>();

        foreach (
            var invalid in (string[])
                [
                    "",
                    " ",
                    "tag ",
                    " tag",
                    "tag\t",
                    "tag\0",
                    "tag" + (char)0xD800,
                    new string('a', IdempotencyFieldLimits.TagMaxLength + 1),
                ]
        )
        {
            var addInvalid = async () => await host.Operations.AddTagAsync(admitted, invalid, AbortToken);
            await addInvalid.Should().ThrowAsync<ArgumentException>();

            var replaceInvalid = async () =>
                await host.Operations.ReplaceResultsByTagAsync(
                    invalid,
                    Payload("x"),
                    Contract,
                    cancellationToken: AbortToken
                );
            await replaceInvalid.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public virtual async Task should_add_only_the_missing_tags_when_a_call_mixes_new_existing_and_repeated_ones()
    {
        var key = CreateKey();
        var existing = $"order:{Guid.NewGuid():N}";
        var added = $"customer:{Guid.NewGuid():N}";
        var otherCase = existing.ToUpperInvariant();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var admitted = await AdmitAsync(host, key);
        await host.Operations.AddTagsAsync(admitted, [existing], AbortToken);
        await host.Operations.AddTagsAsync(admitted, [added, existing, added, otherCase], AbortToken);
        await host.Operations.AddTagsAsync(admitted, [existing, added], AbortToken);
        await host.Operations.CompleteAsync(admitted, Payload("done"), Contract, cancellationToken: AbortToken);

        foreach (var tag in new[] { existing, added, otherCase })
        {
            (
                await host.Operations.ReplaceResultsByTagAsync(
                    tag,
                    Payload("replaced"),
                    Contract,
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .Be(1, "the record carries the tag {0} once", tag);
        }
    }

    public virtual async Task should_commit_and_roll_back_enlisted_tag_and_result_replacement_atomically()
    {
        var key = CreateKey();
        var rolledBackTag = $"subject:rb-{Guid.NewGuid():N}";
        var committedTag = $"subject:ok-{Guid.NewGuid():N}";
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var admitted = await AdmitAsync(host, key);

        // Enlisted tag rolled back leaves no tag.
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Idempotency.AddTagAsync(admitted, rolledBackTag, AbortToken);
                await unit.RollbackAsync();
            },
            AbortToken
        );

        // Enlisted tag + completion committed together.
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Idempotency.AddTagAsync(admitted, committedTag, AbortToken);
                await unit.Idempotency.CompleteAsync(
                    admitted,
                    Payload("original-pii"),
                    Contract,
                    cancellationToken: AbortToken
                );
            },
            AbortToken
        );

        (
            await host.Operations.ReplaceResultsByTagAsync(
                rolledBackTag,
                Payload("should-not-match"),
                Contract,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be(0, "the rolled-back tag was never committed");

        // Enlisted scrub rolled back leaves original settled response intact.
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (
                    await unit.Idempotency.ReplaceResultsByTagAsync(
                        committedTag,
                        Payload("erased"),
                        Contract,
                        expectedContract: Contract,
                        cancellationToken: AbortToken
                    )
                )
                    .Should()
                    .Be(1);
                await unit.RollbackAsync();
            },
            AbortToken
        );

        Text((await host.Operations.GetResultAsync(key, AbortToken))!.Payload)
            .Should()
            .Be("original-pii", "rolling back the erasure unit preserves the original settled result");

        // Enlisted scrub committed persists the replacement.
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (
                    await unit.Idempotency.ReplaceResultsByTagAsync(
                        committedTag,
                        Payload("erased"),
                        Contract,
                        expectedContract: Contract,
                        cancellationToken: AbortToken
                    )
                )
                    .Should()
                    .Be(1);
            },
            AbortToken
        );

        Text((await host.Operations.GetResultAsync(key, AbortToken))!.Payload).Should().Be("erased");

        // Enlisted ReplaceResultAsync by key also obeys commit/rollback.
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (
                    await unit.Idempotency.ReplaceResultAsync(
                        key,
                        Payload("re-erased"),
                        Contract,
                        cancellationToken: AbortToken
                    )
                )
                    .Should()
                    .BeTrue();
                await unit.RollbackAsync();
            },
            AbortToken
        );

        Text((await host.Operations.GetResultAsync(key, AbortToken))!.Payload).Should().Be("erased");

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (
                    await unit.Idempotency.ReplaceResultAsync(
                        key,
                        Payload("re-erased"),
                        Contract,
                        cancellationToken: AbortToken
                    )
                )
                    .Should()
                    .BeTrue();
            },
            AbortToken
        );

        Text((await host.Operations.GetResultAsync(key, AbortToken))!.Payload).Should().Be("re-erased");
    }

    #endregion

    /// <summary>The stored key of a host-scope record.</summary>
    protected static IdempotencyRecordKey HostKey(string key)
    {
        return new IdempotencyRecordKey("", key);
    }

    /// <summary>Returns an idempotency key no other test uses.</summary>
    protected static string CreateKey()
    {
        return $"key-{Guid.NewGuid():N}";
    }

    protected static ReadOnlyMemory<byte> Payload(string text)
    {
        return Encoding.UTF8.GetBytes(text);
    }

    protected static string Text(ReadOnlyMemory<byte> payload)
    {
        return Encoding.UTF8.GetString(payload.Span);
    }

    /// <summary>Admits <paramref name="key" /> autonomously with the suite's fingerprint, lease, and retention.</summary>
    protected Task<IdempotentAdmission> AdmitAsync(IdempotencyHost host, string key)
    {
        return host
            .Operations.AdmitAsync(
                key,
                Fingerprint,
                leaseDuration: LongLease,
                retention: Retention,
                cancellationToken: AbortToken
            )
            .AsTask();
    }

    private async Task _PurgeAllAsync(IdempotencyHost host, TimeSpan olderThan)
    {
        const int batch = 1000;

        while (await host.Store.PurgeAsync(olderThan, batch, AbortToken) >= batch) { }
    }

    /// <summary>Completes once the retention service reports a purge round that deleted at least one record.</summary>
    private sealed class PurgeLoggerProvider(TaskCompletionSource purged) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (
                string.Equals(eventId.Name, "IdempotencyPurged", StringComparison.Ordinal)
                && state is IReadOnlyList<KeyValuePair<string, object?>> fields
                && fields.Any(static field => field is { Key: "RecordCount", Value: int count and > 0 })
            )
            {
                purged.TrySetResult();
            }
        }

        public void Dispose() { }
    }
}
