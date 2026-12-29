// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Idempotency;
using Headless.Idempotency.InMemory;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryIdempotencyRecordStoreTests : TestBase
{
    private const string _Contract = "test-result.v1";
    private static readonly TimeSpan _Lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _Retention = TimeSpan.FromHours(1);
    private static readonly IdempotencyFingerprint _Fingerprint = IdempotencyFingerprint.Compute("request-a");
    private static readonly IdempotencyFingerprint _OtherFingerprint = IdempotencyFingerprint.Compute("request-b");

    /// <summary>Long enough that a call not blocked on a held key has certainly returned.</summary>
    private static readonly TimeSpan _Returns = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task should_decide_leases_and_retention_by_the_injected_clock()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        await using var services = _CreateServices(clock);
        var operations = services.GetRequiredService<IIdempotentOperations>();

        // when
        var first = await _AdmitAsync(operations, _Fingerprint);
        clock.Advance(TimeSpan.FromSeconds(59));
        var inFlight = await _AdmitAsync(operations, _Fingerprint);
        clock.Advance(TimeSpan.FromSeconds(1));
        var takeover = await _AdmitAsync(operations, _Fingerprint);
        await operations.CompleteAsync(
            takeover,
            Encoding.UTF8.GetBytes("done"),
            _Contract,
            cancellationToken: AbortToken
        );
        var replay = await _AdmitAsync(operations, _Fingerprint);
        clock.Advance(_Retention);
        var peek = await operations.PeekAsync("key-1", AbortToken);
        var fresh = await _AdmitAsync(operations, _OtherFingerprint);

        // then — an expiry at the clock's instant is already over, for leases and retention alike
        first.LeaseExpiresAt.Should().Be(new DateTimeOffset(2026, 9, 26, 12, 1, 0, TimeSpan.Zero));
        inFlight.Disposition.Should().Be(IdempotentDisposition.InFlight);
        takeover.IsTakeover.Should().BeTrue();
        takeover.Generation.Should().BeGreaterThan(first.Generation!.Value);
        replay.Disposition.Should().Be(IdempotentDisposition.Replay);
        peek.Should().Be(IdempotencyPeekStatus.Absent);
        fresh.IsAdmitted.Should().BeTrue("the completed record's retention ended");
        fresh.IsTakeover.Should().BeFalse();
    }

    [Fact]
    public async Task should_stamp_one_admission_from_one_clock_reading_when_the_wall_clock_steps_back()
    {
        // given — the clock steps back 27 µs between the locked read and the grant of a re-admission on a released
        // record, which are two store calls in one unit
        var start = new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
        var clock = new SteppingBackTimeProvider(start, TimeSpan.FromMicroseconds(27));
        await using var services = _CreateServices(clock);
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var first = await _AdmitAsync(operations, _Fingerprint);
        await operations.ReleaseAsync(first, AbortToken);

        // Advance past retention and arm the step-back so the re-admission's first reading is the high water mark.
        clock.Arm(start + _Retention + TimeSpan.FromMinutes(1));

        // when
        var admitted = await _AdmitAsync(operations, _Fingerprint);

        // then — the lease and the retention of one admission come from the same instant
        var record = services
            .GetRequiredService<InMemoryIdempotencyStorage>()
            .Table.Read(new IdempotencyRecordKey("", "key-1"));
        clock.ArmedReadings.Should().BeGreaterThan(1, "the scenario needs the clock read more than once");
        record!.Lease.ExpiresAt.Should().Be(admitted.LeaseExpiresAt);
        (record.RetentionUntil - record.Lease.ExpiresAt!.Value).Should().Be(_Retention - _Lease);
    }

    [Fact]
    public async Task should_admit_exactly_one_of_many_racing_admissions_in_one_process()
    {
        // given
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var racers = Enumerable
            .Range(0, 64)
            .Select(_ =>
                Task.Run(
                    async () =>
                    {
                        await start.Task.Bounded();

                        return await _AdmitAsync(operations, _Fingerprint);
                    },
                    AbortToken
                )
            )
            .ToList();

        // when
        start.SetResult();
        var results = await Task.WhenAll(racers);

        // then
        var winner = results.Should().ContainSingle(static r => r.IsAdmitted).Subject;
        results
            .Where(static r => !r.IsAdmitted)
            .Should()
            .HaveCount(63)
            .And.AllSatisfy(r =>
            {
                r.Disposition.Should().Be(IdempotentDisposition.InFlight);
                r.Generation.Should().Be(winner.Generation);
            });
    }

    [Fact]
    public async Task should_refuse_a_unit_over_a_database_connection_before_any_write()
    {
        // given
        await using var services = _CreateServices();
        var enlisted = services.GetRequiredService<IUnitOfWorkIdempotency>();
        var unit = Substitute.For<IUnitOfWork>();
        unit.State.Returns(UnitOfWorkState.Active);
        unit.Resource.Returns(Substitute.For<IRelationalUnitOfWorkResource>());

        // when
        var act = async () => await enlisted.AdmitAsync(unit, "key-1", _Fingerprint, cancellationToken: AbortToken);

        // then — records in this process cannot commit or roll back with a database transaction
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*database transaction*InMemory*");
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
        (await services.GetRequiredService<IIdempotentOperations>().PeekAsync("key-1", AbortToken))
            .Should()
            .Be(IdempotencyPeekStatus.Absent, "the refused call wrote nothing");
    }

    [Fact]
    public async Task should_let_one_unit_fence_and_then_complete_the_same_record()
    {
        // given
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();
        var admitted = await _AdmitAsync(operations, _Fingerprint);

        // when — the unit already holds the record after the fence, so the completion must not wait on itself
        await factory.RunAsync(
            async (unit, _) =>
            {
                await unit.Idempotency.FenceAsync(admitted, AbortToken);
                await unit
                    .Idempotency.CompleteAsync(
                        admitted,
                        Encoding.UTF8.GetBytes("done"),
                        _Contract,
                        cancellationToken: AbortToken
                    )
                    .AsTask()
                    .WaitAsync(_Returns, AbortToken);
            },
            AbortToken
        );

        // then
        var replay = await _AdmitAsync(operations, _Fingerprint).WaitAsync(_Returns, AbortToken);
        replay.Disposition.Should().Be(IdempotentDisposition.Replay, "the completed unit released the record");
        Encoding.UTF8.GetString(replay.Result!.Payload.Span).Should().Be("done");
    }

    [Fact]
    public async Task should_release_the_record_and_drop_the_writes_when_a_unit_is_disposed_without_completing()
    {
        // given
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();
        long abandoned;

        // when
        await using (var unit = await factory.BeginAsync(cancellationToken: AbortToken))
        {
            var admission = await unit.Idempotency.AdmitAsync(
                "key-1",
                _Fingerprint,
                leaseDuration: _Lease,
                retention: _Retention,
                cancellationToken: AbortToken
            );
            abandoned = admission.Generation!.Value;
        }

        // then
        var next = await _AdmitAsync(operations, _Fingerprint).WaitAsync(_Returns, AbortToken);
        next.IsAdmitted.Should().BeTrue();
        next.IsTakeover.Should().BeFalse("the abandoned unit left no record behind");
        next.Generation.Should().BeGreaterThan(abandoned);
    }

    [Fact]
    public async Task should_release_the_record_when_a_unit_rolls_back()
    {
        // given
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();
        var admitted = await _AdmitAsync(operations, _Fingerprint);

        // when
        await factory.RunAsync(
            async (unit, _) =>
            {
                (await unit.Idempotency.ReleaseAsync(admitted, AbortToken)).Should().Be(IdempotentLeaseStatus.Released);
                await unit.RollbackAsync();
            },
            AbortToken
        );

        // then — the release never happened, and the record is free for the next call at once
        var renewed = await operations
            .RenewAsync(admitted, _Lease, AbortToken)
            .AsTask()
            .WaitAsync(_Returns, AbortToken);
        renewed.IsRenewed.Should().BeTrue();
    }

    [Fact]
    public async Task should_skip_a_record_a_unit_holds_and_purge_it_once_the_unit_ends()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        await using var services = _CreateServices(clock);
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var store = services.GetRequiredService<IIdempotencyRecordStore>();
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();
        var admitted = await _AdmitAsync(operations, _Fingerprint);
        await operations.CompleteAsync(
            admitted,
            Encoding.UTF8.GetBytes("done"),
            _Contract,
            cancellationToken: AbortToken
        );
        clock.Advance(_Retention);

        // when
        var whileHeld = await factory.RunAsync(
            async (unit, ct) =>
            {
                // The admission resets the expired record inside the unit, holding its lock until the unit ends
                // without committing, so the reset is dropped and the old record stays for the purge.
                (await unit.Idempotency.AdmitAsync("key-1", _Fingerprint, cancellationToken: ct))
                    .IsAdmitted.Should()
                    .BeTrue();
                var purged = await store.PurgeAsync(TimeSpan.Zero, 100, ct);
                await unit.RollbackAsync();

                return purged;
            },
            AbortToken
        );

        var afterwards = await store.PurgeAsync(TimeSpan.Zero, 100, AbortToken);

        // then
        whileHeld.Should().Be(0, "a record a unit holds is left for a later purge");
        afterwards.Should().Be(1);
        (await operations.PeekAsync("key-1", AbortToken)).Should().Be(IdempotencyPeekStatus.Absent);
    }

    [Fact]
    public void should_name_the_in_memory_provider_and_refuse_a_second_one()
    {
        // when
        var none = () => new ServiceCollection().AddHeadlessIdempotency(static _ => { });
        var two = () =>
            new ServiceCollection().AddHeadlessIdempotency(static setup =>
            {
                setup.UseInMemory();
                setup.UseInMemory();
            });

        // then
        none.Should().Throw<InvalidOperationException>().WithMessage("*`UseInMemory`*");
        two.Should().Throw<InvalidOperationException>().WithMessage("*Multiple storage providers*");
    }

    [Fact]
    public async Task should_replace_record_tagged_and_settled_earlier_in_the_same_unit_and_wait_for_in_flight_completion()
    {
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();

        // 1. Same-unit tag + complete + ReplaceResultsByTagAsync observes staged rows.
        await factory.RunAsync(
            async (sameUnit, _) =>
            {
                var admitted = await sameUnit.Idempotency.AdmitAsync(
                    "same-unit-key",
                    _Fingerprint,
                    leaseDuration: _Lease,
                    retention: _Retention,
                    cancellationToken: AbortToken
                );
                await sameUnit.Idempotency.AddTagAsync(admitted, "subject:same-unit", AbortToken);
                await sameUnit.Idempotency.CompleteAsync(
                    admitted,
                    Encoding.UTF8.GetBytes("pii"),
                    _Contract,
                    cancellationToken: AbortToken
                );
                (
                    await sameUnit.Idempotency.ReplaceResultsByTagAsync(
                        "subject:same-unit",
                        Encoding.UTF8.GetBytes("scrubbed"),
                        _Contract,
                        cancellationToken: AbortToken
                    )
                )
                    .Should()
                    .Be(1);
            },
            AbortToken
        );

        Encoding
            .UTF8.GetString((await operations.GetResultAsync("same-unit-key", AbortToken))!.Payload.Span)
            .Should()
            .Be("scrubbed");

        // 2. Concurrent completion holds the row lock on a tagged Active row: scrub waits for commit and scrubs it.
        var concurrent = await _AdmitAsync(operations, _Fingerprint);
        await operations.AddTagAsync(concurrent, "subject:race", AbortToken);

        Task<int> scrubTask = null!;

        // The block's commit lets the blocked scrub take the row lock and observe the Settled state.
        await factory.RunAsync(
            async (completingUnit, _) =>
            {
                await completingUnit.Idempotency.CompleteAsync(
                    concurrent,
                    Encoding.UTF8.GetBytes("race-pii"),
                    _Contract,
                    cancellationToken: AbortToken
                );

#pragma warning disable HF2005 // The rival scrub runs outside the unit on purpose, to wait on the record that the unit holds.
                scrubTask = operations
                    .ReplaceResultsByTagAsync(
                        "subject:race",
                        Encoding.UTF8.GetBytes("race-scrubbed"),
                        _Contract,
                        cancellationToken: AbortToken
                    )
                    .AsTask();
#pragma warning restore HF2005
            },
            AbortToken
        );
        (await scrubTask.WaitAsync(_Returns, AbortToken)).Should().Be(1);

        Encoding
            .UTF8.GetString((await operations.GetResultAsync("key-1", AbortToken))!.Payload.Span)
            .Should()
            .Be("race-scrubbed");
    }

    [Fact]
    public async Task should_keep_fence_lock_when_replace_results_by_tag_skips_the_fenced_active_key_in_the_same_unit()
    {
        // given - an active record tagged with subject:fenced
        await using var services = _CreateServices();
        var operations = services.GetRequiredService<IIdempotentOperations>();
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();
        var admitted = await _AdmitAsync(operations, _Fingerprint);
        await operations.AddTagAsync(admitted, "subject:fenced", AbortToken);

        // when - one unit fences the active key and then scrubs the same tag (skipping the active key)
        Task<IdempotentLeaseStatus>? concurrentRelease = null;

        await factory.RunAsync(
            async (unit, _) =>
            {
                await unit.Idempotency.FenceAsync(admitted, AbortToken);
                (
                    await unit.Idempotency.ReplaceResultsByTagAsync(
                        "subject:fenced",
                        Encoding.UTF8.GetBytes("scrubbed"),
                        _Contract,
                        cancellationToken: AbortToken
                    )
                )
                    .Should()
                    .Be(0);

                // then - the fence lock must stay held until the unit ends, blocking a concurrent release
#pragma warning disable HF2005 // The rival release runs outside the unit on purpose, to wait on the record that the unit holds.
                concurrentRelease = operations.ReleaseAsync(admitted, AbortToken).AsTask();
#pragma warning restore HF2005
                concurrentRelease.IsCompleted.Should().BeFalse("the unit still holds the fence lock on the active key");

                await unit.Idempotency.CompleteAsync(
                    admitted,
                    Encoding.UTF8.GetBytes("committed"),
                    _Contract,
                    cancellationToken: AbortToken
                );
            },
            AbortToken
        );

        (await concurrentRelease!.WaitAsync(_Returns, AbortToken))
            .Should()
            .Be(IdempotentLeaseStatus.Completed, "the blocked release resumes only after the fenced unit completes");
    }

    private Task<IdempotentAdmission> _AdmitAsync(IIdempotentOperations operations, IdempotencyFingerprint fingerprint)
    {
        return operations
            .AdmitAsync(
                "key-1",
                fingerprint,
                leaseDuration: _Lease,
                retention: _Retention,
                cancellationToken: AbortToken
            )
            .AsTask();
    }

    /// <summary>Returns a fixed instant until armed, then <c>armedAt</c> on the first reading and <c>armedAt - stepBack</c> thereafter.</summary>
    private sealed class SteppingBackTimeProvider(DateTimeOffset start, TimeSpan stepBack) : TimeProvider
    {
        private DateTimeOffset? _armedAt;
        private int _armedReadings;

        public int ArmedReadings => Volatile.Read(ref _armedReadings);

        public void Arm(DateTimeOffset at)
        {
            _armedAt = at;
            Volatile.Write(ref _armedReadings, 0);
        }

        public override DateTimeOffset GetUtcNow()
        {
            if (_armedAt is not { } at)
            {
                return start;
            }

            return Interlocked.Increment(ref _armedReadings) == 1 ? at : at - stepBack;
        }
    }

    private static ServiceProvider _CreateServices(TimeProvider? clock = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.AddHeadlessIdempotency(setup =>
        {
            setup.UseInMemory();
            setup.ConfigureOptions(static options => options.PurgeInterval = null);
        });

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
