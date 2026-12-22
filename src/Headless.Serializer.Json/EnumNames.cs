// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;

namespace Headless.Serializer;

/// <summary>
/// The spelling of each member of one enum under one policy, matched the way <c>System.Text.Json</c> matches it, so a
/// parameter and a JSON body accept the same text.
/// </summary>
internal sealed class EnumNames
{
    private readonly bool _isFlags;
    private readonly Member[] _members;
    private readonly Dictionary<string, Member>.AlternateLookup<ReadOnlySpan<char>> _names;

    // System.Text.Json keeps reading the C# name, in any casing, of a member the policy renamed, so this does too.
    private readonly Dictionary<string, Member>.AlternateLookup<ReadOnlySpan<char>> _memberNames;

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:RequiresDynamicallyAccessedMembers",
        Justification = "The trimmer keeps every field of an enum type it keeps."
    )]
    public EnumNames(Type enumType, JsonNamingPolicy policy)
    {
        var names = new Dictionary<string, Member>(StringComparer.Ordinal);
        var memberNames = new Dictionary<string, Member>(StringComparer.OrdinalIgnoreCase);

        _isFlags = enumType.IsDefined(typeof(FlagsAttribute), inherit: false);
        // In the order of Enum.GetNames, which decides the name of a value two members share in System.Text.Json too.
        _members = Array.ConvertAll(Enum.GetNames(enumType), _Create);
        _names = names.GetAlternateLookup<ReadOnlySpan<char>>();
        _memberNames = memberNames.GetAlternateLookup<ReadOnlySpan<char>>();

        Member _Create(string memberName)
        {
            var field = enumType.GetField(memberName)!;
            var declaredName = field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name;
            var member = new Member(
                memberName,
                declaredName ?? policy.ConvertName(memberName),
                _Bits(field.GetRawConstantValue()!)
            );

            if (!names.TryAdd(member.Name, member))
            {
                throw new InvalidOperationException(
                    $"{enumType.Name}.{names[member.Name].MemberName} and {enumType.Name}.{memberName} are both spelled "
                        + $"'{member.Name}'. Give one of them a [JsonStringEnumMemberName]."
                );
            }

            if (declaredName is null)
            {
                memberNames.TryAdd(memberName, member);
            }

            return member;
        }
    }

    /// <summary>The name of a declared value or combination of declared flags; <see langword="null"/> for any other.</summary>
    public string? GetName(Enum value)
    {
        var bits = _Bits(value);

        foreach (var member in _members)
        {
            if (member.Bits == bits)
            {
                return member.Name;
            }
        }

        if (!_isFlags || bits == 0)
        {
            return null;
        }

        // Largest combinations first, so a declared Read|Write member is named once instead of by its parts.
        var names = new List<string>();
        var rest = bits;

        foreach (var member in _members.OrderByDescending(x => ulong.PopCount(x.Bits)))
        {
            if (member.Bits != 0 && (rest & member.Bits) == member.Bits)
            {
                names.Add(member.Name);
                rest &= ~member.Bits;
            }
        }

        return rest == 0 ? string.Join(", ", names) : null;
    }

    /// <summary>The C# member names, comma-separated, that <paramref name="text"/> spells.</summary>
    public bool TryGetMemberNames(ReadOnlySpan<char> text, [NotNullWhen(true)] out string? memberNames)
    {
        // The whole text first, because an enum without flags may declare a name that contains a comma.
        memberNames = _Find(text.Trim())?.MemberName;

        if (memberNames is not null)
        {
            return true;
        }

        // Stricter than System.Text.Json, which ORs a list into a value even where the members are alternatives.
        if (!_isFlags || !text.Contains(','))
        {
            return false;
        }

        // A trailing comma ends the list, as it does in System.Text.Json.
        var rest = text.Trim();
        rest = rest[^1] == ',' ? rest[..^1] : rest;
        var names = new List<string>();

        foreach (var range in rest.Split(','))
        {
            if (_Find(rest[range].Trim()) is not { } member)
            {
                return false;
            }

            names.Add(member.MemberName);
        }

        memberNames = string.Join(',', names);

        return true;
    }

    private Member? _Find(ReadOnlySpan<char> name)
    {
        return _names.TryGetValue(name, out var named) || _memberNames.TryGetValue(name, out named) ? named : null;
    }

    // The value's bits, sign-extended, so members and values of any underlying type compare as one.
    private static ulong _Bits(object value)
    {
        return Convert.GetTypeCode(value) == TypeCode.UInt64
            ? Convert.ToUInt64(value, CultureInfo.InvariantCulture)
            : unchecked((ulong)Convert.ToInt64(value, CultureInfo.InvariantCulture));
    }

    private sealed record Member(string MemberName, string Name, ulong Bits);
}
