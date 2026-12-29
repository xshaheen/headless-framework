// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Testing.Tests;

namespace Tests;

public sealed class CurrentNodeIdentityTests : TestBase
{
    [Fact]
    public void should_return_fixed_name_from_string_constructor()
    {
        var named = new CurrentNodeIdentity("node-a");
        var unnamed = new CurrentNodeIdentity((string?)null);

        named.Name.Should().Be("node-a");
        unnamed.Name.Should().BeNull();
    }

    [Fact]
    public void should_retain_last_non_null_name_when_provider_returns_null()
    {
        string? current = null;
        var identity = new CurrentNodeIdentity(() => current);

        identity.Name.Should().BeNull();

        current = "node-1";
        identity.Name.Should().Be("node-1");

        // Membership lapse: provider returns null, so the last observed node name stays.
        current = null;
        identity.Name.Should().Be("node-1");

        current = "node-2";
        identity.Name.Should().Be("node-2");
    }

    [Fact]
    public void should_throw_when_name_provider_is_null()
    {
        var act = () => new CurrentNodeIdentity((Func<string?>)null!);

        act.Should().Throw<ArgumentNullException>();
    }
}
