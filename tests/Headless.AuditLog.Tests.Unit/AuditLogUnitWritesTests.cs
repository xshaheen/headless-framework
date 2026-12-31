// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

public sealed class AuditLogUnitWritesTests : TestBase
{
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void should_end_replay_only_of_a_unit_someone_else_commits(bool isOwned, int expectedCalls)
    {
        // given
        var resource = Substitute.For<IUnitOfWorkResource>();
        resource.IsOwned.Returns(isOwned);
        var unit = Substitute.For<IUnitOfWork>();
        unit.Resource.Returns(resource);

        // when
        AuditLogUnitWrites.PreventReplayWhenObserved(unit);

        // then
        unit.Received(expectedCalls).PreventRetry(Arg.Is<string>(reason => reason.Contains("audit log write")));
    }
}
