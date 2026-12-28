// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Primitives;

namespace Tests.Primitives;

public sealed class ExtraPropertiesTests
{
    private enum Color
    {
        Red,
        Green,
        Blue,
    }

    private enum SignedState
    {
        Failed = -1,
        Ok = 0,
    }

    private enum OverlappingNames
    {
        Open = 0,

        [System.Text.Json.Serialization.JsonStringEnumMemberName("OPEN")]
        Reopened = 1,
    }

    [Flags]
    private enum OverlappingFlags
    {
        None = 0,
        Read = 1,

        [System.Text.Json.Serialization.JsonStringEnumMemberName("READ")]
        ReadAll = 2,
        Write = 4,
    }

    [Fact]
    public void should_parse_string_value_when_to_enum()
    {
        // given
        var props = new ExtraProperties { ["color"] = "Green" };

        // when
        var result = props.ToEnum<Color>("color");

        // then
        result.Should().Be(Color.Green);
    }

    [Fact]
    public void should_parse_string_value_case_insensitively_when_to_enum()
    {
        // given
        var props = new ExtraProperties { ["color"] = "blue" };

        // when
        var result = props.ToEnum<Color>("color");

        // then
        result.Should().Be(Color.Blue);
    }

    [Theory]
    [InlineData("inProgress", StoredState.InProgress)]
    [InlineData("in_progress", StoredState.InProgress)]
    [InlineData("IN-PROGRESS", StoredState.InProgress)]
    [InlineData("on hold!", StoredState.Paused)]
    public void should_read_an_enum_whatever_naming_stored_it(string stored, StoredState expected)
    {
        var props = new ExtraProperties { ["state"] = stored };

        props.ToEnum<StoredState>("state").Should().Be(expected);
    }

    [Fact]
    public void should_read_a_flags_list_whatever_naming_stored_it()
    {
        var props = new ExtraProperties { ["access"] = "can_read, can_write" };

        props.ToEnum<StoredAccess>("access").Should().Be(StoredAccess.CanRead | StoredAccess.CanWrite);
    }

    [Theory]
    [InlineData("bogus")]
    // Same_Name and SameName are both spelled this way without separators.
    [InlineData("same-name")]
    public void should_throw_for_a_text_that_names_no_single_member(string stored)
    {
        var props = new ExtraProperties { ["state"] = stored };

        var read = () => props.ToEnum<StoredState>("state");

        read.Should().Throw<ArgumentException>();
    }

    public enum StoredState
    {
        Draft = 0,
        InProgress = 1,

        [System.Text.Json.Serialization.JsonStringEnumMemberName("on hold!")]
        Paused = 2,
        SameName = 3,
        Same_Name = 4,
    }

    [Flags]
    public enum StoredAccess
    {
        None = 0,
        CanRead = 1,
        CanWrite = 2,
    }

    [Fact]
    public void should_return_existing_enum_value_when_to_enum()
    {
        // given
        var props = new ExtraProperties { ["color"] = Color.Red };

        // when
        var result = props.ToEnum<Color>("color");

        // then
        result.Should().Be(Color.Red);
    }

    [Fact]
    public void should_return_same_value_on_repeated_reads_without_mutating_the_bag_when_to_enum()
    {
        // given
        var props = new ExtraProperties { ["color"] = "Green" };

        // when - each read parses fresh; ToEnum is a pure read accessor and must not write the parsed enum back
        var first = props.ToEnum<Color>("color");
        var second = props.ToEnum<Color>("color");

        // then
        first.Should().Be(Color.Green);
        second.Should().Be(Color.Green);
        props["color"].Should().Be("Green"); // unchanged (no write-back into the dictionary)
        props["color"].Should().BeOfType<string>();
    }

    [Fact]
    public void should_be_true_for_equal_values_when_has_same_items()
    {
        // given
        var a = new ExtraProperties { ["n"] = 1, ["s"] = "x" };
        var b = new ExtraProperties { ["n"] = 1, ["s"] = "x" };

        // then
        a.HasSameItems(b).Should().BeTrue();
    }

    [Fact]
    public void should_distinguish_int_from_its_string_representation_when_has_same_items()
    {
        // given - 1 (int) and "1" (string) share a ToString() but are not equal values
        var a = new ExtraProperties { ["n"] = 1 };
        var b = new ExtraProperties { ["n"] = "1" };

        // then
        a.HasSameItems(b).Should().BeFalse();
    }

    [Fact]
    public void should_return_default_when_to_enum_reads_json_null_element()
    {
        // given - a boxed JsonElement of JsonValueKind.Null stored directly in the bag
        using var document = JsonDocument.Parse("null");
        var props = new ExtraProperties { ["color"] = document.RootElement.Clone() };

        // when
        var result = props.ToEnum<Color>("color");

        // then
        result.Should().Be(default);
    }

    [Fact]
    public void should_parse_negative_numeric_value_under_unicode_minus_culture_when_to_enum()
    {
        // given - sv-SE uses U+2212 (MINUS SIGN) rather than ASCII '-'
        var props = new ExtraProperties { ["state"] = -1 };

        using (CultureHelper.Use("sv-SE", "sv-SE"))
        {
            // when
            var result = props.ToEnum<SignedState>("state");

            // then
            result.Should().Be(SignedState.Failed);
        }
    }

    [Fact]
    public void should_prefer_json_string_enum_member_name_over_case_insensitive_member_name()
    {
        // given
        var props = new ExtraProperties { ["state"] = "OPEN", ["flags"] = "READ, Write" };

        // when / then
        props.ToEnum<OverlappingNames>("state").Should().Be(OverlappingNames.Reopened);
        props.ToEnum<OverlappingFlags>("flags").Should().Be(OverlappingFlags.ReadAll | OverlappingFlags.Write);
    }
}
