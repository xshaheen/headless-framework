// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class MustUseAttributeTests
{
    [Fact]
    public void should_leave_guidance_null_when_omitted_or_blank()
    {
        new MustUseAttribute().Guidance.Should().BeNull();
        new MustUseAttribute(guidance: null).Guidance.Should().BeNull();
        new MustUseAttribute("   ").Guidance.Should().BeNull();
    }

    [Fact]
    public void should_store_guidance_when_provided()
    {
        var attribute = new MustUseAttribute("check Success or FailureError");

        attribute.Guidance.Should().Be("check Success or FailureError");
    }
}
