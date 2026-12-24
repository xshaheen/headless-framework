// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Tests;

public sealed class IsNotNullOrDefaultTests
{
    [Fact]
    public void is_not_null_or_default_with_valid_values_returns_unwrapped_value()
    {
        int? intValue = 42;
        Guid? guidValue = Guid.NewGuid();
        DateTime? dateTimeValue = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Argument.IsNotNullOrDefault(intValue).Should().Be(42);
        Argument.IsNotNullOrDefault(guidValue).Should().Be(guidValue.Value);
        Argument.IsNotNullOrDefault(dateTimeValue).Should().Be(dateTimeValue.Value);
    }

    [Fact]
    public void is_not_null_or_default_with_null_throws()
    {
        int? argument = null;
        const string customMessage = "Error argument is null";

        ((Action)(() => Argument.IsNotNullOrDefault(argument)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithMessage($"Required argument \"{nameof(argument)}\" was null. (Parameter '{nameof(argument)}')");

        ((Action)(() => Argument.IsNotNullOrDefault(argument, customMessage)))
            .Should()
            .ThrowExactly<ArgumentNullException>()
            .WithMessage($"{customMessage} (Parameter '{nameof(argument)}')");
    }

    [Fact]
    public void is_not_null_or_default_with_default_values_throws()
    {
        int? argument = 0;
        const string customMessage = "Error argument is default";

        ((Action)(() => Argument.IsNotNullOrDefault(argument)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage(
                "The argument \"argument\" can NOT be the default value of <System.Int32>. (Parameter 'argument')"
            );

        ((Action)(() => Argument.IsNotNullOrDefault(argument, customMessage)))
            .Should()
            .ThrowExactly<ArgumentException>()
            .WithMessage($"{customMessage} (Parameter 'argument')");

        Guid? emptyGuid = Guid.Empty;
        DateTime? defaultDateTime = default(DateTime);

        ((Action)(() => Argument.IsNotNullOrDefault(emptyGuid))).Should().ThrowExactly<ArgumentException>();
        ((Action)(() => Argument.IsNotNullOrDefault(defaultDateTime))).Should().ThrowExactly<ArgumentException>();
    }
}
