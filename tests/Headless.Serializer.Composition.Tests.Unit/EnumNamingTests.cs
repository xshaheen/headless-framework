// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class EnumNamingTests
{
    private static readonly EnumNaming _SnakeCase = new(JsonNamingPolicy.SnakeCaseLower);

    [Fact]
    public void should_spell_and_read_a_value_by_the_policy()
    {
        _SnakeCase.GetName(WorkState.InProgress).Should().Be("in_progress");
        _SnakeCase.TryParse<WorkState>("in_progress", out var value).Should().BeTrue();
        value.Should().Be(WorkState.InProgress);
    }

    // The parity below is the contract: a parameter bound through the naming accepts the text a JSON body accepts.
    [Theory]
    [InlineData("in_progress")]
    [InlineData("IN_PROGRESS")]
    [InlineData(" in_progress ")]
    [InlineData("on-hold")]
    [InlineData("on_hold")]
    [InlineData("InProgress")]
    [InlineData("inprogress")]
    [InlineData("bogus")]
    [InlineData("1")]
    [InlineData("-1")]
    [InlineData("")]
    [InlineData(" ")]
    public void should_accept_the_text_a_json_body_accepts(string text)
    {
        _ShouldReadAsJson<WorkState>(text);
    }

    [Theory]
    [InlineData("can_read")]
    [InlineData("can_read, can_write")]
    [InlineData("can_read,can_write")]
    [InlineData("CAN_READ,can_write")]
    [InlineData("can_read,2")]
    [InlineData("can_read,")]
    [InlineData("can_read,,")]
    [InlineData(",can_read")]
    [InlineData(",")]
    [InlineData("can_read,bogus")]
    [InlineData("CanRead")]
    public void should_accept_the_flags_text_a_json_body_accepts(string text)
    {
        _ShouldReadAsJson<WorkAccess>(text);
    }

    [Theory]
    [InlineData(WorkAccess.None)]
    [InlineData(WorkAccess.CanRead)]
    [InlineData(WorkAccess.CanRead | WorkAccess.CanWrite)]
    [InlineData(WorkAccess.CanRead | WorkAccess.CanDelete)]
    [InlineData(WorkAccess.All)]
    public void should_spell_flags_so_a_json_body_reads_the_same_value(WorkAccess value)
    {
        var name = _SnakeCase.GetName(value);

        JsonSerializer.Deserialize<WorkAccess>($"\"{name}\"", _JsonOptions()).Should().Be(value);
        _SnakeCase.TryParse<WorkAccess>(name, out var parsed).Should().BeTrue();
        parsed.Should().Be(value);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(6)]
    [InlineData(5)]
    [InlineData(3)]
    public void should_spell_overlapping_flags_as_a_json_body_does(int bits)
    {
        var value = (OverlappingFlags)bits;

        _SnakeCase.GetName(value).Should().Be(JsonSerializer.Serialize(value, _JsonOptions()).Trim('"'));
    }

    [Fact]
    public void should_spell_a_value_only_overlapping_masks_cover()
    {
        const MaskOnlyFlags value = MaskOnlyFlags.LowPair | MaskOnlyFlags.HighPair;

        var name = _SnakeCase.GetName(value);

        name.Should().NotBeNull();
        name.Split(", ").Should().BeEquivalentTo("low_pair", "high_pair");
        _SnakeCase.TryParse<MaskOnlyFlags>(name, out var read).Should().BeTrue();
        read.Should().Be(value);
        var json = JsonSerializer.Serialize(value, _JsonOptions());
        JsonSerializer.Deserialize<MaskOnlyFlags>(json, _JsonOptions()).Should().Be(value);
        var undeclared = () => _SnakeCase.GetName(value | (MaskOnlyFlags)8);
        undeclared.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_read_a_declared_name_that_contains_a_comma()
    {
        _ShouldReadAsJson<CommaName>("first,class");
        _SnakeCase.TryParse<CommaName>(_SnakeCase.GetName(CommaName.FirstClass), out var value).Should().BeTrue();
        value.Should().Be(CommaName.FirstClass);
    }

    [Fact]
    public void should_refuse_a_list_for_an_enum_without_flags()
    {
        // Enum.TryParse would OR the two members into a third one.
        _SnakeCase.TryParse<WorkState>("in_progress,done", out _).Should().BeFalse();
        var read = () => JsonSerializer.Deserialize<WorkState>("\"in_progress,done\"", _JsonOptions());
        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void should_round_trip_an_enum_key_with_a_negative_value()
    {
        var options = _JsonOptions();
        var text = JsonSerializer.Serialize(
            new Dictionary<SignedState, int> { [SignedState.PreviousDay] = 1 },
            options
        );
        text.Should().Be("""{"previous_day":1}""");
        JsonSerializer
            .Deserialize<Dictionary<SignedState, int>>(text, options)
            .Should()
            .ContainKey(SignedState.PreviousDay);
    }

    private enum SignedState
    {
        Today = 0,
        PreviousDay = -1,
    }

    [Fact]
    public void should_refuse_to_name_a_value_the_enum_does_not_declare()
    {
        var undeclared = () => _SnakeCase.GetName((WorkState)42);
        var undeclaredFlag = () => _SnakeCase.GetName(WorkAccess.CanRead | (WorkAccess)64);

        undeclared.Should().Throw<ArgumentOutOfRangeException>();
        undeclaredFlag.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_name_an_unsigned_value_above_the_signed_range()
    {
        _SnakeCase.GetName(WideValue.TopBit).Should().Be("top_bit");
        _SnakeCase.TryParse<WideValue>("top_bit", out var value).Should().BeTrue();
        value.Should().Be(WideValue.TopBit);
    }

    // An enum this large, or with a value of 64 or more, is looked up another way than a small one.
    [Theory]
    [InlineData("week_day_one")]
    [InlineData("WeekDayTwo")]
    [InlineData("weekdaytwo")]
    [InlineData("WEEK_DAY_ONE")]
    [InlineData("last")]
    [InlineData("final")]
    [InlineData("m5")]
    [InlineData("1000")]
    [InlineData("bogus")]
    public void should_accept_the_text_a_json_body_accepts_for_a_large_enum(string text)
    {
        _ShouldReadAsJson<LargeEnum>(text);
    }

    [Fact]
    public void should_round_trip_every_value_of_a_large_enum()
    {
        foreach (var value in Enum.GetValues<LargeEnum>())
        {
            var json = JsonSerializer.Serialize(value, _JsonOptions());

            json.Should().Be($"\"{_SnakeCase.GetName(value)}\"");
            JsonSerializer.Deserialize<LargeEnum>(json, _JsonOptions()).Should().Be(value);
        }

        var undeclared = () => _SnakeCase.GetName((LargeEnum)999);
        undeclared.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_keep_two_namings_of_one_process_apart()
    {
        var kebab = new EnumNaming(JsonNamingPolicy.KebabCaseLower);

        for (var round = 0; round < 2; round++)
        {
            _SnakeCase.GetName(WorkState.InProgress).Should().Be("in_progress");
            kebab.GetName(WorkState.InProgress).Should().Be("in-progress");
            _SnakeCase.TryParse<WorkState>("in-progress", out _).Should().BeFalse();
            kebab.TryParse<WorkState>("in-progress", out var value).Should().BeTrue();
            value.Should().Be(WorkState.InProgress);
        }
    }

    [Theory]
    [InlineData("\"\\u0069n_progress\"")]
    [InlineData("\"in\\u005fprogress\"")]
    [InlineData("\" in_progress \"")]
    public void should_read_a_json_name_however_it_is_escaped(string json)
    {
        JsonSerializer.Deserialize<WorkState>(json, _JsonOptions()).Should().Be(WorkState.InProgress);
    }

    [Fact]
    public void should_refuse_an_enum_whose_members_share_a_spelling()
    {
        var name = () => _SnakeCase.GetName(CollidingNames.OnHold);

        name.Should().Throw<InvalidOperationException>().WithMessage("*'on_hold'*");
    }

    [Theory]
    [InlineData("open")]
    [InlineData("OPEN")]
    [InlineData("Open")]
    [InlineData("oPEN")]
    [InlineData("shared")]
    public void should_choose_the_member_a_json_body_chooses_when_names_overlap(string text)
    {
        _ShouldReadAsJson<OverlappingNames>(text);
    }

    [Fact]
    public void should_read_storage_json_written_before_the_naming()
    {
        var before = JsonSerializer.Serialize(WorkState.InProgress, JsonConstants.DefaultStorageJsonOptions);

        JsonSerializer.Deserialize<WorkState>(before, _SnakeCase.StorageJsonOptions).Should().Be(WorkState.InProgress);
    }

    [Fact]
    public void should_spell_application_enums_by_the_naming_and_framework_enums_as_before_in_storage_json()
    {
        var json = JsonSerializer.Serialize(
            new Dictionary<string, object> { ["state"] = WorkState.InProgress, ["framework"] = FrameworkEnum.Value },
            _SnakeCase.StorageJsonOptions
        );
        var unnamed = JsonSerializer.Serialize(FrameworkEnum.Value, JsonConstants.DefaultStorageJsonOptions);

        json.Should().Be($$"""{"state":"in_progress","framework":{{unnamed}}}""");
    }

    [Fact]
    public void should_keep_the_spelling_of_every_preset_without_a_naming()
    {
        JsonSerializerOptions[] presets =
        [
            JsonConstants.CreateWebJsonOptions(),
            JsonConstants.CreatePrettyJsonOptions(),
            JsonConstants.CreateStorageJsonOptions(),
        ];

        presets
            .Select(preset => JsonSerializer.Serialize(WorkState.InProgress, preset))
            .Should()
            .Equal("\"InProgress\"", "\"InProgress\"", "\"inProgress\"");
    }

    [Fact]
    public void should_spell_every_web_enum_by_the_naming_and_refuse_a_number()
    {
        var web = JsonConstants.CreateWebJsonOptions(enumNaming: _SnakeCase);

        JsonSerializer.Serialize(WorkState.InProgress, web).Should().Be("\"in_progress\"");
        var number = () => JsonSerializer.Deserialize<WorkState>("1", web);
        number.Should().Throw<JsonException>();
    }

    [Fact]
    public void should_keep_one_registration_when_the_same_naming_is_added_twice()
    {
        var services = new ServiceCollection();

        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);
        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);

        services.Should().ContainSingle(x => x.ServiceType == typeof(EnumNaming));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_refuse_a_second_naming_with_another_policy_or_storage(bool otherPolicy)
    {
        var services = new ServiceCollection();
        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);

        var add = () =>
            otherPolicy
                ? services.AddHeadlessEnumNaming(JsonNamingPolicy.KebabCaseLower, EnumStorageNaming.SamePolicy)
                : services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);

        add.Should().Throw<InvalidOperationException>().WithMessage("*AddHeadlessEnumNaming once*");
    }

    private static void _ShouldReadAsJson<TEnum>(string text)
        where TEnum : struct, Enum
    {
        TEnum? expected;

        try
        {
            expected = JsonSerializer.Deserialize<TEnum>(JsonSerializer.Serialize(text), _JsonOptions());
        }
        catch (JsonException)
        {
            expected = null;
        }

        TEnum? actual = _SnakeCase.TryParse<TEnum>(text, out var value) ? value : null;

        actual.Should().Be(expected);
    }

    private static JsonSerializerOptions _JsonOptions()
    {
        return new JsonSerializerOptions { Converters = { _SnakeCase.CreateJsonConverter() } };
    }

    // Any enum a framework assembly declares.
    private static class FrameworkEnum
    {
        public const EnumStorageNaming Value = EnumStorageNaming.SamePolicy;
    }
}

public enum WorkState
{
    Done = 0,
    InProgress = 1,

    [JsonStringEnumMemberName("on-hold")]
    OnHold = 2,
}

[Flags]
public enum WorkAccess
{
    None = 0,
    CanRead = 1,
    CanWrite = 2,
    CanDelete = 4,
    All = CanRead | CanWrite | CanDelete,
}

#pragma warning disable CA1028 // Deliberate: the case under test is an underlying type wider than int.
public enum WideValue : ulong
{
    Zero = 0,
    TopBit = 1UL << 63,
}
#pragma warning restore CA1028

public enum CollidingNames
{
    OnHold = 0,
    On_Hold = 1,
}

[Flags]
public enum OverlappingFlags
{
    None = 0,
    CanRead = 1,
    CanWrite = 2,
    CanRun = 4,
    ReadWrite = CanRead | CanWrite,
    WriteRun = CanWrite | CanRun,
}

#pragma warning disable CA2217 // Deliberate: the case under test is two masks that share a bit no member names alone.
[Flags]
public enum MaskOnlyFlags
{
    None = 0,
    LowPair = 3,
    HighPair = 6,
}
#pragma warning restore CA2217

public enum LargeEnum
{
    M0 = 0,
    M1 = 1,
    M2 = 2,
    M3 = 3,
    M4 = 4,
    M5 = 5,
    M6 = 6,
    M7 = 7,
    M8 = 8,
    M9 = 9,
    M10 = 10,
    M11 = 11,
    M12 = 12,
    M13 = 13,
    WeekDayOne = 14,
    WeekDayTwo = 15,
    BeforeZero = -5,

    [JsonStringEnumMemberName("final")]
    Last = 1000,
}

public enum CommaName
{
    Economy = 0,

    [JsonStringEnumMemberName("first,class")]
    FirstClass = 1,
}

public enum OverlappingNames
{
    // The attribute gives the second member the first one's C# name in another casing.
    Open = 0,

    [JsonStringEnumMemberName("OPEN")]
    Reopened = 1,
    Shared = 2,
    SharedAlias = Shared,
}
