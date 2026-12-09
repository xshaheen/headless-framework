// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

// Every scenario applies: a resource-less unit plays the transaction, holding each record's lock until it ends.
[Collection<InMemoryIdempotencyConformanceFixture>]
public sealed class InMemoryIdempotencyConformanceTests(InMemoryIdempotencyConformanceFixture fixture)
    : DurableIdempotencyConformanceTests<InMemoryIdempotencyConformanceFixture>(fixture)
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
