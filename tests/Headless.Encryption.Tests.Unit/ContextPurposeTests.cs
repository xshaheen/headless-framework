// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Encryption;
using Headless.Testing.Tests;

namespace Tests;

public sealed class ContextPurposeTests : TestBase
{
    // The lenient UTF-8 encoder rewrote each lone surrogate to U+FFFD, so these two purposes selected one subkey
    // and a value encrypted under one decrypted under the other.
    public static TheoryData<string> LoneSurrogatePurposes => ["a\uD800", "a\uDC00", "\uDBFFa", "a\uDC00\uD800"];

    [Theory]
    [MemberData(nameof(LoneSurrogatePurposes))]
    public void field_context_should_refuse_a_purpose_with_a_lone_surrogate(string purpose)
    {
        // when
        var act = () => new FieldContext(purpose);

        // then
        act.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(purpose));
    }

    [Theory]
    [MemberData(nameof(LoneSurrogatePurposes))]
    public void blind_index_context_should_refuse_a_purpose_with_a_lone_surrogate(string purpose)
    {
        // when
        var act = () => new BlindIndexContext(purpose);

        // then
        act.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(purpose));
    }

    [Fact]
    public void contexts_should_accept_a_purpose_with_a_surrogate_pair()
    {
        // given
        const string purpose = "Beneficiary.\uD83D\uDE00";

        // when
        var field = FieldContext.Host(purpose);
        var index = BlindIndexContext.Host(purpose);

        // then
        field.Purpose.Should().Be(purpose);
        index.Purpose.Should().Be(purpose);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void contexts_should_still_refuse_a_blank_purpose(string purpose)
    {
        // when
        var field = () => new FieldContext(purpose);
        var index = () => new BlindIndexContext(purpose);

        // then
        field.Should().Throw<ArgumentException>().WithParameterName(nameof(purpose));
        index.Should().Throw<ArgumentException>().WithParameterName(nameof(purpose));
    }
}
