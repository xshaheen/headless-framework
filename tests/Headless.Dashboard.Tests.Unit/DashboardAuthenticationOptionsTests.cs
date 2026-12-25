// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Testing.Tests;

namespace Tests;

public sealed class DashboardAuthenticationOptionsTests : TestBase
{
    [Fact]
    public void has_no_default_mode_and_counts_as_enabled_until_one_is_set()
    {
        var config = new DashboardAuthenticationOptions();

        config.Mode.Should().BeNull();
        config.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void is_enabled_when_mode_is_not_anonymous()
    {
        var config = new DashboardAuthenticationOptions { Mode = DashboardAuthenticationMode.Basic };
        config.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void is_not_enabled_when_mode_is_anonymous()
    {
        var config = new DashboardAuthenticationOptions { Mode = DashboardAuthenticationMode.Anonymous };
        config.IsEnabled.Should().BeFalse();
    }
}
