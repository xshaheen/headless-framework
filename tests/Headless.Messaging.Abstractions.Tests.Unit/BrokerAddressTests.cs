// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;

namespace Tests;

public sealed class BrokerAddressTests : TestBase
{
    [Fact]
    public void should_throw_argument_null_exception_when_parsing_null_address()
    {
        // when
        var act = () => new BrokerAddress(null!);

        // then
        act.Should().Throw<ArgumentNullException>().WithParameterName("address");
    }

    [Fact]
    public void should_throw_argument_exception_when_initializing_name_with_delimiter()
    {
        // when
        var act = () => new BrokerAddress { Name = "my$broker", Endpoint = "localhost:5672" };

        // then
        act.Should().Throw<ArgumentException>().WithMessage("*'$'*");
    }

    [Fact]
    public void should_normalize_null_properties_when_initialized_via_object_initializer()
    {
        // when
        var address = new BrokerAddress { Name = null!, Endpoint = null! };

        // then
        address.Name.Should().BeEmpty();
        address.Endpoint.Should().BeEmpty();
        address.ToString().Should().Be("$");
    }
}
