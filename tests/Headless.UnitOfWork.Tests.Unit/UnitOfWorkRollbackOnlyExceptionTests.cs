// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

public sealed class UnitOfWorkRollbackOnlyExceptionTests : TestBase
{
    [Fact]
    public void should_carry_the_wait_of_the_error_when_it_has_one()
    {
        var wait = TimeSpan.FromSeconds(90);

        new UnitOfWorkRollbackOnlyException(Error.RateLimited(wait)).RetryAfter.Should().Be(wait);
        new UnitOfWorkRollbackOnlyException(Error.Unavailable() with { RetryAfter = wait })
            .RetryAfter.Should()
            .Be(wait);
    }

    [Fact]
    public void should_carry_no_wait_when_the_error_has_none()
    {
        new UnitOfWorkRollbackOnlyException(Error.Unavailable()).RetryAfter.Should().BeNull();
        new UnitOfWorkRollbackOnlyException(Error.NotFound("orders:not_found", "No such order."))
            .RetryAfter.Should()
            .BeNull();
    }
}
