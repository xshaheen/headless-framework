// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Primitives;
using NSubstitute;

namespace Tests;

public sealed class CurrentStampActorTests
{
    private static readonly UserId _SignedInUser = new("user-1");
    private static readonly AccountId _SignedInAccount = new("account-1");
    private static readonly UserId _ServiceUser = new("import-service");

    private static CurrentStampActor _Create()
    {
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(_SignedInUser);
        currentUser.AccountId.Returns(_SignedInAccount);

        return new CurrentStampActor(currentUser);
    }

    [Fact]
    public void should_return_the_signed_in_user_ids_when_no_scope_is_open()
    {
        _Create().Actor.Should().Be(new StampActor(_SignedInUser, _SignedInAccount));
    }

    [Fact]
    public void should_report_no_override_outside_every_scope_and_the_scope_actor_inside_one()
    {
        // given
        var sut = _Create();
        sut.Override.Should().BeNull();

        // when
        using var scope = sut.Change(StampActor.None);

        // then
        sut.Override.Should().Be(StampActor.None);
    }

    [Fact]
    public void should_return_none_inside_a_none_scope()
    {
        // given
        var sut = _Create();

        // when
        using var scope = sut.Change(StampActor.None);

        // then
        sut.Actor.Should().Be(StampActor.None);
    }

    [Fact]
    public void should_not_fall_back_to_the_signed_in_account_when_the_override_sets_only_a_user()
    {
        // given
        var sut = _Create();

        // when
        using var scope = sut.Change(new StampActor(_ServiceUser, AccountId: null));

        // then
        sut.Actor.Should().Be(new StampActor(_ServiceUser, AccountId: null));
    }

    [Fact]
    public void should_restore_the_outer_actor_when_a_nested_scope_is_disposed()
    {
        // given
        var sut = _Create();
        using var outer = sut.Change(StampActor.None);

        // when
        using (sut.Change(new StampActor(_ServiceUser, AccountId: null)))
        {
            sut.Actor.UserId.Should().Be(_ServiceUser);
        }

        // then
        sut.Actor.Should().Be(StampActor.None);
    }

    [Fact]
    public void should_return_the_signed_in_user_ids_after_the_scope_is_disposed()
    {
        // given
        var sut = _Create();

        // when
        using (sut.Change(StampActor.None)) { }

        // then
        sut.Actor.Should().Be(new StampActor(_SignedInUser, _SignedInAccount));
    }

    [Fact]
    public void should_share_the_scope_across_instances()
    {
        // given
        var first = _Create();
        var second = _Create();

        // when
        using var scope = first.Change(StampActor.None);

        // then
        second.Actor.Should().Be(StampActor.None);
    }
}
