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

    [Flags]
    private enum Access
    {
        Read = 1,
        Write = 2,
        ReadWrite = Read | Write,
        Execute = 4,
    }

    [Flags]
    private enum SignedFlags
    {
        Low = 1,
        High = int.MinValue,
    }

    [Flags]
    private enum SignedByteFlags : sbyte
    {
        Low = 1,
        High = sbyte.MinValue,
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
        Argument.IsInEnum(Permissions.Read | Permissions.Write | Permissions.Execute).Should().Be((Permissions)7);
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

    [Fact]
    public void should_throw_when_is_in_enum_int_does_not_fit_the_underlying_type()
    {
        // 257 truncated to a byte is 1, a defined member, so the check must not reinterpret the int.
        ((Action)(() => Argument.IsInEnum<ByteFlags>(257))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_not_combine_members_when_is_in_enum_int_checks_an_enum_without_flags()
    {
        // 3 is Value1 | Value2, which only a [Flags] enum may combine.
        ((Action)(() => Argument.IsInEnum<SampleEnum>(3))).Should().ThrowExactly<InvalidEnumArgumentException>();
    }

    [Fact]
    public void should_throw_when_is_in_enum_zero_is_not_a_flags_member()
    {
        ((Action)(() => Argument.IsInEnum((Access)0))).Should().ThrowExactly<InvalidEnumArgumentException>();
        ((Action)(() => Argument.IsInEnum<Access>(0))).Should().ThrowExactly<InvalidEnumArgumentException>();
    }

    [Fact]
    public void should_accept_flags_combination_when_a_member_overlaps_others()
    {
        const Access combined = Access.Read | Access.Execute;

        Argument.IsInEnum(combined).Should().Be(combined);
        Argument.IsInEnum<Access>((int)combined).Should().Be((int)combined);
    }

    [Fact]
    public void should_accept_flags_combination_when_a_member_is_negative()
    {
        const SignedFlags combined = SignedFlags.Low | SignedFlags.High;
        const SignedByteFlags combinedByte = SignedByteFlags.Low | SignedByteFlags.High;

        Argument.IsInEnum(combined).Should().Be(combined);
        Argument.IsInEnum<SignedFlags>((int)combined).Should().Be((int)combined);
        Argument.IsInEnum(combinedByte).Should().Be(combinedByte);
    }
}
