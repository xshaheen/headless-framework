// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Pins which host environments <see cref="RequireEnvironmentAttribute"/> and <see cref="BlockInEnvironmentAttribute"/>
/// leave an endpoint available in; routing reads the same answer to decide whether it may select the endpoint.
/// </summary>
public sealed class EnvironmentRestrictionAttributesTests : TestBase
{
    [Theory]
    [InlineData("Development", "Development", true)]
    [InlineData("DEVELOPMENT", "development", true)]
    [InlineData("Development", "Production", false)]
    public void should_leave_the_endpoint_available_only_in_the_required_environment(
        string required,
        string current,
        bool expected
    )
    {
        // given
        IEnvironmentRestrictionMetadata restriction = new RequireEnvironmentAttribute(required);

        // when
        var available = restriction.IsAvailableIn(_CreateEnvironment(current));

        // then
        available.Should().Be(expected);
    }

    [Theory]
    [InlineData("Production", "Production", false)]
    [InlineData("PRODUCTION", "production", false)]
    [InlineData("Production", "Development", true)]
    public void should_leave_the_endpoint_available_everywhere_but_the_blocked_environment(
        string blocked,
        string current,
        bool expected
    )
    {
        // given
        IEnvironmentRestrictionMetadata restriction = new BlockInEnvironmentAttribute(blocked);

        // when
        var available = restriction.IsAvailableIn(_CreateEnvironment(current));

        // then
        available.Should().Be(expected);
    }

    [Fact]
    public void should_expose_the_environment_each_attribute_names()
    {
        new RequireEnvironmentAttribute("Development").Environment.Should().Be("Development");
        new BlockInEnvironmentAttribute("Production").Environment.Should().Be("Production");
    }

    private static IHostEnvironment _CreateEnvironment(string environmentName)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(environmentName);
        return environment;
    }
}
