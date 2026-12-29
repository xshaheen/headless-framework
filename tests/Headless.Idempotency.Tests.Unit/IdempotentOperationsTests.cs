// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Idempotency;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using static Tests.IdempotencyTestContext;

namespace Tests;

public sealed class IdempotentOperationsTests : TestBase
{
    [Fact]
    public async Task should_commit_an_admitted_admission_in_an_owned_unit_before_returning()
    {
        // given
        var context = new IdempotencyTestContext();
        var unit = _GivenOwnedUnit(context);
        context
            .Store.LockOrAdmitAsync(unit, RecordKey, Fingerprint, context.LeaseDuration, context.Retention, AbortToken)
            .Returns(Inserted());

        // when
        var admission = await context.Operations.AdmitAsync(Key, Fingerprint, cancellationToken: AbortToken);

        // then - first-time admission completes in one store call inside the owned unit, which commits once
        admission.Disposition.Should().Be(IdempotentDisposition.Admitted);
        await context
            .Store.Received(1)
            .LockOrAdmitAsync(unit, RecordKey, Fingerprint, context.LeaseDuration, context.Retention, AbortToken);
        await context
            .Store.DidNotReceiveWithAnyArgs()
            .AdmitAsync(default!, default, default!, default, default, default, AbortToken);
        await unit.Received(1).CompleteAsync(CancellationToken.None);
        await unit.DidNotReceive().RollbackAsync();
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
    }

    [Fact]
    public async Task should_roll_back_an_admission_that_did_not_admit()
    {
        // given
        var context = new IdempotencyTestContext();
        var unit = _GivenOwnedUnit(context);
        context
            .Store.LockOrAdmitAsync(unit, RecordKey, Fingerprint, context.LeaseDuration, context.Retention, AbortToken)
            .Returns(Pending(generation: 5, isLeaseLive: true));

        // when
        var admission = await context.Operations.AdmitAsync(Key, Fingerprint, cancellationToken: AbortToken);

        // then
        admission.Disposition.Should().Be(IdempotentDisposition.InFlight);
        await unit.Received(1).RollbackAsync();
        await unit.DidNotReceiveWithAnyArgs().CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_roll_back_and_rethrow_when_the_admission_fails()
    {
        // given
        var context = new IdempotencyTestContext();
        var unit = _GivenOwnedUnit(context);
        context
            .Store.LockOrAdmitAsync(unit, RecordKey, Fingerprint, context.LeaseDuration, context.Retention, AbortToken)
            .Returns(Pending(generation: 5, new IdempotencyFingerprint("v9", [1])));

        // when
        var act = async () => await context.Operations.AdmitAsync(Key, Fingerprint, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<NotSupportedException>();
        await unit.Received(1).RollbackAsync();
        await unit.DidNotReceiveWithAnyArgs().CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_commit_a_completion_in_an_owned_unit()
    {
        // given
        var context = new IdempotencyTestContext();
        var unit = _GivenOwnedUnit(context);

        // when
        await context.Operations.CompleteAsync(Admitted(), new byte[] { 1 }, "c/v1", cancellationToken: AbortToken);

        // then
        await context
            .Store.ReceivedWithAnyArgs(1)
            .CompleteAsync(default!, default, default, default, default!, default, AbortToken);
        await unit.Received(1).CompleteAsync(CancellationToken.None);
    }

    [Fact]
    public async Task should_roll_back_and_throw_when_an_expired_attempt_completes()
    {
        // given
        var context = new IdempotencyTestContext();
        var unit = _GivenOwnedUnit(context);
        context
            .Store.CompleteAsync(
                unit,
                RecordKey,
                Generation,
                Arg.Any<ReadOnlyMemory<byte>>(),
                "c/v1",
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
            await context.Operations.CompleteAsync(Admitted(), new byte[] { 1 }, "c/v1", cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<StaleAdmissionException>();
        await unit.Received(1).RollbackAsync();
        await unit.DidNotReceiveWithAnyArgs().CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_commit_a_release_and_roll_back_a_refused_one()
    {
        // given
        var context = new IdempotencyTestContext();
        var (released, _) = ActiveUnit();
        var (refused, _) = ActiveUnit();
        context.Store.BeginOwnedUnitAsync(AbortToken).Returns(released, refused);
        context
            .Store.ReleaseAsync(released, RecordKey, Generation, TimeSpan.FromDays(7), AbortToken)
            .Returns(IdempotentLeaseStatus.Released);
        context
            .Store.ReleaseAsync(refused, RecordKey, Generation, TimeSpan.FromDays(7), AbortToken)
            .Returns(IdempotentLeaseStatus.Expired);

        // when
        var first = await context.Operations.ReleaseAsync(Admitted(), AbortToken);
        var second = await context.Operations.ReleaseAsync(Admitted(), AbortToken);

        // then
        first.Should().Be(IdempotentLeaseStatus.Released);
        second.Should().Be(IdempotentLeaseStatus.Expired);
        await released.Received(1).CompleteAsync(CancellationToken.None);
        await refused.Received(1).RollbackAsync();
        await refused.DidNotReceiveWithAnyArgs().CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_renew_through_the_store_without_an_owned_unit()
    {
        // given
        var context = new IdempotencyTestContext();
        var renewed = new IdempotentLeaseRenewal(IdempotentLeaseStatus.Current, ExpiresAt);
        context.Store.RenewAsync(RecordKey, Generation, TimeSpan.FromMinutes(1), AbortToken).Returns(renewed);

        // when
        var result = await context.Operations.RenewAsync(Admitted(), TimeSpan.FromMinutes(1), AbortToken);

        // then
        result.Should().Be(renewed);
        await context.Store.DidNotReceiveWithAnyArgs().BeginOwnedUnitAsync(AbortToken);
    }

    [Fact]
    public async Task should_refuse_to_renew_an_admission_that_was_not_admitted()
    {
        // given
        var context = new IdempotencyTestContext();
        var replay = IdempotentAdmission.Replay(
            new IdempotencyKey("t1", Key),
            Fingerprint,
            new IdempotentResult([1], "c/v1")
        );

        // when
        var act = async () => await context.Operations.RenewAsync(replay, TimeSpan.FromMinutes(1), AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Replay*");
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_renewal_duration_outside_the_bounds_before_the_store()
    {
        // given
        var context = new IdempotencyTestContext();

        // when
        var act = async () => await context.Operations.RenewAsync(Admitted(), TimeSpan.FromDays(2), AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_peek_the_store_through_the_resolved_record_key()
    {
        // given
        var context = new IdempotencyTestContext();
        context.Store.PeekAsync(RecordKey, AbortToken).Returns(IdempotencyPeekStatus.Completed);

        // when
        var status = await context.Operations.PeekAsync(Key, AbortToken);

        // then
        status.Should().Be(IdempotencyPeekStatus.Completed);
        await context.Store.DidNotReceiveWithAnyArgs().BeginOwnedUnitAsync(AbortToken);
    }

    [Fact]
    public async Task should_refuse_to_peek_an_invalid_key()
    {
        // given
        var context = new IdempotencyTestContext();

        // when
        var act = async () => await context.Operations.PeekAsync(" bad", AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>();
        await context.Store.DidNotReceiveWithAnyArgs().PeekAsync(default, AbortToken);
    }

    [Fact]
    public async Task should_read_the_stored_result_through_the_resolved_record_key_without_a_unit()
    {
        // given
        var context = new IdempotencyTestContext();
        var stored = new IdempotentResult([1, 2], "test-result.v1");
        context.Store.GetResultAsync(RecordKey, AbortToken).Returns(stored);

        // when
        var result = await context.Operations.GetResultAsync(Key, AbortToken);

        // then
        result.Should().BeSameAs(stored);
        await context.Store.DidNotReceiveWithAnyArgs().BeginOwnedUnitAsync(AbortToken);
    }

    [Fact]
    public async Task should_refuse_to_read_the_result_of_an_invalid_key()
    {
        // given
        var context = new IdempotencyTestContext();

        // when
        var act = async () => await context.Operations.GetResultAsync(" bad", AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>();
        await context.Store.DidNotReceiveWithAnyArgs().GetResultAsync(default, AbortToken);
    }

    [Theory]
    [InlineData("Admit")]
    [InlineData("Complete")]
    [InlineData("SetRecoveryPoint")]
    [InlineData("Release")]
    [InlineData("AddTags")]
    [InlineData("ReplaceResult")]
    [InlineData("ReplaceResultsByTag")]
    public async Task should_preserve_the_primary_exception_when_rollback_throws(string operation)
    {
        // given - primary failure occurs and rolling back the broken connection also throws
        var context = new IdempotencyTestContext();
        var unit = _GivenOwnedUnit(context);
        var primary = new InvalidOperationException("primary store failure");
        unit.RollbackAsync().Returns(ValueTask.FromException(new IOException("broken connection")));

        context
            .Store.LockOrAdmitAsync(unit, RecordKey, Fingerprint, context.LeaseDuration, context.Retention, AbortToken)
            .Returns(_ => ValueTask.FromException<IdempotencyRecordState>(primary));
        context
            .Store.CompleteAsync(
                unit,
                RecordKey,
                Generation,
                Arg.Any<ReadOnlyMemory<byte>>(),
                "c/v1",
                TimeSpan.FromDays(7),
                AbortToken
            )
            .Returns(ValueTask.FromException(primary));
        context
            .Store.SetRecoveryPointAsync(
                unit,
                RecordKey,
                Generation,
                "step-1",
                Arg.Any<ReadOnlyMemory<byte>>(),
                "c/v1",
                AbortToken
            )
            .Returns(ValueTask.FromException(primary));
        context
            .Store.ReleaseAsync(unit, RecordKey, Generation, TimeSpan.FromDays(7), AbortToken)
            .Returns(_ => ValueTask.FromException<IdempotentLeaseStatus>(primary));
        context
            .Store.AddTagsAsync(unit, RecordKey, Generation, Arg.Any<IReadOnlyList<string>>(), AbortToken)
            .Returns(ValueTask.FromException(primary));
        context
            .Store.ReplaceResultAsync(unit, RecordKey, Arg.Any<ReadOnlyMemory<byte>>(), "c/v1", null, AbortToken)
            .Returns(_ => ValueTask.FromException<bool>(primary));
        context
            .Store.ReplaceResultsByTagAsync(
                unit,
                "t1",
                "subject:1",
                Arg.Any<ReadOnlyMemory<byte>>(),
                "c/v1",
                null,
                AbortToken
            )
            .Returns(_ => ValueTask.FromException<int>(primary));

        // when
        Func<Task> act = operation switch
        {
            "Admit" => async () => await context.Operations.AdmitAsync(Key, Fingerprint, cancellationToken: AbortToken),
            "Complete" => async () =>
                await context.Operations.CompleteAsync(
                    Admitted(),
                    new byte[] { 1 },
                    "c/v1",
                    cancellationToken: AbortToken
                ),
            "SetRecoveryPoint" => async () =>
                await context.Operations.SetRecoveryPointAsync(
                    Admitted(),
                    "step-1",
                    new byte[] { 1 },
                    "c/v1",
                    AbortToken
                ),
            "Release" => async () => await context.Operations.ReleaseAsync(Admitted(), AbortToken),
#pragma warning disable HF2005 // False positive: unit is the mocked owned unit stub returned by BeginOwnedUnitAsync, not an active caller unit.
            "AddTags" => async () => await context.Operations.AddTagAsync(Admitted(), "subject:1", AbortToken),
#pragma warning restore HF2005
            "ReplaceResult" => async () =>
                await context.Operations.ReplaceResultAsync(
                    Key,
                    new byte[] { 1 },
                    "c/v1",
                    cancellationToken: AbortToken
                ),
            _ => async () =>
                await context.Operations.ReplaceResultsByTagAsync(
                    "subject:1",
                    new byte[] { 1 },
                    "c/v1",
                    cancellationToken: AbortToken
                ),
        };

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(primary);
    }

    [Fact]
    public async Task should_reject_sub_microsecond_lease_duration_after_truncation()
    {
        // given - options bypassing startup validation (for example via runtime reload)
        var context = new IdempotencyTestContext();
        var unit = _GivenOwnedUnit(context);
        context
            .Store.LockOrAdmitAsync(unit, RecordKey, Fingerprint, Arg.Any<TimeSpan>(), context.Retention, AbortToken)
            .Returns(Inserted());
        context.Options.MinimumLeaseDuration = TimeSpan.FromTicks(5);
        context.Options.DefaultLeaseDuration = TimeSpan.FromTicks(5);

        // when
        var act = async () => await context.Operations.AdmitAsync(Key, Fingerprint, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await context
            .Store.DidNotReceiveWithAnyArgs()
            .LockOrAdmitAsync(default!, default, default!, default, default, AbortToken);
    }

    [Fact]
    public async Task should_reject_retention_exceeding_max_retention_window()
    {
        // given
        var context = new IdempotencyTestContext();
        var unit = _GivenOwnedUnit(context);
        context
            .Store.LockOrAdmitAsync(unit, RecordKey, Fingerprint, Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), AbortToken)
            .Returns(Inserted());

        // when
        var justOver = async () =>
            await context.Operations.AdmitAsync(
                Key,
                Fingerprint,
                retention: RetentionBatchOptions.MaxRetentionWindow + TimeSpan.FromTicks(1),
                cancellationToken: AbortToken
            );
        var max = async () =>
            await context.Operations.AdmitAsync(
                Key,
                Fingerprint,
                retention: TimeSpan.MaxValue,
                cancellationToken: AbortToken
            );

        // then
        await justOver.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await max.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await context
            .Store.DidNotReceiveWithAnyArgs()
            .LockOrAdmitAsync(default!, default, default!, default, default, AbortToken);
    }

    private IUnitOfWork _GivenOwnedUnit(IdempotencyTestContext context)
    {
        var (unit, _) = ActiveUnit(isOwned: true);
        context.Store.BeginOwnedUnitAsync(AbortToken).Returns(unit);

        return unit;
    }
}
