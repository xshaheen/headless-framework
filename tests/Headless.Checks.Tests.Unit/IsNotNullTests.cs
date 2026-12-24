// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IsNotNullTests
{
    [Fact]
    public void is_not_null_returns_same_instance_when_not_null()
    {
        var collection = new List<int> { 1, 2, 3 };
        var obj = new object();

        Argument.IsNotNull(collection).Should().NotBeNull();
        Argument.IsNotNull("test").Should().Be("test");
        Argument.IsNotNull(obj).Should().BeSameAs(obj);
    }

    [Fact]
    public void is_not_null_throws_when_argument_is_null()
    {
        List<int>? collection = null;
        const string customMessage = $"Error {nameof(collection)} is null";

        ((Action)(() => Argument.IsNotNull(collection)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithMessage($"Required argument \"{nameof(collection)}\" was null. (Parameter '{nameof(collection)}')");

        ((Action)(() => Argument.IsNotNull(collection, customMessage)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithMessage($"{customMessage} (Parameter '{nameof(collection)}')");

        object? myParameter = null;
        ((Action)(() => Argument.IsNotNull(myParameter)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithParameterName("myParameter");
    }
}
