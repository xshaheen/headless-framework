// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>Proves the array compares by its items, which is what keeps a step of the pipeline cached.</summary>
public sealed class EquatableArrayTests : TestBase
{
    [Fact]
    public void should_be_equal_when_the_items_are()
    {
        // given
        var array = new EquatableArray<string>(["a", "b"]);
        var same = new List<string> { "a", "b" }.ToEquatableArray();

        // then
        (array == same).Should().BeTrue();
        (array != same).Should().BeFalse();
        array.Equals((object)same).Should().BeTrue();
        array.GetHashCode().Should().Be(same.GetHashCode());
    }

    [Theory]
    [InlineData("a")]
    [InlineData("a", "c")]
    [InlineData("b", "a")]
    public void should_differ_when_the_items_do(params string[] items)
    {
        // given
        var array = new EquatableArray<string>(["a", "b"]);

        // then
        (array == new EquatableArray<string>(items)).Should().BeFalse();
    }

    [Fact]
    public void should_differ_from_null_when_empty()
    {
        // given
        var empty = EquatableArray<string>.Empty;
        EquatableArray<string>? none = null;

        // then
        (empty == none).Should().BeFalse();
        (none == empty).Should().BeFalse();
        (none == null).Should().BeTrue();
        empty.Equals((object)"a").Should().BeFalse();
    }
}
