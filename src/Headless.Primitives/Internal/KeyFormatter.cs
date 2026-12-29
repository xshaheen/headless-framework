// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Generator.Primitives;

namespace Headless.Primitives.Internal;

/// <summary>Forms the string of a typed cache or lock key: the declared name, a colon, and the key.</summary>
/// <remarks>
/// Two different keys never form one string. The key part never holds a raw <c>:</c>, so the last <c>:</c> always ends
/// the name, and a key without a part has no <c>:</c> at all.
/// </remarks>
internal sealed class KeyFormatter<TKey>
    where TKey : notnull
{
    private const int _StackLimit = 256;

    // An ID may wrap another ID, to any depth. The generator states the innermost type, and a hand-written ID its own.
    private static readonly Type? _WrappedType = typeof(TKey)
        .GetCustomAttribute<UnderlyingPrimitiveTypeAttribute>()
        ?.UnderlyingPrimitiveType;

    private static readonly bool _IsStringPrimitive =
        typeof(IPrimitive<string>).IsAssignableFrom(typeof(TKey))
        || (_WrappedType == typeof(string) && typeof(IConvertible).IsAssignableFrom(typeof(TKey)));

    private static readonly string? _Format = _GetRoundTripFormat();

    private readonly string _prefix;
    private readonly Func<TKey, string>? _formatKey;

    public KeyFormatter(string name, Func<TKey, string>? formatKey)
    {
        Name = Argument.IsNotNullOrWhiteSpace(name);
        _prefix = $"{name}{KeyNames.Separator}";
        _formatKey = formatKey;

        if (
            formatKey is null
            && typeof(TKey) != typeof(string)
            && !_IsStringPrimitive
            && !typeof(ISpanFormattable).IsAssignableFrom(typeof(TKey))
        )
        {
            throw new ArgumentException(
                $"The key '{name}' cannot be formed from a {typeof(TKey).Name}, which is neither a string, a "
                    + $"{nameof(ISpanFormattable)}, nor a generated ID over a string. Pass a function that formats it, such as "
                    + "key => $\"{key.First}:{key.Second}\".",
                nameof(formatKey)
            );
        }
    }

    public string Name { get; }

    public string Format(TKey key)
    {
        Argument.IsNotNull(key);

        if (_formatKey is not null)
        {
            return _Join(_FormatInvariant(_formatKey, key));
        }

        if (typeof(TKey) == typeof(string))
        {
            return _Join((string)(object)key);
        }

        // The value itself, because an ID type may declare a ToString for display that hides part of it.
        if (_IsStringPrimitive)
        {
            // Only the generated IConvertible reaches the text of an ID that wraps another ID.
            return _Join(
                key is IPrimitive<string> id
                    ? id.GetUnderlyingPrimitiveValue()
                    : ((IConvertible)key).ToString(CultureInfo.InvariantCulture)
            );
        }

        var handler = new DefaultInterpolatedStringHandler(
            0,
            2,
            CultureInfo.InvariantCulture,
            stackalloc char[_StackLimit]
        );

        handler.AppendLiteral(_prefix);
        handler.AppendFormatted(key, _Format);

        var formed = handler.ToStringAndClear();
        var part = formed.AsSpan(_prefix.Length);

        return part.IsWhiteSpace() || KeyNames.NeedsEscape(part) ? _Join(part.ToString()) : formed;
    }

    private string _Join(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException($"The key '{Name}' was given an empty value.", nameof(key));
        }

        return string.Concat(_prefix, KeyNames.NeedsEscape(key) ? KeyNames.Escape(key) : key);
    }

    /// <summary>Runs the caller's function in the invariant culture, because an interpolated string reads the current one.</summary>
    private static string _FormatInvariant(Func<TKey, string> formatKey, TKey key)
    {
        var culture = CultureInfo.CurrentCulture;

        if (ReferenceEquals(culture, CultureInfo.InvariantCulture))
        {
            return formatKey(key);
        }

        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        try
        {
            return formatKey(key);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    /// <summary>The default text of these types drops seconds or fractions, so two different values would share a key.</summary>
    private static string? _GetRoundTripFormat()
    {
        return isOrWraps<DateTime>() || isOrWraps<DateTimeOffset>() || isOrWraps<TimeOnly>() || isOrWraps<DateOnly>()
            ? "O"
            : null;

        static bool isOrWraps<T>()
            where T : IEquatable<T>, IComparable, IComparable<T>
        {
            return typeof(TKey) == typeof(T)
                || _WrappedType == typeof(T)
                || typeof(IPrimitive<T>).IsAssignableFrom(typeof(TKey));
        }
    }
}

/// <summary>The parts of key formation that do not depend on the key's type.</summary>
internal static class KeyNames
{
    public const char Separator = ':';

    /// <summary>Checks the name of a key that has no part, which is the whole key.</summary>
    public static string EnsureWithoutPart(string name)
    {
        Argument.IsNotNullOrWhiteSpace(name);

        var split = name.AsSpan().LastIndexOf(Separator);

        if (split >= 0)
        {
            throw new ArgumentException(
                $"The key '{name}' takes no value, so its name cannot contain ':': it would be the same string as the "
                    + $"key named '{name[..split]}' for the value '{name[(split + 1)..]}'. Use another separator, "
                    + $"such as '{name.Replace(':', '.')}', or declare a key that takes a string value.",
                nameof(name)
            );
        }

        return name;
    }

    public static bool NeedsEscape(ReadOnlySpan<char> part)
    {
        return part.ContainsAny(Separator, '%');
    }

    public static string Escape(string part)
    {
        return part.Replace("%", "%25", StringComparison.Ordinal).Replace(":", "%3A", StringComparison.Ordinal);
    }
}
