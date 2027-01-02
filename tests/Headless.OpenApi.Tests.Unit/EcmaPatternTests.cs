// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.OpenApi;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>Proves that a published pattern uses only anchors JavaScript can compile.</summary>
public sealed class EcmaPatternTests : TestBase
{
    [Theory]
    [InlineData(@"\A[a-z]+\z", "^[a-z]+$")]
    [InlineData(@"\A[0-9]+\Z", @"^[0-9]+(?=\n?$)")]
    [InlineData("^[a-z]+$", "^[a-z]+$")]
    [InlineData(@"^\d+\.\d$", @"^\d+\.\d$")]
    [InlineData(@"^C:\\A\\z$", @"^C:\\A\\z$")]
    public void should_replace_only_the_anchors_javascript_lacks(string expression, string pattern)
    {
        EcmaPattern.Of(expression).Should().Be(pattern);
    }
}
