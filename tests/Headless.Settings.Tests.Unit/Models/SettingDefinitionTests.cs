// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;

namespace Tests.Models;

public sealed class SettingDefinitionTests
{
    [Fact]
    public void should_default_display_name_to_name_and_reject_null_display_name()
    {
        // given
        var definition = new SettingDefinition("App.Theme");

        // when
        var setNull = () => definition.DisplayName = null!;

        // then
        definition.DisplayName.Should().Be("App.Theme");
        setNull.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_empty_or_whitespace_name_and_display_name(string invalid)
    {
        // given
        var definition = new SettingDefinition("App.Theme");

        // when
        var createOptions = () => new SettingDefinitionCreateOptions { Name = invalid };
        var createDefinition = () => new SettingDefinition(invalid);
        var createWithBlankDisplayName = () => new SettingDefinition("App.Theme", displayName: invalid);
        var setDisplayName = () => definition.DisplayName = invalid;

        // then
        createOptions.Should().Throw<ArgumentException>();
        createDefinition.Should().Throw<ArgumentException>();
        createWithBlankDisplayName.Should().Throw<ArgumentException>();
        setDisplayName.Should().Throw<ArgumentException>();
    }
}
