// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Features;
using Headless.Testing.Tests;

namespace Tests.Models;

public sealed class FeatureTests : TestBase
{
    [Fact]
    public void should_keep_its_name_exactly_and_print_it()
    {
        // when
        var key = Feature.FromRuntimeName<int>(" Orders.Édit ");

        // then
        key.Name.Should().Be(" Orders.Édit ");
        key.ToString().Should().Be(" Orders.Édit ");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void should_refuse_a_missing_name(string? name)
    {
        // when
        var act = () => Feature.FromRuntimeName<int>(name!);

        // then
        act.Should().Throw<ArgumentException>().WithParameterName(nameof(name));
    }
}
