// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Idempotency;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>
/// Conformance base for durable idempotency providers (relational and in-memory) that support enlisted operations,
/// fencing, retention purge, and recovery points. Non-blocking peek/inspect reads under an uncommitted write remain
/// opt-in on each leaf because non-RCSI SQL Server blocks plain reads on an uncommitted exclusive row lock.
/// </summary>
public abstract class DurableIdempotencyConformanceTests<TFixture>(TFixture fixture)
    : IdempotencyConformanceTests<TFixture>(fixture)
    where TFixture : IIdempotencyFixture
{
    [Fact]
    public override Task should_serialize_parallel_enlisted_admissions_and_replay_the_winner()
    {
        return base.should_serialize_parallel_enlisted_admissions_and_replay_the_winner();
    }

    [Fact]
    public override Task should_admit_a_blocked_admission_when_the_enlisted_winner_rolls_back()
    {
        return base.should_admit_a_blocked_admission_when_the_enlisted_winner_rolls_back();
    }

    [Fact]
    public override Task should_leave_no_record_when_an_enlisted_admission_rolls_back()
    {
        return base.should_leave_no_record_when_an_enlisted_admission_rolls_back();
    }

    [Fact]
    public virtual async Task should_answer_stale_to_an_older_attempt_fencing_after_a_newer_one_released()
    {
        var key = CreateKey();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var older = await AdmitAsync(host, key);
        await Fixture.ShiftLeaseIntoPastAsync(HostKey(key), LongLease + TimeSpan.FromMinutes(1), AbortToken);
        var newer = await AdmitAsync(host, key);
        newer.IsTakeover.Should().BeTrue();
        (await host.Operations.ReleaseAsync(newer, AbortToken)).Should().Be(IdempotentLeaseStatus.Released);

        await using var unit = await Fixture.BeginUnitAsync(host, AbortToken);

        var fenceOlder = async () => await unit.Unit.Idempotency.FenceAsync(older, AbortToken);
        (await fenceOlder.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Stale);

        var fenceNewer = async () => await unit.Unit.Idempotency.FenceAsync(newer, AbortToken);
        (await fenceNewer.Should().ThrowAsync<StaleAdmissionException>())
            .Which.Reason.Should()
            .Be(IdempotentLeaseStatus.Released);
    }

    [Fact]
    public override Task should_refuse_a_fence_in_a_long_enlisted_unit_once_the_lease_expired()
    {
        return base.should_refuse_a_fence_in_a_long_enlisted_unit_once_the_lease_expired();
    }

    [Fact]
    public override Task should_refuse_a_store_write_whose_lease_expired_as_a_stale_admission()
    {
        return base.should_refuse_a_store_write_whose_lease_expired_as_a_stale_admission();
    }

    [Fact]
    public override Task should_make_an_admission_wait_for_an_enlisted_fence_and_then_replay()
    {
        return base.should_make_an_admission_wait_for_an_enlisted_fence_and_then_replay();
    }

    [Fact]
    public override Task should_not_deadlock_admissions_racing_an_enlisted_fence_then_complete()
    {
        return base.should_not_deadlock_admissions_racing_an_enlisted_fence_then_complete();
    }

    [Fact]
    public override Task should_purge_only_records_past_retention_whose_lease_is_not_live()
    {
        return base.should_purge_only_records_past_retention_whose_lease_is_not_live();
    }

    [Fact]
    public override Task should_keep_a_live_attempt_record_past_retention_until_its_lease_expires()
    {
        return base.should_keep_a_live_attempt_record_past_retention_until_its_lease_expires();
    }

    [Fact]
    public override Task should_draw_a_higher_generation_after_the_record_was_purged()
    {
        return base.should_draw_a_higher_generation_after_the_record_was_purged();
    }

    [Fact]
    public override Task should_purge_records_from_the_retention_service()
    {
        return base.should_purge_records_from_the_retention_service();
    }

    [Fact]
    public override Task should_hand_a_takeover_the_last_recovery_point_the_crashed_attempt_committed()
    {
        return base.should_hand_a_takeover_the_last_recovery_point_the_crashed_attempt_committed();
    }

    [Fact]
    public override Task should_refuse_a_recovery_point_from_an_attempt_that_lost_the_key_and_write_nothing()
    {
        return base.should_refuse_a_recovery_point_from_an_attempt_that_lost_the_key_and_write_nothing();
    }

    [Fact]
    public override Task should_not_expose_a_recovery_point_whose_unit_rolled_back()
    {
        return base.should_not_expose_a_recovery_point_whose_unit_rolled_back();
    }

    [Fact]
    public override Task should_clear_the_recovery_point_when_the_operation_completes()
    {
        return base.should_clear_the_recovery_point_when_the_operation_completes();
    }

    [Fact]
    public override Task should_commit_and_roll_back_enlisted_tag_and_result_replacement_atomically()
    {
        return base.should_commit_and_roll_back_enlisted_tag_and_result_replacement_atomically();
    }
}
