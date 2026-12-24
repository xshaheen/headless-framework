// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteIdempotencyFixture>]
public sealed class SqliteIdempotencyConformanceTests(SqliteIdempotencyFixture fixture)
    : DurableIdempotencyConformanceTests<SqliteIdempotencyFixture>(fixture)
{
    [Fact]
    public override Task should_peek_without_waiting_on_an_uncommitted_write_to_the_record()
    {
        return base.should_peek_without_waiting_on_an_uncommitted_write_to_the_record();
    }

    [Fact]
    public override Task should_inspect_without_waiting_on_an_uncommitted_write_to_the_record()
    {
        return base.should_inspect_without_waiting_on_an_uncommitted_write_to_the_record();
    }
}
