// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Redis;
using Headless.Testing.Tests;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisBrokerFailureTests : TestBase
{
    [Fact]
    public void should_count_a_lost_connection_or_a_timeout()
    {
        RedisBrokerFailures
            .IsUnreachable(
                new RedisConnectionException(
                    ConnectionFailureType.UnableToConnect,
                    CommandFlags.None,
                    "down",
                    null,
                    CommandStatus.Unknown
                )
            )
            .Should()
            .BeTrue();
        RedisBrokerFailures
            .IsUnreachable(new RedisTimeoutException(CommandFlags.None, "slow", CommandStatus.Sent))
            .Should()
            .BeTrue();
        RedisBrokerFailures
            .IsUnreachable(new RedisServerException(RedisErrorKind.Loading, CommandFlags.None, "LOADING"))
            .Should()
            .BeTrue();
    }

    [Fact]
    public void should_not_count_an_error_the_server_answered_with()
    {
        RedisBrokerFailures
            .IsUnreachable(new RedisServerException(RedisErrorKind.WrongType, CommandFlags.None, "WRONGTYPE"))
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(RedisErrorKind.NoPermission)]
    [InlineData(RedisErrorKind.NoAuth)]
    [InlineData(RedisErrorKind.WrongPass)]
    public void should_end_a_publish_the_user_may_not_perform_for_good(RedisErrorKind kind)
    {
        var result = RedisBrokerFailures.SendFailed(new RedisServerException(kind, CommandFlags.None, "NOPERM"));

        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
    }

    [Theory]
    [InlineData(RedisErrorKind.WrongType)]
    [InlineData(RedisErrorKind.OutOfMemory)]
    [InlineData(RedisErrorKind.Loading)]
    public void should_keep_retrying_any_other_server_error(RedisErrorKind kind)
    {
        var result = RedisBrokerFailures.SendFailed(new RedisServerException(kind, CommandFlags.None, "ERR"));

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeFalse();
    }
}
