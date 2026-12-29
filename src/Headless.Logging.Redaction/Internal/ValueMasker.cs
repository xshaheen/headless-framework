// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace Headless.Logging.Internal;

/// <summary>Decides how a log value is scanned, so every channel masks the same values the same way.</summary>
internal static class ValueMasker
{
    public delegate bool SpanMatcher<in TState>(ReadOnlySpan<char> text, TState state);

    /// <summary>
    /// Returns <paramref name="value"/> itself when its text has no match; otherwise its masked copy. A non-string
    /// scalar is scanned in its invariant text form, a <c>char[]</c> as text, and a materialized collection or
    /// dictionary element by element; <c>byte[]</c> and non-materialized sequences are never enumerated. A value whose
    /// text or mask throws becomes a placeholder naming the exception type, so the unscanned value never reaches a
    /// provider.
    /// </summary>
    public static object? Mask<TState>(
        object? value,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch = null
    ) => _MaskContained(value, mask, state, mightMatch, stringsOnly: false);

    /// <summary>
    /// Masks strings, <c>char[]</c> buffers, and strings inside materialized collections or dictionaries on a span tag,
    /// leaving numbers (alone or in a collection) with their original types.
    /// </summary>
    public static object? MaskTag<TState>(
        object? value,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch = null
    ) => _MaskContained(value, mask, state, mightMatch, stringsOnly: true);

    private static object? _MaskContained<TState>(
        object? value,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch,
        bool stringsOnly
    )
    {
        try
        {
            HashSet<object>? seen = null;
            return _Mask(value, mask, state, mightMatch, stringsOnly, depth: 0, ref seen);
        }
#pragma warning disable CA1031 // A log call or tag scan is the boundary: a throwing ToString, enumerator, or redactor fails closed.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            return value is null ? null : RedactionFailure.Text(value, ex);
        }
    }

    private static object? _Mask<TState>(
        object? value,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch,
        bool stringsOnly,
        int depth,
        ref HashSet<object>? seen
    )
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                var masked = mask(text, state);
                return string.Equals(masked, text, StringComparison.Ordinal) ? text : masked;
            case byte[]:
                return value;
            case char[] chars:
                if (mightMatch is not null && !mightMatch(chars, state))
                {
                    return chars;
                }

                var charText = new string(chars);
                var maskedChars = mask(charText, state);

                return string.Equals(maskedChars, charText, StringComparison.Ordinal) ? chars : maskedChars;
        }

        var valueType = value.GetType();

        if (value is IEnumerable items && ClassifiedObjectProjection.IsMaterialized(valueType))
        {
            return _MaskMaterialized(items, valueType, mask, state, mightMatch, stringsOnly, depth, ref seen);
        }

        if (stringsOnly)
        {
            return value;
        }

        // These render to text no value shape can hide in, so formatting them would only cost an allocation.
        // Integers are still scanned: a 14-digit id held as a long renders as that id.
        if (value is bool or Guid or Enum or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan)
        {
            return value;
        }

        // Format numbers and other span-formattable values on the stack so non-matching values allocate no string.
        if (mightMatch is not null && value is ISpanFormattable spanFormattable)
        {
            Span<char> buffer = stackalloc char[128];

            if (spanFormattable.TryFormat(buffer, out var charsWritten, default, CultureInfo.InvariantCulture))
            {
                var span = buffer[..charsWritten];

                if (!mightMatch(span, state))
                {
                    return value;
                }

                var text = new string(span);
                var masked = mask(text, state);

                return string.Equals(masked, text, StringComparison.Ordinal) ? value : masked;
            }
        }

        var formatted = Convert.ToString(value, CultureInfo.InvariantCulture);

        if (formatted is null)
        {
            return value;
        }

        var scrubbed = mask(formatted, state);

        return string.Equals(scrubbed, formatted, StringComparison.Ordinal) ? value : scrubbed;
    }

    private static object _MaskMaterialized<TState>(
        IEnumerable items,
        Type valueType,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch,
        bool stringsOnly,
        int depth,
        ref HashSet<object>? seen
    )
    {
        if (depth > ClassifiedObjectProjection.MaxDepth)
        {
            return valueType.ToString();
        }

        var active = seen ??= [with(ReferenceEqualityComparer.Instance)];

        if (!active.Add(items))
        {
            return valueType.ToString();
        }

        try
        {
            // A collection with a ToString() of its own (such as JsonObject or StringValues) can match across key and
            // value text; scan that text first and fall through to its elements only when nothing matched.
            if (ClassifiedObjectProjection.HasCustomToString(valueType))
            {
                var formatted = Convert.ToString(items, CultureInfo.InvariantCulture);

                if (formatted is not null)
                {
                    var scrubbedText = mask(formatted, state);

                    if (!string.Equals(scrubbedText, formatted, StringComparison.Ordinal))
                    {
                        return scrubbedText;
                    }
                }
            }

            if (items is IDictionary dictionary)
            {
                return _MaskPairs(
                    items,
                    dictionary,
                    statePairs: null,
                    genericPairs: null,
                    mask,
                    state,
                    mightMatch,
                    stringsOnly,
                    depth,
                    ref seen
                );
            }

            if (LogStatePairs.TryRead(items, out var statePairs))
            {
                return _MaskPairs(
                    items,
                    dictionary: null,
                    statePairs,
                    genericPairs: null,
                    mask,
                    state,
                    mightMatch,
                    stringsOnly,
                    depth,
                    ref seen
                );
            }

            if (_GetGenericDictionaryReader(valueType) is { } readGenericPairs)
            {
                return _MaskPairs(
                    items,
                    dictionary: null,
                    statePairs: null,
                    readGenericPairs(items),
                    mask,
                    state,
                    mightMatch,
                    stringsOnly,
                    depth,
                    ref seen
                );
            }

            return _MaskCollection(items, mask, state, mightMatch, stringsOnly, depth, ref seen);
        }
        finally
        {
            active.Remove(items);
        }
    }

    private static object _MaskCollection<TState>(
        IEnumerable items,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch,
        bool stringsOnly,
        int depth,
        ref HashSet<object>? seen
    )
    {
        // The list indexer of an array with several dimensions, or one that does not start at zero, throws; enumerating
        // such an array works.
        if (items is IList list && (items is not Array || items.GetType().IsSZArray))
        {
            return _MaskList(list, mask, state, mightMatch, stringsOnly, depth, ref seen);
        }

        List<object?> scanned = [];
        var changed = false;
        var allStringsOrNull = true;

        foreach (var item in items)
        {
            var masked = _Mask(item, mask, state, mightMatch, stringsOnly, depth + 1, ref seen);
            changed |= !ReferenceEquals(masked, item);
            allStringsOrNull &= masked is null or string;
            scanned.Add(masked);
        }

        if (!changed)
        {
            return items;
        }

        if (allStringsOrNull)
        {
            var result = new string?[scanned.Count];

            for (var i = 0; i < scanned.Count; i++)
            {
                result[i] = (string?)scanned[i];
            }

            return result;
        }

        return scanned.ToArray();
    }

    private static object _MaskList<TState>(
        IList list,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch,
        bool stringsOnly,
        int depth,
        ref HashSet<object>? seen
    )
    {
        var count = list.Count;
        object?[]? copy = null;
        var allStringsOrNull = true;

        for (var i = 0; i < count; i++)
        {
            var item = list[i];
            var masked = _Mask(item, mask, state, mightMatch, stringsOnly, depth + 1, ref seen);
            allStringsOrNull &= masked is null or string;

            if (copy is null)
            {
                if (ReferenceEquals(masked, item))
                {
                    continue;
                }

                copy = new object?[count];

                for (var j = 0; j < i; j++)
                {
                    copy[j] = list[j];
                }
            }

            copy[i] = masked;
        }

        if (copy is null)
        {
            return list;
        }

        if (allStringsOrNull)
        {
            var result = new string?[count];

            for (var i = 0; i < count; i++)
            {
                result[i] = (string?)copy[i];
            }

            return result;
        }

        return copy;
    }

    private static object _MaskPairs<TState>(
        object original,
        IDictionary? dictionary,
        IReadOnlyList<KeyValuePair<string, object?>>? statePairs,
        List<(object? Key, object? Value)>? genericPairs,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch,
        bool stringsOnly,
        int depth,
        ref HashSet<object>? seen
    )
    {
        var capacity = dictionary?.Count ?? statePairs?.Count ?? genericPairs!.Count;
        List<(object? Key, object? Value)> entries = [with(capacity)];
        var changed = false;

        if (dictionary is not null)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                changed |= _MaskPairEntry(
                    entry.Key,
                    entry.Value,
                    entries,
                    mask,
                    state,
                    mightMatch,
                    stringsOnly,
                    depth,
                    ref seen
                );
            }
        }
        else if (statePairs is not null)
        {
            for (var i = 0; i < statePairs.Count; i++)
            {
                var (key, value) = statePairs[i];
                changed |= _MaskPairEntry(key, value, entries, mask, state, mightMatch, stringsOnly, depth, ref seen);
            }
        }
        else
        {
            for (var i = 0; i < genericPairs!.Count; i++)
            {
                var (key, value) = genericPairs[i];
                changed |= _MaskPairEntry(key, value, entries, mask, state, mightMatch, stringsOnly, depth, ref seen);
            }
        }

        if (!changed)
        {
            return original;
        }

        var result = new string[entries.Count];

        for (var i = 0; i < entries.Count; i++)
        {
            var (key, value) = entries[i];
            result[i] = "[" + _FormatDictionaryPart(key) + ", " + _FormatDictionaryPart(value) + "]";
        }

        return result;
    }

    private static bool _MaskPairEntry<TState>(
        object? key,
        object? value,
        List<(object? Key, object? Value)> entries,
        Func<string, TState, string> mask,
        TState state,
        SpanMatcher<TState>? mightMatch,
        bool stringsOnly,
        int depth,
        ref HashSet<object>? seen
    )
    {
        var maskedKey = _Mask(key, mask, state, mightMatch, stringsOnly, depth + 1, ref seen);
        var maskedValue = _Mask(value, mask, state, mightMatch, stringsOnly, depth + 1, ref seen);
        entries.Add((maskedKey, maskedValue));

        return !ReferenceEquals(maskedKey, key) || !ReferenceEquals(maskedValue, value);
    }

    private static readonly ConcurrentDictionary<
        Type,
        Func<IEnumerable, List<(object? Key, object? Value)>>?
    > _GenericDictionaryReaders = new();

    private static Func<IEnumerable, List<(object? Key, object? Value)>>? _GetGenericDictionaryReader(Type type) =>
        _GenericDictionaryReaders.GetOrAdd(type, static t => _CreateGenericDictionaryReader(t));

    private static Func<IEnumerable, List<(object? Key, object? Value)>>? _CreateGenericDictionaryReader(Type type)
    {
        foreach (var contract in type.GetInterfaces())
        {
            if (
                contract.IsGenericType
                && contract.GetGenericTypeDefinition() is var definition
                && (definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(IDictionary<,>))
            )
            {
                var args = contract.GetGenericArguments();

                try
                {
                    return typeof(ValueMasker)
                        .GetMethod(
                            nameof(_ReadGenericPairs),
                            BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly
                        )!
                        .MakeGenericMethod(args[0], args[1])
                        .CreateDelegate<Func<IEnumerable, List<(object? Key, object? Value)>>>();
                }
                catch (NotSupportedException)
                {
                    var pairType = typeof(KeyValuePair<,>).MakeGenericType(args);
                    var keyProperty = pairType.GetProperty(nameof(KeyValuePair<,>.Key))!;
                    var valueProperty = pairType.GetProperty(nameof(KeyValuePair<,>.Value))!;

                    return source =>
                    {
                        List<(object? Key, object? Value)> list = [];

                        foreach (var entry in source)
                        {
                            list.Add((keyProperty.GetValue(entry), valueProperty.GetValue(entry)));
                        }

                        return list;
                    };
                }
            }
        }

        return null;
    }

    private static List<(object? Key, object? Value)> _ReadGenericPairs<TKey, TValue>(IEnumerable source)
    {
        List<(object? Key, object? Value)> list = source is IReadOnlyCollection<KeyValuePair<TKey, TValue>> collection
            ? [with(collection.Count)]
            : [];

        foreach (var pair in (IEnumerable<KeyValuePair<TKey, TValue>>)source)
        {
            list.Add((pair.Key, pair.Value));
        }

        return list;
    }

    private static string _FormatDictionaryPart(object? part)
    {
        if (part is null)
        {
            return string.Empty;
        }

        if (part is string text)
        {
            return text;
        }

        if (
            part is IEnumerable items
            && !LogPropertyRedactors.IsSingleValue(part)
            && ClassifiedObjectProjection.IsMaterialized(part.GetType())
        )
        {
            List<string> rendered = [];

            foreach (var item in items)
            {
                rendered.Add(item is null ? LogPropertyRedactors.NullText : _FormatDictionaryPart(item));
            }

            return string.Join(", ", rendered);
        }

        return Convert.ToString(part, CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
