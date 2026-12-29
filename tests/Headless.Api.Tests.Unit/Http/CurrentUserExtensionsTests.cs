// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Http;

public sealed class CurrentUserExtensionsTests : TestBase
{
    [Fact]
    public void should_throw_unauthenticated_with_g_unauthenticated_when_account_id_is_missing()
    {
        var user = Substitute.For<ICurrentUser>();
        user.AccountId.Returns((AccountId?)null);

        var act = () => user.GetRequiredAccountId();

        act.Should().Throw<UnauthenticatedException>().Which.Error.Code.Should().Be(CommonErrorCodes.Unauthenticated);
    }

    [Fact]
    public void should_throw_unauthenticated_with_g_unauthenticated_when_user_id_is_missing()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns((UserId?)null);

        var act = () => user.GetRequiredUserId();

        act.Should().Throw<UnauthenticatedException>().Which.Error.Code.Should().Be(CommonErrorCodes.Unauthenticated);
    }

    [Fact]
    public void should_return_account_and_user_ids_when_present()
    {
        var user = Substitute.For<ICurrentUser>();
        user.AccountId.Returns(new AccountId("acc-1"));
        user.UserId.Returns(new UserId("usr-1"));

        user.GetRequiredAccountId().Should().Be(new AccountId("acc-1"));
        user.GetRequiredUserId().Should().Be(new UserId("usr-1"));
    }
}
