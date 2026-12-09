// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;

namespace Tests;

public sealed class IsInEnumTests
{
    private enum SampleEnum
    {
        Value1 = 1,
        Value2 = 2,
    }

    [Flags]
    private enum Permissions
    {
        None = 0,
        Read = 1,
        Write = 2,
        Execute = 4,
    }

    [Flags]
    private enum ByteFlags : byte
    {
        None = 0,
        A = 1,
        B = 2,
    }

    [Fact]
    public void should_return_argument_when_is_in_enum_valid()
    {
        const SampleEnum validEnumValue = SampleEnum.Value2;
        const int validIntValue = (int)SampleEnum.Value1;
        const Permissions composite = Permissions.Read | Permissions.Write;

        Argument.IsInEnum(validEnumValue).Should().Be(validEnumValue);
        Argument.IsInEnum<SampleEnum>(validIntValue).Should().Be(validIntValue);
        Argument.IsInEnum(composite).Should().Be(composite);
#pragma warning disable RCS1257 // Use enum field explicitly
        Argument.IsInEnum(Permissions.Read | Permissions.Write | Permissions.Execute).Should().Be((Permissions)7);
#pragma warning restore RCS1257
        Argument.IsInEnum<Permissions>(3).Should().Be(3);
        Argument.IsInEnum(ByteFlags.A | ByteFlags.B).Should().Be(ByteFlags.A | ByteFlags.B);
    }

    [Fact]
    public void should_throw_when_is_in_enum_generic_invalid()
    {
        const SampleEnum argument = (SampleEnum)99;
        var customMessage = $"Error {nameof(argument)} = {argument} invalid for <SampleEnum>";

        ((Action)(() => Argument.IsInEnum(argument)))
            .Should()
            .ThrowExactly<InvalidEnumArgumentException>()
            .WithMessage(
                "The argument \"argument\" = 99 is not a valid value for Enum type <SampleEnum>. (Parameter: 'argument')"
            );

        ((Action)(() => Argument.IsInEnum(argument, customMessage)))
            .Should()
            .ThrowExactly<InvalidEnumArgumentException>()
            .WithMessage(customMessage);
    }

    [Fact]
    public void should_throw_when_is_in_enum_int_invalid()
    {
        const int argument = 99;
        var customMessage = $"Error {nameof(argument)} = {argument} invalid for {typeof(SampleEnum)}";

        ((Action)(() => Argument.IsInEnum<SampleEnum>(argument)))
            .Should()
            .ThrowExactly<InvalidEnumArgumentException>()
            .WithMessage(
                "The argument \"argument\" = 99 is not a valid value for Enum type <SampleEnum>. (Parameter: 'argument')"
            );

        ((Action)(() => Argument.IsInEnum<SampleEnum>(argument, customMessage)))
            .Should()
            .ThrowExactly<InvalidEnumArgumentException>()
            .WithMessage(customMessage);
    }

    [Fact]
    public void should_throw_when_is_in_enum_flags_has_undefined_bits()
    {
        ((Action)(() => Argument.IsInEnum((Permissions)8))).Should().ThrowExactly<InvalidEnumArgumentException>();
        ((Action)(() => Argument.IsInEnum<Permissions>(9))).Should().ThrowExactly<InvalidEnumArgumentException>();
        ((Action)(() => Argument.IsInEnum((ByteFlags)4))).Should().ThrowExactly<InvalidEnumArgumentException>();
    }
}
