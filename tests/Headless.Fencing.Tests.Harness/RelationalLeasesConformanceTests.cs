// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>
/// Conformance base for relational lease providers that share database-clock listing, caller-connection reads,
/// foreign-database refusals, and observed-unit retry marking. Concurrent enlisted claim skipping (omitted on SQLite)
/// and non-blocking status reads under an uncommitted write (omitted on non-RCSI SQL Server) remain opt-in per leaf.
/// </summary>
public abstract class RelationalLeasesConformanceTests<TFixture>(TFixture fixture)
    : LeasesConformanceTests<TFixture>(fixture)
    where TFixture : ILeasesFixture
{
    [Fact]
    public virtual async Task should_not_cache_an_uncommitted_higher_generation_as_superseded_after_rollback()
    {
        SkipUnlessEnlistedGrant();

        var (kind, resource) = (CreateKind(), CreateResource());
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var first = (await host.Leases.GrantAsync(kind, resource, LongDuration, AbortToken)).Lease!;

        await using (var unit = await Fixture.BeginUnitAsync(host, AbortToken))
        {
            var relational = (IRelationalUnitOfWorkResource)unit.Unit.Resource!;
            (await unit.Unit.Leases.ReleaseAsync(first, AbortToken)).Should().Be(LeaseSettlementStatus.Released);
            var second = (await unit.Unit.Leases.GrantAsync(kind, resource, LongDuration, AbortToken)).Lease!;
            second.Generation.Should().BeGreaterThan(first.Generation);

            // Reading status on the unit's own transaction sees the uncommitted replacement as Stale.
            (await host.Leases.GetStatusAsync(first, relational.Connection, relational.Transaction, AbortToken))
                .Should()
                .Be(LeaseFenceStatus.Stale);

            await unit.Unit.RollbackAsync();
        }

        // After rollback, the first lease is still current; the process-wide superseded cache must not poison it.
        (await host.Leases.GetStatusAsync(first, AbortToken)).Should().Be(LeaseFenceStatus.Current);
        await using var connection = Fixture.CreateConnection();
        (await host.Leases.GetStatusAsync(first, connection, cancellationToken: AbortToken))
            .Should()
            .Be(LeaseFenceStatus.Current);
    }

    [Fact]
    public override Task should_mark_only_an_observed_unit_non_retryable_and_only_for_writes()
    {
        return base.should_mark_only_an_observed_unit_non_retryable_and_only_for_writes();
    }

    [Fact]
    public override Task should_refuse_a_unit_on_another_database_before_any_statement()
    {
        return base.should_refuse_a_unit_on_another_database_before_any_statement();
    }

    [Fact]
    public override Task should_read_the_status_on_the_callers_connection_and_hand_it_back_as_passed()
    {
        return base.should_read_the_status_on_the_callers_connection_and_hand_it_back_as_passed();
    }

    [Fact]
    public override Task should_read_the_status_inside_the_callers_transaction_and_refuse_a_foreign_one()
    {
        return base.should_read_the_status_inside_the_callers_transaction_and_refuse_a_foreign_one();
    }

    [Fact]
    public override Task should_refuse_a_callers_connection_to_another_database_before_any_statement()
    {
        return base.should_refuse_a_callers_connection_to_another_database_before_any_statement();
    }

    [Fact]
    public override Task should_read_the_current_attempt_on_the_callers_connection_and_hand_it_back_as_passed()
    {
        return base.should_read_the_current_attempt_on_the_callers_connection_and_hand_it_back_as_passed();
    }

    [Fact]
    public override Task should_judge_listed_expiry_by_the_database_clock_whatever_the_application_clock()
    {
        return base.should_judge_listed_expiry_by_the_database_clock_whatever_the_application_clock();
    }
}
