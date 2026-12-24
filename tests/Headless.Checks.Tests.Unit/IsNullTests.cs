// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IsNullTests
{
    [Fact]
    public void is_null_returns_null_for_null_reference_and_nullable_struct()
    {
        ICollection<int>? collection = null;
        const string? str = null;
        int? value = null;

        Argument.IsNull(collection).Should().BeNull();
        Argument.IsNull(str).Should().BeNull();
        Argument.IsNull(value).Should().BeNull();
    }

    [Fact]
    public void is_null_throws_when_reference_or_nullable_struct_is_not_null()
    {
        var collection = new List<int> { 1, 2, 3, 4 };
        const string collectionMessage = $"Error {nameof(collection)} is not null";

        ((Action)(() => Argument.IsNull(collection)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithMessage("The argument \"collection\" must be null. (Parameter 'collection')");

        ((Action)(() => Argument.IsNull(collection, collectionMessage)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithMessage($"{collectionMessage} (Parameter 'collection')");

        int? value = 5;
        const string valueMessage = "value must be null";

        ((Action)(() => Argument.IsNull(value)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithMessage("The argument \"value\" must be null. (Parameter 'value')");

        ((Action)(() => Argument.IsNull(value, valueMessage)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithMessage($"{valueMessage} (Parameter 'value')");
    }
}
