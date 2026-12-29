// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Idempotency;
using Headless.Testing.Tests;
using static Tests.IdempotencyTestContext;

namespace Tests;

public sealed class UnitOfWorkIdempotencySettlementTests : TestBase
{
    private static readonly byte[] _Result = [4, 5, 6];
    private static readonly IdempotentResult _Stored = new(_Result, "orders.receipt/v1");
    private const string _Contract = "orders.receipt/v1";

    [Fact]
    public async Task should_complete_directly_through_the_store_without_a_prior_locking_read()
    {
        // given
        var context = new IdempotencyTestContext();
        var (unit, _) = ActiveUnit();
        var admission = Admitted();

        // when
        await context.Feature.CompleteAsync(unit, admission, _Result, _Contract, cancellationToken: AbortToken);

        // then - the admission's own retention applies when the caller passes none, and no redundant LockAsync runs
        await context
            .Store.Received(1)
            .CompleteAsync(
                unit,
                RecordKey,
                Generation,
                Arg.Is<ReadOnlyMemory<byte>>(m => _Result.SequenceEqual(m.ToArray())),
                _Contract,
                TimeSpan.FromDays(7),
                AbortToken
            );
        await context.Store.DidNotReceiveWithAnyArgs().LockAsync(default!, default, AbortToken);
    }

    public static TheoryData<NotOwnedRecord, IdempotentLeaseStatus> NotOwned =>
        new()
        {
            { NotOwnedRecord.ExpiredLease, IdempotentLeaseStatus.Expired },
            { NotOwnedRecord.NewerGeneration, IdempotentLeaseStatus.Stale },
            { NotOwnedRecord.Released, IdempotentLeaseStatus.Released },
            { NotOwnedRecord.Completed, IdempotentLeaseStatus.Completed },
            { NotOwnedRecord.Missing, IdempotentLeaseStatus.Stale },
        };

    private static IdempotencyRecordState? _Record(NotOwnedRecord kind)
    {
        return kind switch
        {
            NotOwnedRecord.ExpiredLease => Pending(generation: Generation, isLeaseLive: false),
            NotOwnedRecord.NewerGeneration => Pending(generation: 8, isLeaseLive: true),
            NotOwnedRecord.Released => Pending(generation: null),
            NotOwnedRecord.Completed => Completed(_Stored),
            NotOwnedRecord.Missing => null,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    [Fact]
    public async Task should_propagate_stale_admission_when_the_store_refuses_completion()
    {
        // given
        var context = new IdempotencyTestContext();
        var (unit, _) = ActiveUnit();
        context
            .Store.CompleteAsync(
                unit,
                RecordKey,
                Generation,
                Arg.Any<ReadOnlyMemory<byte>>(),
                _Contract,
                TimeSpan.FromDays(7),
                AbortToken
            )
            .Returns(
                ValueTask.FromException(
                    new StaleAdmissionException(Admitted().Key, Generation, IdempotentLeaseStatus.Expired)
                )
            );

        // when
        var act = async () =>
            await context.Feature.CompleteAsync(unit, Admitted(), _Result, _Contract, cancellationToken: AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<StaleAdmissionException>();
        thrown.Which.Generation.Should().Be(Generation);
        thrown.Which.Key.Should().Be(new IdempotencyKey("t1", Key));
        thrown.Which.Reason.Should().Be(IdempotentLeaseStatus.Expired);
        await context.Store.DidNotReceiveWithAnyArgs().LockAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_refuse_to_complete_an_admission_that_was_not_admitted()
    {
        // given
        var context = new IdempotencyTestContext();
        var (unit, _) = ActiveUnit();
        var inFlight = IdempotentAdmission.InFlight(new IdempotencyKey("t1", Key), Fingerprint, 5, ExpiresAt);

        // when
        var act = async () =>
            await context.Feature.CompleteAsync(unit, inFlight, _Result, _Contract, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*InFlight*");
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_release_directly_through_the_store_without_a_prior_locking_read()
    {
        // given
        var context = new IdempotencyTestContext();
        var (unit, _) = ActiveUnit();
        context
            .Store.ReleaseAsync(unit, RecordKey, Generation, TimeSpan.FromDays(7), AbortToken)
            .Returns(IdempotentLeaseStatus.Released);

        // when
        var status = await context.Feature.ReleaseAsync(unit, Admitted(), AbortToken);

        // then
        status.Should().Be(IdempotentLeaseStatus.Released);
        await context.Store.Received(1).ReleaseAsync(unit, RecordKey, Generation, TimeSpan.FromDays(7), AbortToken);
        await context.Store.DidNotReceiveWithAnyArgs().LockAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_return_the_store_status_when_release_is_refused()
    {
        // given
        var context = new IdempotencyTestContext();
        var (unit, _) = ActiveUnit();
        context
            .Store.ReleaseAsync(unit, RecordKey, Generation, TimeSpan.FromDays(7), AbortToken)
            .Returns(IdempotentLeaseStatus.Stale);

        // when
        var status = await context.Feature.ReleaseAsync(unit, Admitted(), AbortToken);

        // then
        status.Should().Be(IdempotentLeaseStatus.Stale);
        await context.Store.DidNotReceiveWithAnyArgs().LockAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_fence_by_locking_the_record_without_preventing_retry()
    {
        // given
        var context = new IdempotencyTestContext();
        var (unit, _) = ActiveUnit(isOwned: false);
        context
            .Store.LockAsync(unit, RecordKey, AbortToken)
            .Returns(Pending(generation: Generation, isLeaseLive: true));

        // when
        await context.Feature.FenceAsync(unit, Admitted(), AbortToken);

        // then
        await context.Store.Received(1).LockAsync(unit, RecordKey, AbortToken);
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
    }

    [Theory]
    [MemberData(nameof(NotOwned))]
    public async Task should_refuse_the_fence_when_the_attempt_no_longer_owns_the_key(
        NotOwnedRecord kind,
        IdempotentLeaseStatus reason
    )
    {
        // given
        var context = new IdempotencyTestContext();
        var (unit, _) = ActiveUnit();
        context.Store.LockAsync(unit, RecordKey, AbortToken).Returns(_Record(kind));

        // when
        var act = async () => await context.Feature.FenceAsync(unit, Admitted(), AbortToken);

        // then
        (await act.Should().ThrowAsync<StaleAdmissionException>()).Which.Reason.Should().Be(reason);
    }

    [Fact]
    public void should_classify_released_record_as_stale_for_superseded_generation_and_released_for_releasing_generation()
    {
        // given
        var releasedBySelf = Pending(generation: null, lastGeneration: Generation);
        var releasedBySuccessor = Pending(generation: null, lastGeneration: Generation + 1);

        // when / then
        releasedBySelf.ClassifyFor(Generation).Should().Be(IdempotentLeaseStatus.Released);
        releasedBySuccessor.ClassifyFor(Generation).Should().Be(IdempotentLeaseStatus.Stale);
    }
}
