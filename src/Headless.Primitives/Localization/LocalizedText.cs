// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Collections;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Encodings.Web;
using Headless.Checks;

namespace Headless.Primitives;

/// <summary>
/// An immutable map of BCP-47 culture tags to localized text values (<c>culture → value</c>) for a single
/// translatable entity field.
/// </summary>
/// <remarks>
/// <para>
/// Culture keys are validated as BCP-47 tags without surrounding whitespace, normalized to canonical casing
/// (for example <c>"ar-eg"</c> → <c>"ar-EG"</c>), and matched case-insensitively. Blank or whitespace values
/// are omitted on construction, mutation, and deserialization, so an entry present in the map always holds
/// non-blank text.
/// </para>
/// <para>
/// Reading a localized value always requires an explicit culture via <see cref="Pick(string, string?, bool)"/>
/// or <see cref="Pick(CultureInfo, CultureInfo?, bool)"/>; there is no ambient-culture overload.
/// </para>
/// </remarks>
[JsonConverter(typeof(LocalizedTextJsonConverter))]
[DebuggerDisplay("Count = {Count}")]
#pragma warning disable CA1710 // False positive: LocalizedText is a domain value object, not a general-purpose dictionary type.
public sealed class LocalizedText : IReadOnlyDictionary<string, string>, IEquatable<LocalizedText>
#pragma warning restore CA1710
{
    private static readonly JsonWriterOptions _StorageWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // Precomputed bounded lookup of known non-invariant runtime cultures so untrusted JSON keys never call
    // CultureInfo.GetCultureInfo directly and grow .NET's process-wide culture cache without bound.
    private static readonly FrozenDictionary<string, CultureInfo> _KnownCultures = _BuildKnownCultures();

    private readonly Dictionary<string, string> _values;
    private readonly string[] _orderedKeys;

    private LocalizedText()
    {
        _values = new Dictionary<string, string>(0, StringComparer.OrdinalIgnoreCase);
        _orderedKeys = [];
    }

    private LocalizedText(Dictionary<string, string> values)
    {
        _values = values;
        var keys = new string[values.Count];
        values.Keys.CopyTo(keys, 0);
        Array.Sort(keys, StringComparer.OrdinalIgnoreCase);
        _orderedKeys = keys;
    }

    /// <summary>
    /// Initializes a <see cref="LocalizedText"/> from an existing sequence of culture-to-text pairs.
    /// Blank or whitespace values are omitted.
    /// </summary>
    /// <param name="translations">The culture-to-text entries to copy.</param>
    /// <exception cref="ArgumentNullException"><paramref name="translations"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// A culture key is blank, malformed, or duplicated (case-insensitively).
    /// </exception>
    public LocalizedText(IEnumerable<KeyValuePair<string, string>> translations)
    {
        Argument.IsNotNull(translations);

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (culture, value) in translations)
        {
            var normalized = NormalizeCultureKey(culture, nameof(translations));

            Argument.IsTrue(
                seen.Add(normalized),
                $"Duplicate culture key '{normalized}' in localized text.",
                nameof(translations)
            );

            if (!string.IsNullOrWhiteSpace(value))
            {
                map[normalized] = value;
            }
        }

        _values = map;
        var keys = new string[map.Count];
        map.Keys.CopyTo(keys, 0);
        Array.Sort(keys, StringComparer.OrdinalIgnoreCase);
        _orderedKeys = keys;
    }

    /// <summary>Gets an empty <see cref="LocalizedText"/> with no translations.</summary>
    public static LocalizedText Empty { get; } = new();

    /// <summary>Gets a value indicating whether this instance holds no translations.</summary>
    public bool IsEmpty => _values.Count == 0;

    /// <inheritdoc/>
    public int Count => _values.Count;

    /// <inheritdoc/>
    public IEnumerable<string> Keys => _orderedKeys;

    /// <inheritdoc/>
    public IEnumerable<string> Values
    {
        get
        {
            foreach (var key in _orderedKeys)
            {
                yield return _values[key];
            }
        }
    }

    /// <summary>Gets the exact translation for <paramref name="culture"/> (case-insensitive).</summary>
    /// <param name="culture">The BCP-47 culture tag.</param>
    /// <exception cref="ArgumentException"><paramref name="culture"/> is blank.</exception>
    /// <exception cref="KeyNotFoundException">No translation exists for <paramref name="culture"/>.</exception>
    public string this[string culture]
    {
        get
        {
            Argument.IsNotNullOrWhiteSpace(culture);

            return _values[culture];
        }
    }

    /// <summary>Creates a <see cref="LocalizedText"/> from culture-value tuples. Blank values are omitted.</summary>
    /// <param name="translations">The culture-to-text pairs.</param>
    /// <returns>An immutable <see cref="LocalizedText"/>, or <see cref="Empty"/> when no non-blank values remain.</returns>
    /// <exception cref="ArgumentException">A culture key is blank, malformed, or duplicated.</exception>
    public static LocalizedText Create(params ReadOnlySpan<(string Culture, string? Value)> translations)
    {
        if (translations.IsEmpty)
        {
            return Empty;
        }

        var map = new Dictionary<string, string>(translations.Length, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(translations.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var (culture, value) in translations)
        {
            var normalized = NormalizeCultureKey(culture, nameof(translations));

            Argument.IsTrue(
                seen.Add(normalized),
                $"Duplicate culture key '{normalized}' in localized text.",
                nameof(translations)
            );

            if (!string.IsNullOrWhiteSpace(value))
            {
                map[normalized] = value;
            }
        }

        return map.Count == 0 ? Empty : new LocalizedText(map);
    }

    /// <summary>Creates a <see cref="LocalizedText"/> with a single culture entry, or <see cref="Empty"/> when <paramref name="value"/> is blank.</summary>
    /// <param name="culture">The BCP-47 culture tag.</param>
    /// <param name="value">The text value; blank or <see langword="null"/> produces <see cref="Empty"/>.</param>
    /// <returns>An immutable <see cref="LocalizedText"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="culture"/> is blank or malformed.</exception>
    public static LocalizedText FromSingle(string culture, string? value)
    {
        var normalized = NormalizeCultureKey(culture, nameof(culture));

        if (string.IsNullOrWhiteSpace(value))
        {
            return Empty;
        }

        var map = new Dictionary<string, string>(1, StringComparer.OrdinalIgnoreCase) { [normalized] = value };

        return new LocalizedText(map);
    }

    /// <summary>
    /// Parses a JSON object (<c>{"ar":"...","en":"..."}</c>) into a <see cref="LocalizedText"/>.
    /// Returns <see langword="null"/> when <paramref name="json"/> is <see langword="null"/> or whitespace.
    /// </summary>
    /// <param name="json">The JSON object string, or <see langword="null"/>.</param>
    /// <returns>The parsed <see cref="LocalizedText"/>, or <see langword="null"/> when <paramref name="json"/> is blank.</returns>
    /// <exception cref="JsonException"><paramref name="json"/> is not a valid localized text JSON object.</exception>
    public static LocalizedText? FromJson(string? json)
    {
        return string.IsNullOrWhiteSpace(json) ? null : Parse(json);
    }

    /// <summary>Parses a JSON object (<c>{"ar":"...","en":"..."}</c>) into a <see cref="LocalizedText"/>.</summary>
    /// <param name="json">The JSON object string.</param>
    /// <returns>The parsed <see cref="LocalizedText"/> (<see cref="Empty"/> for <c>{}</c>).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="JsonException"><paramref name="json"/> is not a valid localized text JSON object.</exception>
    public static LocalizedText Parse(string json)
    {
        Argument.IsNotNull(json);

        var bytes = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes);

        if (!reader.Read())
        {
            throw new JsonException("Expected a JSON object for LocalizedText.");
        }

        var result = LocalizedTextJsonConverter.ReadCore(ref reader);

        if (reader.Read())
        {
            throw new JsonException("Unexpected trailing tokens after LocalizedText JSON object.");
        }

        return result ?? throw new JsonException("LocalizedText JSON cannot be null.");
    }

    /// <summary>Serializes this instance as a compact flat JSON object with keys in deterministic sorted order.</summary>
    public string ToJson()
    {
        if (_values.Count == 0)
        {
            return "{}";
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, _StorageWriterOptions))
        {
            WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Returns a new <see cref="LocalizedText"/> with <paramref name="culture"/> set to <paramref name="value"/> (or removed when blank).</summary>
    /// <param name="culture">The BCP-47 culture tag.</param>
    /// <param name="value">The text value; <see langword="null"/> or whitespace removes the culture entry.</param>
    /// <returns>A new <see cref="LocalizedText"/> reflecting the update, or this instance when unchanged.</returns>
    /// <exception cref="ArgumentException"><paramref name="culture"/> is blank or malformed.</exception>
    public LocalizedText With(string culture, string? value)
    {
        var normalized = NormalizeCultureKey(culture, nameof(culture));

        if (string.IsNullOrWhiteSpace(value))
        {
            return Without(normalized);
        }

        if (
            _values.TryGetValue(normalized, out var existing)
            && string.Equals(existing, value, StringComparison.Ordinal)
        )
        {
            return this;
        }

        var next = new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);
        next.Remove(normalized);
        next[normalized] = value;

        return new LocalizedText(next);
    }

    /// <summary>Returns a new <see cref="LocalizedText"/> without <paramref name="culture"/>.</summary>
    /// <param name="culture">The BCP-47 culture tag to remove.</param>
    /// <returns>A new <see cref="LocalizedText"/> without <paramref name="culture"/>, or this instance if absent.</returns>
    /// <exception cref="ArgumentException"><paramref name="culture"/> is blank or malformed.</exception>
    public LocalizedText Without(string culture)
    {
        var normalized = NormalizeCultureKey(culture, nameof(culture));

        if (!_values.ContainsKey(normalized))
        {
            return this;
        }

        if (_values.Count == 1)
        {
            return Empty;
        }

        var next = new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);
        next.Remove(normalized);

        return new LocalizedText(next);
    }

    /// <summary>Returns a new <see cref="LocalizedText"/> combining this instance with <paramref name="other"/>; entries in <paramref name="other"/> win on conflict.</summary>
    /// <param name="other">The translations to overlay.</param>
    /// <returns>A merged <see cref="LocalizedText"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="other"/> is <see langword="null"/>.</exception>
    public LocalizedText Merge(LocalizedText other)
    {
        Argument.IsNotNull(other);

        if (other.IsEmpty)
        {
            return this;
        }

        if (IsEmpty)
        {
            return other;
        }

        var next = new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);

        foreach (var (culture, value) in other._values)
        {
            next.Remove(culture);
            next[culture] = value;
        }

        return new LocalizedText(next);
    }

    /// <inheritdoc/>
    public bool ContainsKey(string key)
    {
        Argument.IsNotNull(key);

        return _values.ContainsKey(key);
    }

    /// <summary>Determines whether this instance contains an exact translation for <paramref name="culture"/>.</summary>
    /// <param name="culture">The culture to check.</param>
    /// <exception cref="ArgumentNullException"><paramref name="culture"/> is <see langword="null"/>.</exception>
    public bool ContainsKey(CultureInfo culture)
    {
        Argument.IsNotNull(culture);

        return !string.IsNullOrEmpty(culture.Name) && _values.ContainsKey(culture.Name);
    }

    /// <inheritdoc/>
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value)
    {
        Argument.IsNotNull(key);

        return _values.TryGetValue(key, out value);
    }

    /// <summary>Gets the exact translation for <paramref name="culture"/> without fallback.</summary>
    /// <param name="culture">The culture to look up.</param>
    /// <param name="value">When this method returns <see langword="true"/>, the translation for <paramref name="culture"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="culture"/> is <see langword="null"/>.</exception>
    public bool TryGetValue(CultureInfo culture, [MaybeNullWhen(false)] out string value)
    {
        Argument.IsNotNull(culture);

        if (string.IsNullOrEmpty(culture.Name))
        {
            value = null;

            return false;
        }

        return _values.TryGetValue(culture.Name, out value);
    }

    /// <summary>
    /// Picks a translation for <paramref name="culture"/>, walking its <see cref="CultureInfo.Parent"/> chain
    /// (stopping before <see cref="CultureInfo.InvariantCulture"/>), then <paramref name="defaultCulture"/> and its
    /// parent chain when supplied, then (when <paramref name="fallbackToAny"/> is <see langword="true"/>) the first
    /// stored value ordered by culture key.
    /// </summary>
    /// <param name="culture">The explicit target culture tag (for example <c>"ar-SA"</c>).</param>
    /// <param name="defaultCulture">Optional fallback culture tag (for example <c>"en"</c>).</param>
    /// <param name="fallbackToAny">
    /// When <see langword="true"/> (default), falls back to the first translation in deterministic alphabetical
    /// culture-key order if neither <paramref name="culture"/> nor <paramref name="defaultCulture"/> matches.
    /// </param>
    /// <returns>The resolved translation, or <see langword="null"/> when no translation matches.</returns>
    /// <exception cref="ArgumentException"><paramref name="culture"/> is blank or malformed, or <paramref name="defaultCulture"/> is provided and malformed.</exception>
    public string? Pick(string culture, string? defaultCulture = null, bool fallbackToAny = true)
    {
        var chain = GetFallbackChain(culture, defaultCulture);

        return _PickFromChain(chain, fallbackToAny);
    }

    /// <summary>
    /// Picks a translation for <paramref name="culture"/>, walking its <see cref="CultureInfo.Parent"/> chain
    /// (stopping before <see cref="CultureInfo.InvariantCulture"/>), then <paramref name="defaultCulture"/> and its
    /// parent chain when supplied, then (when <paramref name="fallbackToAny"/> is <see langword="true"/>) the first
    /// stored value ordered by culture key.
    /// </summary>
    /// <param name="culture">The explicit target culture. Must not be <see cref="CultureInfo.InvariantCulture"/>.</param>
    /// <param name="defaultCulture">Optional fallback culture.</param>
    /// <param name="fallbackToAny">
    /// When <see langword="true"/> (default), falls back to the first translation in deterministic alphabetical
    /// culture-key order if neither <paramref name="culture"/> nor <paramref name="defaultCulture"/> matches.
    /// </param>
    /// <returns>The resolved translation, or <see langword="null"/> when no translation matches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="culture"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="culture"/> or <paramref name="defaultCulture"/> is <see cref="CultureInfo.InvariantCulture"/>.</exception>
    public string? Pick(CultureInfo culture, CultureInfo? defaultCulture = null, bool fallbackToAny = true)
    {
        var chain = GetFallbackChain(culture, defaultCulture);

        return _PickFromChain(chain, fallbackToAny);
    }

    /// <summary>
    /// Computes the ordered, deduplicated list of culture tags tried by <see cref="Pick(string, string?, bool)"/>
    /// and by SQL fallback query builders: <paramref name="culture"/> through its <see cref="CultureInfo.Parent"/>
    /// chain, followed by <paramref name="defaultCulture"/> through its parent chain.
    /// </summary>
    /// <param name="culture">The explicit target culture tag.</param>
    /// <param name="defaultCulture">Optional fallback culture tag.</param>
    /// <returns>The ordered fallback chain of canonical culture tags.</returns>
    /// <exception cref="ArgumentException"><paramref name="culture"/> is blank or malformed, or <paramref name="defaultCulture"/> is provided and malformed.</exception>
    public static IReadOnlyList<string> GetFallbackChain(string culture, string? defaultCulture = null)
    {
        var normalizedCulture = NormalizeCultureKey(culture, nameof(culture));
        string? normalizedDefault = null;

        if (defaultCulture is not null)
        {
            normalizedDefault = NormalizeCultureKey(defaultCulture, nameof(defaultCulture));
        }

        var result = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _AppendCultureChain(normalizedCulture, result, seen);

        if (normalizedDefault is not null)
        {
            _AppendCultureChain(normalizedDefault, result, seen);
        }

        return result;
    }

    /// <summary>
    /// Computes the ordered, deduplicated list of culture tags tried by <see cref="Pick(CultureInfo, CultureInfo?, bool)"/>
    /// and by SQL fallback query builders.
    /// </summary>
    /// <param name="culture">The explicit target culture. Must not be <see cref="CultureInfo.InvariantCulture"/>.</param>
    /// <param name="defaultCulture">Optional fallback culture.</param>
    /// <returns>The ordered fallback chain of canonical culture tags.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="culture"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="culture"/> or <paramref name="defaultCulture"/> is <see cref="CultureInfo.InvariantCulture"/>.</exception>
    public static IReadOnlyList<string> GetFallbackChain(CultureInfo culture, CultureInfo? defaultCulture = null)
    {
        Argument.IsNotNull(culture);
        Argument.IsNotNullOrEmpty(culture.Name, "Culture cannot be the invariant culture.", nameof(culture));

        if (defaultCulture is not null)
        {
            Argument.IsNotNullOrEmpty(
                defaultCulture.Name,
                "Default culture cannot be the invariant culture.",
                nameof(defaultCulture)
            );
        }

        var result = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _AppendCultureInfoChain(culture, result, seen);

        if (defaultCulture is not null)
        {
            _AppendCultureInfoChain(defaultCulture, result, seen);
        }

        return result;
    }

    /// <summary>
    /// Flattens every stored translation into a single deterministic space-separated string suitable for
    /// cross-language search indexing, ordered by culture key with case-insensitive deduplication of trimmed values.
    /// </summary>
    /// <returns>The flattened search text, or <see cref="string.Empty"/> when empty.</returns>
    public string ToSearchText()
    {
        if (_orderedKeys.Length == 0)
        {
            return string.Empty;
        }

        if (_orderedKeys.Length == 1)
        {
            return _values[_orderedKeys[0]].Trim();
        }

        var seen = new HashSet<string>(_orderedKeys.Length, StringComparer.OrdinalIgnoreCase);
        var builder = new StringBuilder();

        foreach (var key in _orderedKeys)
        {
            var trimmed = _values[key].Trim();

            if (trimmed.Length == 0 || !seen.Add(trimmed))
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(trimmed);
        }

        return builder.ToString();
    }

    /// <summary>Determines whether this instance holds the exact same cultures and text values as <paramref name="other"/>.</summary>
    public bool Equals(LocalizedText? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (_values.Count != other._values.Count)
        {
            return false;
        }

        foreach (var (culture, value) in _values)
        {
            if (
                !other._values.TryGetValue(culture, out var otherValue)
                || !string.Equals(value, otherValue, StringComparison.Ordinal)
            )
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is LocalizedText other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = _values.Count;

        foreach (var key in _orderedKeys)
        {
            hash = HashCode.Combine(
                hash,
                StringComparer.OrdinalIgnoreCase.GetHashCode(key),
                StringComparer.Ordinal.GetHashCode(_values[key])
            );
        }

        return hash;
    }

    /// <summary>Returns the compact JSON representation of this <see cref="LocalizedText"/>.</summary>
    public override string ToString() => ToJson();

    /// <summary>Determines whether two <see cref="LocalizedText"/> instances are equal.</summary>
    public static bool operator ==(LocalizedText? left, LocalizedText? right) => left?.Equals(right) ?? (right is null);

    /// <summary>Determines whether two <see cref="LocalizedText"/> instances are not equal.</summary>
    public static bool operator !=(LocalizedText? left, LocalizedText? right) => !(left == right);

    /// <inheritdoc/>
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
    {
        foreach (var key in _orderedKeys)
        {
            yield return new KeyValuePair<string, string>(key, _values[key]);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();

        foreach (var key in _orderedKeys)
        {
            writer.WriteString(key, _values[key]);
        }

        writer.WriteEndObject();
    }

    internal static LocalizedText FromNormalizedDictionary(Dictionary<string, string> values)
    {
        return values.Count == 0 ? Empty : new LocalizedText(values);
    }

    /// <summary>
    /// Validates and canonicalizes a BCP-47 culture tag (for example <c>"ar-eg"</c> → <c>"ar-EG"</c>).
    /// </summary>
    /// <param name="culture">The culture tag to normalize.</param>
    /// <param name="normalized">When this method returns <see langword="true"/>, the canonical culture tag.</param>
    /// <returns><see langword="true"/> if <paramref name="culture"/> is a valid BCP-47 tag; otherwise <see langword="false"/>.</returns>
    public static bool TryNormalizeCultureKey(string? culture, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;

        if (string.IsNullOrEmpty(culture))
        {
            return false;
        }

        // Refuse leading/trailing whitespace and any character outside BCP-47 ASCII letters, digits, and single hyphens.
        if (!_IsValidBcp47Syntax(culture))
        {
            return false;
        }

        if (_KnownCultures.TryGetValue(culture, out var info))
        {
            normalized = info.Name;

            return true;
        }

        normalized = _CanonicalizeBcp47(culture);

        return true;
    }

    /// <summary>
    /// Validates and canonicalizes a BCP-47 culture tag, throwing if <paramref name="culture"/> is null, blank, or malformed.
    /// </summary>
    /// <param name="culture">The culture tag to normalize.</param>
    /// <param name="paramName">The parameter name for any thrown argument exception.</param>
    /// <returns>The canonical culture tag.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="culture"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="culture"/> is blank or not a valid BCP-47 tag.</exception>
    public static string NormalizeCultureKey(string culture, string? paramName = null)
    {
        var effectiveParamName = paramName ?? nameof(culture);

        Argument.IsNotNull(culture, paramName: effectiveParamName);
        Argument.IsTrue(
            TryNormalizeCultureKey(culture, out var normalized),
            $"'{culture}' is not a valid BCP-47 culture tag (expected ASCII letters, digits, and single hyphens with no surrounding whitespace, such as 'en' or 'ar-EG').",
            effectiveParamName
        );

        return normalized!;
    }

    private string? _PickFromChain(IReadOnlyList<string> chain, bool fallbackToAny)
    {
        if (_values.Count == 0)
        {
            return null;
        }

        for (var i = 0; i < chain.Count; i++)
        {
            if (_values.TryGetValue(chain[i], out var value))
            {
                return value;
            }
        }

        return fallbackToAny ? _values[_orderedKeys[0]] : null;
    }

    private static void _AppendCultureChain(string normalizedCulture, List<string> target, HashSet<string> seen)
    {
        if (_KnownCultures.TryGetValue(normalizedCulture, out var info))
        {
            _AppendCultureInfoChain(info, target, seen);

            return;
        }

        var current = normalizedCulture;

        while (current.Length > 0)
        {
            if (seen.Add(current))
            {
                target.Add(current);
            }

            var lastDash = current.LastIndexOf('-', StringComparison.Ordinal);

            if (lastDash <= 0)
            {
                break;
            }

            current = current[..lastDash];
        }
    }

    private static void _AppendCultureInfoChain(CultureInfo start, List<string> target, HashSet<string> seen)
    {
        var current = start;

        while (!string.IsNullOrEmpty(current.Name))
        {
            if (seen.Add(current.Name))
            {
                target.Add(current.Name);
            }

            var parent = current.Parent;

            if (ReferenceEquals(parent, current) || string.IsNullOrEmpty(parent.Name))
            {
                break;
            }

            current = parent;
        }
    }

    private static bool _IsValidBcp47Syntax(string tag)
    {
        if (tag.Length is 0 or > 64)
        {
            return false;
        }

        var subtagLength = 0;

        for (var i = 0; i < tag.Length; i++)
        {
            var ch = tag[i];

            if (ch == '-')
            {
                if (subtagLength == 0 || i == tag.Length - 1)
                {
                    return false;
                }

                subtagLength = 0;
                continue;
            }

            if (!char.IsAsciiLetterOrDigit(ch))
            {
                return false;
            }

            subtagLength++;

            // RFC 5646 limits individual subtags to 8 characters.
            if (subtagLength > 8)
            {
                return false;
            }
        }

        return subtagLength > 0;
    }

    private static string _CanonicalizeBcp47(string tag)
    {
        var parts = tag.Split('-');

        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = _NormalizeSubtag(parts[i], i);
        }

        return string.Join('-', parts);
    }

    private static string _NormalizeSubtag(string part, int index)
    {
        if (index == 0)
        {
            return part.ToLowerInvariant();
        }

        if (part.Length == 2 && char.IsAsciiLetter(part[0]) && char.IsAsciiLetter(part[1]))
        {
            return part.ToUpperInvariant();
        }

        if (part.Length == 4 && _IsAllAsciiLetters(part))
        {
            return string.Create(4, part, static (span, source) =>
            {
                span[0] = char.ToUpperInvariant(source[0]);
                span[1] = char.ToLowerInvariant(source[1]);
                span[2] = char.ToLowerInvariant(source[2]);
                span[3] = char.ToLowerInvariant(source[3]);
            });
        }

        return part.ToLowerInvariant();
    }

    private static FrozenDictionary<string, CultureInfo> _BuildKnownCultures()
    {
        var cultures = new Dictionary<string, CultureInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var enumerated in CultureInfo.GetCultures(CultureTypes.AllCultures))
        {
            if (string.IsNullOrEmpty(enumerated.Name))
            {
                continue;
            }

            var canonical = CultureInfo.GetCultureInfo(enumerated.Name);

            if (!string.IsNullOrEmpty(canonical.Name))
            {
                cultures.TryAdd(canonical.Name, canonical);
            }
        }

        if (cultures.Count == 0)
        {
            return cultures.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }

        // Script-specific runtime cultures (for example zh-Hans-CN) are often written in short form (zh-CN).
        foreach (var name in cultures.Keys.ToArray())
        {
            if (name.Split('-') is not [var language, { Length: 4 }, var region])
            {
                continue;
            }

            var shortForm = $"{language}-{region}";

            if (!cultures.ContainsKey(shortForm) && _GetCultureOrDefault(shortForm) is { } culture)
            {
                cultures.Add(shortForm, culture);
            }
        }

        ReadOnlySpan<string> knownAliases =
        [
            "zh-CHS",
            "zh-CHT",
            "no",
            "iw",
            "in",
            "ji",
            "tl",
            "sh",
            "sr-SP-Cyrl",
            "sr-SP-Latn",
        ];

        foreach (var alias in knownAliases)
        {
            if (cultures.ContainsKey(alias))
            {
                continue;
            }

            if (_GetCultureOrDefault(alias) is { } resolved && cultures.ContainsKey(resolved.Name))
            {
                cultures[alias] = resolved;
            }
        }

        return cultures.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static CultureInfo? _GetCultureOrDefault(string name)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(name);

            return string.IsNullOrEmpty(culture.Name) ? null : culture;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static bool _IsAllAsciiLetters(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiLetter(value[i]))
            {
                return false;
            }
        }

        return true;
    }
}
