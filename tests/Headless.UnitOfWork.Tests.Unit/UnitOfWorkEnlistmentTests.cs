// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

public sealed class UnitOfWorkEnlistmentTests : TestBase
{
    [Theory]
    [InlineData(UnitOfWorkState.Completed)]
    [InlineData(UnitOfWorkState.Failed)]
    [InlineData(UnitOfWorkState.Completing)]
    public void should_refuse_every_non_active_unit_state(UnitOfWorkState state)
    {
        // given
        var unit = Substitute.For<IUnitOfWork>();
        unit.State.Returns(state);

        // when
        var act = () => UnitOfWorkEnlistment.RequireActive(unit, "enlisted write");

        // then
        act.Should().ThrowExactly<InvalidOperationException>().WithMessage($"*{state}*enlisted write*");
    }

    [Fact]
    public void should_refuse_active_unit_whose_relational_transaction_already_completed()
    {
        // given
        var resource = Substitute.For<IRelationalUnitOfWorkResource>();
        resource.IsTransactionCompleted.Returns(true);
        var unit = Substitute.For<IUnitOfWork>();
        unit.State.Returns(UnitOfWorkState.Active);
        unit.Resource.Returns(resource);

        // when
        var act = () => UnitOfWorkEnlistment.RequireActive(unit, "enlisted write");

        // then
        act.Should().ThrowExactly<InvalidOperationException>().WithMessage("*already completed*enlisted write*");
    }

    [Fact]
    public void should_accept_active_unit_without_resource_or_with_live_relational_transaction()
    {
        // given
        var unitWithoutResource = Substitute.For<IUnitOfWork>();
        unitWithoutResource.State.Returns(UnitOfWorkState.Active);
        unitWithoutResource.Resource.Returns((IUnitOfWorkResource?)null);

        var liveResource = Substitute.For<IRelationalUnitOfWorkResource>();
        liveResource.IsTransactionCompleted.Returns(false);
        var unitWithLiveResource = Substitute.For<IUnitOfWork>();
        unitWithLiveResource.State.Returns(UnitOfWorkState.Active);
        unitWithLiveResource.Resource.Returns(liveResource);

        // when
        var actWithoutResource = () => UnitOfWorkEnlistment.RequireActive(unitWithoutResource, "enlisted write");
        var actWithLiveResource = () => UnitOfWorkEnlistment.RequireActive(unitWithLiveResource, "enlisted write");

        // then
        actWithoutResource.Should().NotThrow();
        actWithLiveResource.Should().NotThrow();
    }
}
