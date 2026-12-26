// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Settings;
using Headless.Testing.Tests;

namespace Tests.Models;

public sealed class SettingTests : TestBase
{
    [Fact]
    public void should_keep_its_name_exactly_and_print_it()
    {
        // when
        var key = Setting.FromRuntimeName<int>(" Orders.Édit ");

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
        var act = () => Setting.FromRuntimeName<int>(name!);

        // then
        act.Should().Throw<ArgumentException>().WithParameterName(nameof(name));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void should_refuse_a_level_that_is_not_one(int scope)
    {
        // when
        var act = () => Setting.FromRuntimeName<int>("Orders.Limit", (SettingScope)scope);

        // then
        act.Should().Throw<InvalidEnumArgumentException>();
    }

    [Fact]
    public void should_allow_every_level_when_a_run_time_name_states_none()
    {
        Setting.FromRuntimeName<int>("Orders.Limit").Scope.Should().Be(SettingScope.User);
    }
}
