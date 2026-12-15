// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteSequencesFixture>]
public sealed class SqliteSequencesConformanceTests(SqliteSequencesFixture fixture)
    : SequencesConformanceTests<SqliteSequencesFixture>(fixture)
{
    // Not supported by this provider: Microsoft.Data.Sqlite waits for another connection's write lock synchronously,
    // on the calling thread, and its commands have no in-flight cancel, so a token cannot end a gap-free call waiting
    // on another unit. The unit's own begin already takes the write lock, so the second unit never reaches the call.
#pragma warning disable xUnit1004 // The skip records a scenario this provider does not support, as the conformance suites require.
    [Fact(Skip = "Microsoft.Data.Sqlite cannot cancel a call waiting on another connection's write lock")] // skip: sqlite-synchronous-lock-wait
    public override Task should_throw_operation_canceled_when_a_gap_free_call_waiting_on_a_row_lock_is_cancelled() =>
        base.should_throw_operation_canceled_when_a_gap_free_call_waiting_on_a_row_lock_is_cancelled();
#pragma warning restore xUnit1004
}
