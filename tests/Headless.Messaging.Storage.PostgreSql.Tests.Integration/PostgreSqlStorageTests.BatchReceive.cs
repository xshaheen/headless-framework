// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

public partial class PostgreSqlStorageTests
{
    [Fact]
    public override Task should_stamp_bulk_leases_and_renewals_from_the_database_clock() =>
        base.should_stamp_bulk_leases_and_renewals_from_the_database_clock();

    [Fact]
    public override Task should_complete_every_received_row_inside_the_transaction_or_report_the_row_that_moved() =>
        base.should_complete_every_received_row_inside_the_transaction_or_report_the_row_that_moved();

    [Fact]
    public override Task should_probe_a_batch_commit_from_its_completed_rows() =>
        base.should_probe_a_batch_commit_from_its_completed_rows();

    [Fact]
    public override Task should_probe_an_all_failed_batch_commit_from_its_settle_witness() =>
        base.should_probe_an_all_failed_batch_commit_from_its_settle_witness();
}
