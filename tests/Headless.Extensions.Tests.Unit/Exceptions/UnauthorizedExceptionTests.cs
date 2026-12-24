// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;

namespace Tests.Exceptions;

public sealed class UnauthorizedExceptionTests
{
    [Fact]
    public void should_default_to_the_unauthorized_code_for_message_constructor()
    {
        // when
        var exception = new UnauthorizedException("Session expired");

        // then
        exception.Error!.Code.Should().Be("g:unauthorized");
        exception.Error.Description.Should().Be("Session expired");
        exception.Message.Should().Be("Unauthorized: Session expired");
    }
}
