// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Tests.Helpers;

namespace Tests;

public sealed class EqualTests
{
    [Fact]
    public void should_not_throw_when_reference_equality_guards_succeed()
    {
        var obj1 = new InputsTestArgument();
        // ReSharper disable once InlineTemporaryVariable
        var obj2 = obj1;
        var other = new InputsTestArgument();

        Argument.IsReferenceEqualTo(obj1, obj2);
        Argument.IsReferenceNotEqualTo(obj1, other);
    }

    [Fact]
    public void should_throw_when_is_reference_equal_to_instances_are_not_equal()
    {
        var obj1 = new InputsTestArgument();
        var obj2 = new InputsTestArgument();
        const string customMessage = $"Error {nameof(obj1)} not the same {nameof(obj2)}.";

        ((Action)(() => Argument.IsReferenceEqualTo(obj1, obj2)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"obj1\" must be the same instance as \"obj2\". (Parameter 'obj1')");

        ((Action)(() => Argument.IsReferenceEqualTo(obj1, obj2, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'obj1')");
    }

    [Fact]
    public void should_throw_when_is_reference_not_equal_to_instances_are_equal()
    {
        var obj1 = new InputsTestArgument();
        // ReSharper disable once InlineTemporaryVariable
        var obj2 = obj1;
        const string customMessage = $"Error {nameof(obj1)} is the same {nameof(obj2)}.";

        ((Action)(() => Argument.IsReferenceNotEqualTo(obj1, obj2)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage("The argument \"obj1\" must not be the same instance as \"obj2\". (Parameter 'obj1')");

        ((Action)(() => Argument.IsReferenceNotEqualTo(obj1, obj2, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'obj1')");
    }
}
