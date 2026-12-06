// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlFencingFixture>]
public sealed class PostgreSqlLeasesConformanceTests(PostgreSqlFencingFixture fixture)
    : LeasesConformanceTests<PostgreSqlFencingFixture>(fixture)
{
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
    public override Task should_skip_a_lease_another_unit_claimed_when_claiming_inside_a_unit()
    {
        return base.should_skip_a_lease_another_unit_claimed_when_claiming_inside_a_unit();
    }

    [Fact]
    public override Task should_read_the_status_without_waiting_on_an_uncommitted_write_to_the_lease()
    {
        return base.should_read_the_status_without_waiting_on_an_uncommitted_write_to_the_lease();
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
