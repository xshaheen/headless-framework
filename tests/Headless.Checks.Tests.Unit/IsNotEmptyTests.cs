// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IsNotEmptyTests
{
    [Fact]
    public void is_not_empty_returns_valid_values()
    {
        var collection = new List<int> { 1, 2, 3 };
        var id = Guid.NewGuid();
        Guid? nullId = null;

        Argument.IsNotEmpty(collection).Should().NotBeEmpty();
        Argument.IsNotEmpty("test").Should().Be("test");
        Argument.IsNotEmpty(id).Should().Be(id);
        Argument.IsNotEmpty(nullId).Should().BeNull();
        Argument.IsNotEmpty((Guid?)id).Should().Be(id);
    }

    [Fact]
    public void is_not_empty_empty_collection_throws_argument_exception()
    {
        var collection = new List<int>();
        const string customMessage = $"Error {nameof(collection)} not contains elements.";

        ((Action)(() => Argument.IsNotEmpty(collection)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("Required argument \"collection\" was empty. (Parameter 'collection')");

        ((Action)(() => Argument.IsNotEmpty(collection, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'collection')");
    }

    [Fact]
    public void is_not_empty_empty_guid_throws_argument_exception()
    {
        var id = Guid.Empty;

        ((Action)(() => Argument.IsNotEmpty(id)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("Required argument \"id\" was an empty GUID. (Parameter 'id')");

        ((Action)(() => Argument.IsNotEmpty((Guid?)Guid.Empty))).Should().ThrowExactly<ArgumentException>();
    }
}
