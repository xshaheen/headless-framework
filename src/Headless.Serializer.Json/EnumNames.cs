// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;

namespace Headless.Serializer;

/// <summary>
/// The spelling of each member of one enum under one policy, matched the way <c>System.Text.Json</c> matches it, so a
/// parameter and a JSON body accept the same text.
/// </summary>
internal sealed class EnumNames
{
    // Comparing a few short names is faster than hashing the text, and most enums have only a few.
    private const int _MaxScanned = 16;

    private readonly bool _isFlags;
    private readonly Member[] _members;
    private readonly Member[]? _scanned;

    // The member of each value, by position, when the values are as small as those of most enums.
    private readonly Member?[]? _byPosition;
    private readonly Dictionary<ulong, Member> _byValue = [];
    private readonly Dictionary<string, Member>.AlternateLookup<ReadOnlySpan<char>> _names;

    // System.Text.Json keeps reading the C# name, in any casing, of a member the policy renamed, so this does too.
    private readonly Dictionary<string, Member>.AlternateLookup<ReadOnlySpan<char>> _memberNames;

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:RequiresDynamicallyAccessedMembers",
        Justification = "The trimmer keeps every field of an enum type it keeps."
    )]
    public EnumNames(Type enumType, EnumNaming owner)
    {
        Owner = owner;
        var names = new Dictionary<string, Member>(StringComparer.Ordinal);
        var memberNames = new Dictionary<string, Member>(StringComparer.OrdinalIgnoreCase);

        _isFlags = enumType.IsDefined(typeof(FlagsAttribute), inherit: false);
        // In the order of Enum.GetNames, which decides the name of a value two members share in System.Text.Json too.
        var members = Array.ConvertAll(Enum.GetNames(enumType), _Create);
        ReadsEveryMemberName = Array.TrueForAll(members, x => x.ReadsMemberName);
        _members = _isFlags ? [.. members.OrderByDescending(x => ulong.PopCount(x.Bits))] : [];
        _names = names.GetAlternateLookup<ReadOnlySpan<char>>();
        _memberNames = memberNames.GetAlternateLookup<ReadOnlySpan<char>>();
        _scanned = members.Length <= _MaxScanned ? members : null;

        if (_byValue.Count > 0 && _byValue.Keys.Max() is < 64 and var last)
        {
            _byPosition = new Member?[last + 1];

            foreach (var (bits, member) in _byValue)
            {
                _byPosition[bits] = member;
            }
        }

        Member _Create(string memberName)
        {
            var field = enumType.GetField(memberName)!;
            var declaredName = field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name;
            var bits = _RawBits(field.GetRawConstantValue()!);
            var member = new Member(
                memberName,
                declaredName ?? owner.Policy.ConvertName(memberName),
                bits,
                field.GetValue(null)!,
                ReadsMemberName: declaredName is null
            )
            {
                Index = _byValue.Count,
                IsCanonical = !_byValue.ContainsKey(bits),
            };
            _byValue.TryAdd(bits, member);

            if (
                string.IsNullOrWhiteSpace(member.Name)
                || member.Name.AsSpan().Trim().Length != member.Name.Length
                || (_isFlags && member.Name.Contains(',', StringComparison.Ordinal))
                || _IsInteger(member.Name)
            )
            {
                throw new InvalidOperationException(
                    $"Invalid enum name for {enumType.Name}.{memberName}. Choose a non-numeric name without surrounding spaces."
                );
            }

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

    /// <summary>The naming these names follow.</summary>
    public EnumNaming Owner { get; }

    /// <summary>The name written for each declared value, once for a value two members share.</summary>
    public IEnumerable<string> CanonicalNames => _byValue.Values.Select(x => x.Name);

    /// <summary>
    /// Whether every C# member name is read back. An attribute replaces the C# name of its member, so a value rewritten
    /// to that name cannot be read a second time.
    /// </summary>
    public bool ReadsEveryMemberName { get; }

    private static bool _IsInteger(ReadOnlySpan<char> name)
    {
        var digits = name[0] is '+' or '-' ? name[1..] : name;
        return !digits.IsEmpty && !digits.ContainsAnyExceptInRange('0', '9');
    }

    public bool TryBind(Type type, ReadOnlySpan<char> text, out object? value)
    {
        value = _Find(text.Trim())?.Value;
        return value is not null
            || (
                _isFlags
                && TryGetMemberNames(text, out var names)
                && Enum.TryParse(type, names, ignoreCase: false, out value)
            );
    }

    /// <summary>The name of a declared value or combination of declared flags; <see langword="null"/> for any other.</summary>
    public string? GetName<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        var bits = _Bits(value);

        return _FindValue(bits)?.Name ?? _FormatFlags(bits);
    }

    /// <summary>The position of a declared value among <see cref="CanonicalNames"/>, or -1.</summary>
    public int IndexOf<TEnum>(TEnum value)
        where TEnum : struct, Enum => _FindValue(_Bits(value))?.Index ?? -1;

    private Member? _FindValue(ulong bits)
    {
        if (_byPosition is { } members)
        {
            return bits < (ulong)members.Length ? members[bits] : null;
        }

        return _byValue.GetValueOrDefault(bits);
    }

    private static ulong _Bits<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        // Use the underlying width to avoid boxing on every format.
        return Unsafe.SizeOf<TEnum>() switch
        {
            1 => Unsafe.BitCast<TEnum, byte>(value),
            2 => Unsafe.BitCast<TEnum, ushort>(value),
            4 => Unsafe.BitCast<TEnum, uint>(value),
            _ => Unsafe.BitCast<TEnum, ulong>(value),
        };
    }

    private string? _FormatFlags(ulong bits)
    {
        if (!_isFlags || bits == 0)
        {
            return null;
        }

        // Largest combinations first, so a declared Read|Write member is named once instead of by its parts.
        var names = new List<string>();
        var rest = bits;

        foreach (var member in _members)
        {
            if (member.Bits != 0 && (rest & member.Bits) == member.Bits)
            {
                names.Add(member.Name);
                rest &= ~member.Bits;
            }
        }

        return rest == 0 ? string.Join(", ", names) : _FormatOverlappingFlags(bits);
    }

    // Masks that share bits, such as 3 and 6 for 7, cover a value no set of disjoint ones does.
    private string? _FormatOverlappingFlags(ulong bits)
    {
        var names = new List<string>();
        var rest = bits;

        foreach (var member in _members)
        {
            if ((bits & member.Bits) == member.Bits && (rest & member.Bits) != 0)
            {
                names.Add(member.Name);
                rest &= ~member.Bits;
            }
        }

        return rest == 0 ? string.Join(", ", names) : null;
    }

    public bool TryParse<TEnum>(ReadOnlySpan<char> text, out TEnum value)
        where TEnum : struct, Enum
    {
        if (_Find(text.Trim()) is { } match)
        {
            value = (TEnum)match.Value;
            return true;
        }

        value = default;
        return _isFlags && TryGetMemberNames(text, out var names) && Enum.TryParse(names, ignoreCase: false, out value);
    }

    public bool TryReadColumn<TEnum>(ReadOnlySpan<char> text, out TEnum value)
        where TEnum : struct, Enum
    {
        text = text.TrimEnd();
        if (_FindName(text) is { IsCanonical: true } match)
        {
            value = (TEnum)match.Value;
            return true;
        }

        value = default;
        return _isFlags && TryParse(text, out value) && text.SequenceEqual(GetName(value));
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

    /// <summary>Reads a declared name from unescaped UTF-8 text, without the forms <see cref="TryParse"/> also reads.</summary>
    public bool TryReadUtf8<TEnum>(ReadOnlySpan<byte> text, out TEnum value)
        where TEnum : struct, Enum
    {
        foreach (var member in _scanned ?? [])
        {
            if (text.SequenceEqual(member.Utf8Name))
            {
                value = (TEnum)member.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private Member? _Find(ReadOnlySpan<char> name)
    {
        if (_FindName(name) is { } named)
        {
            return named;
        }

        if (_scanned is null)
        {
            return _memberNames.TryGetValue(name, out var renamed) ? renamed : null;
        }

        foreach (var member in _scanned)
        {
            if (member.ReadsMemberName && name.Equals(member.MemberName, StringComparison.OrdinalIgnoreCase))
            {
                return member;
            }
        }

        return null;
    }

    private Member? _FindName(ReadOnlySpan<char> name)
    {
        if (_scanned is null)
        {
            return _names.TryGetValue(name, out var named) ? named : null;
        }

        foreach (var member in _scanned)
        {
            if (name.SequenceEqual(member.Name))
            {
                return member;
            }
        }

        return null;
    }

    // Match the unsigned load above without sign-extending narrow constants.
    private static ulong _RawBits(object value) =>
        value switch
        {
            sbyte n => unchecked((byte)n),
            short n => unchecked((ushort)n),
            int n => unchecked((uint)n),
            long n => unchecked((ulong)n),
            _ => Convert.ToUInt64(value, CultureInfo.InvariantCulture),
        };

    private sealed record Member(string MemberName, string Name, ulong Bits, object Value, bool ReadsMemberName)
    {
        public byte[] Utf8Name { get; } = Encoding.UTF8.GetBytes(Name);

        /// <summary>Whether this is the member written for its value, which another one may share.</summary>
        public bool IsCanonical { get; init; }

        /// <summary>The member's position among the canonical ones.</summary>
        public int Index { get; init; }
    }
}
