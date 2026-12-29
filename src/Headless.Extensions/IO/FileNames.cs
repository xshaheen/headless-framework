// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using Headless.Checks;

namespace Headless.IO;

/// <summary>
/// A helper class for sanitizing untrusted file names and deriving safe display and storage names from them.
/// </summary>
public static class FileNames
{
    #region Invalid FileNames Characters

    /// <summary>
    /// The set of characters that are not allowed in a file name: the quote, angle brackets, pipe, colon, asterisk,
    /// question mark, both path separators (<c>\</c> and <c>/</c>), C0 control characters (<c>U+0000</c> through
    /// <c>U+001F</c>), DEL and C1 control characters (<c>U+007F</c> through <c>U+009F</c>), and Unicode bidirectional
    /// override and isolate characters (<c>U+202A</c> through <c>U+202E</c>, <c>U+2066</c> through <c>U+2069</c>).
    /// Used by <see cref="SanitizeFileName"/>.
    /// </summary>
    public static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(
        '"',
        '<',
        '>',
        '|',
        char.MinValue,
        '\u0001',
        '\u0002',
        '\u0003',
        '\u0004',
        '\u0005',
        '\u0006',
        '\a',
        '\b',
        '\t',
        '\n',
        '\v',
        '\f',
        '\r',
        '\u000E',
        '\u000F',
        '\u0010',
        '\u0011',
        '\u0012',
        '\u0013',
        '\u0014',
        '\u0015',
        '\u0016',
        '\u0017',
        '\u0018',
        '\u0019',
        '\u001A',
        '\u001B',
        '\u001C',
        '\u001D',
        '\u001E',
        '\u001F',
        ':',
        '*',
        '?',
        '\\',
        '/',
        '\u007F',
        '\u0080',
        '\u0081',
        '\u0082',
        '\u0083',
        '\u0084',
        '\u0085',
        '\u0086',
        '\u0087',
        '\u0088',
        '\u0089',
        '\u008A',
        '\u008B',
        '\u008C',
        '\u008D',
        '\u008E',
        '\u008F',
        '\u0090',
        '\u0091',
        '\u0092',
        '\u0093',
        '\u0094',
        '\u0095',
        '\u0096',
        '\u0097',
        '\u0098',
        '\u0099',
        '\u009A',
        '\u009B',
        '\u009C',
        '\u009D',
        '\u009E',
        '\u009F',
        '\u202A',
        '\u202B',
        '\u202C',
        '\u202D',
        '\u202E',
        '\u2066',
        '\u2067',
        '\u2068',
        '\u2069'
    );

    private const int _MaxFileNameUtf8Bytes = 255;

    #endregion

    #region Sanitize File Name

    /// <summary>
    /// Sanitizes the given file name by removing invalid characters, unpaired UTF-16 surrogates, trailing spaces and
    /// dots, neutralizing path-traversal segments and Windows reserved device names, capping the unencoded length to
    /// 255 UTF-8 bytes, collapsing consecutive spaces, and HTML-encoding the result.
    /// </summary>
    /// <param name="untrustedName">
    /// The untrusted file name to sanitize. Any extension is preserved after stripping invalid characters and
    /// whitespace; path separators and colons in the stem are replaced with a space.
    /// </param>
    /// <returns>The sanitized, HTML-encoded file name (including any sanitized extension).</returns>
    public static string SanitizeFileName(ReadOnlySpan<char> untrustedName)
    {
        var extension = _GetExtension(untrustedName);
        var sanitizedStem = _SanitizeStem(untrustedName[..^extension.Length]);
        var sanitizedExtension = _SanitizeExtension(extension);
        var validFileName = _CombineAndCap(sanitizedStem, suffix: [], sanitizedExtension, trimNormalizedTrail: false);

        // HTML encode the final result to prevent script injection attacks
        return WebUtility.HtmlEncode(validFileName);
    }

    private static ReadOnlySpan<char> _GetExtension(ReadOnlySpan<char> untrustedName)
    {
        var lastDot = untrustedName.LastIndexOf('.');
        var lastSeparator = untrustedName.LastIndexOfAny('/', '\\');

        if (lastDot < 0 || lastDot < lastSeparator || lastDot == untrustedName.Length - 1)
        {
            return [];
        }

        return untrustedName[lastDot..];
    }

    /// <summary>
    /// Sanitizes a file-name stem by dropping <see cref="InvalidFileNameChars"/> (replacing path separators and colons
    /// with a single space), stripping unpaired UTF-16 surrogates, collapsing runs of whitespace, and trimming
    /// surrounding whitespace and trailing dots.
    /// </summary>
    private static string _SanitizeStem(ReadOnlySpan<char> input)
    {
        var builder = new StringBuilder(input.Length);
        var spaceCount = 0;

        for (var i = 0; i < input.Length; i++)
        {
            var value = input[i];

            if (char.IsHighSurrogate(value))
            {
                if (i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
                {
                    spaceCount = 0;
                    builder.Append(value);
                    builder.Append(input[++i]);
                }

                continue;
            }

            if (char.IsLowSurrogate(value))
            {
                continue;
            }

            if (value >= '\u007F' && InvalidFileNameChars.Contains(value))
            {
                continue;
            }

            if (char.IsWhiteSpace(value))
            {
                if (spaceCount == 0)
                {
                    builder.Append(' ');
                }

                spaceCount++;
                continue;
            }

            spaceCount = 0;

            if (!InvalidFileNameChars.Contains(value))
            {
                builder.Append(value);
            }
            else if (value is '/' or '\\' or ':')
            {
                // Replace path separators and colons with a single space (spaceCount is 0 here).
                builder.Append(' ');
                spaceCount = 1;
            }
        }

        return builder.ToString().AsSpan().TrimStart().TrimEnd(['.', ' ']).ToString();
    }

    /// <summary>
    /// Sanitizes a file extension (including its leading dot) by stripping <see cref="InvalidFileNameChars"/>,
    /// whitespace, unpaired UTF-16 surrogates, and trailing dots. Returns an empty string when no valid extension
    /// characters remain after the leading dot.
    /// </summary>
    private static string _SanitizeExtension(ReadOnlySpan<char> extension)
    {
        if (extension.Length <= 1)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(extension.Length);
        builder.Append('.');

        var body = extension[1..];
        for (var i = 0; i < body.Length; i++)
        {
            var value = body[i];

            if (char.IsHighSurrogate(value))
            {
                if (i + 1 < body.Length && char.IsLowSurrogate(body[i + 1]))
                {
                    builder.Append(value);
                    builder.Append(body[++i]);
                }

                continue;
            }

            if (char.IsLowSurrogate(value) || char.IsWhiteSpace(value) || InvalidFileNameChars.Contains(value))
            {
                continue;
            }

            builder.Append(value);
        }

        var trimmed = builder.ToString().AsSpan().TrimEnd('.');
        if (trimmed.Length <= 1)
        {
            return string.Empty;
        }

        if (Encoding.UTF8.GetByteCount(trimmed) > _MaxFileNameUtf8Bytes)
        {
            trimmed = _TruncateUtf8(trimmed, _MaxFileNameUtf8Bytes).TrimEnd('.');
            if (trimmed.Length <= 1)
            {
                return string.Empty;
            }
        }

        return trimmed.ToString();
    }

    private static string _CombineAndCap(
        ReadOnlySpan<char> stem,
        ReadOnlySpan<char> suffix,
        ReadOnlySpan<char> extension,
        bool trimNormalizedTrail
    )
    {
        if (Encoding.UTF8.GetByteCount(suffix) > _MaxFileNameUtf8Bytes)
        {
            suffix = _TruncateUtf8(suffix, _MaxFileNameUtf8Bytes);
        }

        var suffixBytes = Encoding.UTF8.GetByteCount(suffix);
        var maxExtensionBytes = _MaxFileNameUtf8Bytes - suffixBytes;

        if (!extension.IsEmpty && Encoding.UTF8.GetByteCount(extension) > maxExtensionBytes)
        {
            extension = _TruncateUtf8(extension, maxExtensionBytes).TrimEnd('.');
            if (extension.Length <= 1)
            {
                extension = [];
            }
        }

        var fixedBytes = suffixBytes + Encoding.UTF8.GetByteCount(extension);
        var maxStemBytes = Math.Max(0, _MaxFileNameUtf8Bytes - fixedBytes);

        stem = _TrimStemTail(_TruncateUtf8(stem, maxStemBytes), trimNormalizedTrail);

        var combinedStem = suffix.IsEmpty ? stem.ToString() : string.Concat(stem, suffix);

        if (_IsReservedWindowsDeviceName(_BeforeFirstDot(combinedStem)))
        {
            var prefixedStem = string.Concat("_", stem);
            var cappedPrefixed = _TrimStemTail(_TruncateUtf8(prefixedStem, maxStemBytes), trimNormalizedTrail);
            combinedStem = suffix.IsEmpty ? cappedPrefixed.ToString() : string.Concat(cappedPrefixed, suffix);
        }

        return extension.IsEmpty ? combinedStem : string.Concat(combinedStem, extension);
    }

    private static ReadOnlySpan<char> _TrimStemTail(ReadOnlySpan<char> stem, bool trimNormalizedTrail)
    {
        return trimNormalizedTrail ? stem.TrimEnd(['.', '_', '-', ' ']) : stem.TrimEnd(['.', ' ']);
    }

    private static ReadOnlySpan<char> _BeforeFirstDot(ReadOnlySpan<char> value)
    {
        var dotIndex = value.IndexOf('.');
        var segment = dotIndex >= 0 ? value[..dotIndex] : value;
        return segment.TrimEnd(' ');
    }

    private static bool _IsReservedWindowsDeviceName(ReadOnlySpan<char> name)
    {
        if (name.Length == 3)
        {
            return name.Equals("CON", StringComparison.OrdinalIgnoreCase)
                || name.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || name.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                || name.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }

        if (name.Length == 4)
        {
            return (
                    name[..3].Equals("COM", StringComparison.OrdinalIgnoreCase)
                    || name[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)
                ) && name[3] is (>= '0' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3';
        }

        return name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> _TruncateUtf8(ReadOnlySpan<char> text, int maxBytes)
    {
        if (maxBytes <= 0 || text.IsEmpty)
        {
            return [];
        }

        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var byteCount = 0;
        var charIndex = 0;

        while (charIndex < text.Length)
        {
            var status = Rune.DecodeFromUtf16(text[charIndex..], out var rune, out var charsConsumed);
            var runeBytes = status == OperationStatus.Done ? rune.Utf8SequenceLength : 3;

            if (byteCount + runeBytes > maxBytes)
            {
                break;
            }

            byteCount += runeBytes;
            charIndex += charsConsumed;
        }

        return text[..charIndex];
    }

    #endregion

    #region Trusted File Name

    /// <summary>
    /// Derives a trusted display name and a unique save name from an untrusted file name, appending a randomly
    /// generated numeric suffix to the save name so it is unlikely to collide with existing files.
    /// </summary>
    /// <param name="untrustedName">The untrusted file name to derive trusted names from.</param>
    /// <returns>
    /// A tuple of <c>TrustedDisplayName</c> (the sanitized, HTML-encoded name, suitable for display) and
    /// <c>UniqueSaveName</c> (a Unicode-normalized name with a random suffix, suitable for storing on disk).
    /// </returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="untrustedName"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the file name cannot be Unicode-normalized.</exception>
    public static (string TrustedDisplayName, string UniqueSaveName) GetTrustedFileName(
        ReadOnlySpan<char> untrustedName
    )
    {
        return GetTrustedFileName(untrustedName, _GetRandomSuffix());
    }

    /// <summary>
    /// Derives a trusted display name and a unique save name from an untrusted file name, appending the supplied
    /// <paramref name="randomSuffix"/> to the save name.
    /// </summary>
    /// <param name="untrustedName">The untrusted file name to derive trusted names from.</param>
    /// <param name="randomSuffix">The suffix to append to the normalized name when building the unique save name.</param>
    /// <returns>
    /// A tuple of <c>TrustedDisplayName</c> (the sanitized, HTML-encoded name, suitable for display) and
    /// <c>UniqueSaveName</c> (a Unicode-normalized name with the supplied suffix, suitable for storing on disk).
    /// </returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="untrustedName"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the file name cannot be Unicode-normalized.</exception>
    public static (string TrustedDisplayName, string UniqueSaveName) GetTrustedFileName(
        ReadOnlySpan<char> untrustedName,
        ReadOnlySpan<char> randomSuffix
    )
    {
        Argument.IsNotEmpty(untrustedName);

        var extension = _GetExtension(untrustedName); // includes the dot, e.g., ".png"
        var sanitizedStem = _SanitizeStem(untrustedName[..^extension.Length]);
        var sanitizedExtension = _SanitizeExtension(extension);

        // Trusted display name (sanitized and HTML-encoded consistently across stem and extension)
        var rawDisplayName = _CombineAndCap(sanitizedStem, suffix: [], sanitizedExtension, trimNormalizedTrail: false);
        var trustedDisplayName = WebUtility.HtmlEncode(rawDisplayName);

        // Normalize the unencoded stem so accented characters decompose cleanly before suffixing and capping.
        var normalizedStem = _NormalizeFileName(sanitizedStem);
        var uniqueSaveName = _CombineAndCap(
            normalizedStem,
            randomSuffix,
            sanitizedExtension,
            trimNormalizedTrail: true
        );

        return (trustedDisplayName, uniqueSaveName);
    }

    private static ReadOnlySpan<char> _NormalizeFileName(ReadOnlySpan<char> fileName)
    {
        if (fileName.IsEmpty)
        {
            return fileName;
        }

        var estimatedLength = fileName.GetNormalizedLength(NormalizationForm.FormD);

        // The normalized length is derived from untrusted input, so cap the stack buffer and rent from
        // the shared pool for larger names to avoid a stack-overflow DoS on adversarially long inputs.
        const int maxStackalloc = 256;
        var rentedBuffer = estimatedLength > maxStackalloc ? ArrayPool<char>.Shared.Rent(estimatedLength) : null;

        try
        {
            var normalizedName = rentedBuffer is not null
                ? rentedBuffer.AsSpan(0, estimatedLength)
                : stackalloc char[estimatedLength];

            if (!fileName.TryNormalize(normalizedName, out var charsWritten, NormalizationForm.FormD))
            {
                throw new InvalidOperationException("Failed to normalize the file name.");
            }

            normalizedName = normalizedName[..charsWritten];

            var builder = new StringBuilder();
            var lastChar = '\0';

            foreach (var c in normalizedName) // Normalize accent characters
            {
                char charToAppend;

                // Replace all spaces with underscore (it should not contain duplicate spaces because SanitizeFileName does that)
                // Replace all symbol characters with dash
                if (char.IsWhiteSpace(c) || c == '_' || char.IsPunctuation(c) || char.IsSymbol(c))
                {
                    charToAppend = '_';
                }
                else if (_IsLetterOrDigit(c)) // Keep letters and digits
                {
                    charToAppend = c;
                }
                else
                {
                    continue; // Skip this character
                }

                // Skip duplicated [._-] characters
                if ((charToAppend is '.' or '_' or '-') && (lastChar is '.' or '_' or '-'))
                {
                    continue;
                }

                builder.Append(charToAppend);
                lastChar = charToAppend;
            }

            var result = builder.ToString().AsSpan();

            // Remove leading ._- characters
            result = result.TrimStart(['.', '_', '-']);
            // Remove trailing ._- characters
            result = result.TrimEnd(['.', '_', '-']);

            return result;
        }
        finally
        {
            if (rentedBuffer is not null)
            {
                ArrayPool<char>.Shared.Return(rentedBuffer);
            }
        }
    }

    private static ReadOnlySpan<char> _GetRandomSuffix()
    {
        var randomNumber = RandomNumberGenerator
            .GetInt32(1_000_000, int.MaxValue)
            .ToString(CultureInfo.InvariantCulture);

        return "_" + randomNumber;
    }

    private static bool _IsLetterOrDigit(char c)
    {
        return CharUnicodeInfo.GetUnicodeCategory(c)
            is UnicodeCategory.LowercaseLetter
                or UnicodeCategory.UppercaseLetter
                or UnicodeCategory.OtherLetter
                or UnicodeCategory.DecimalDigitNumber;
    }

    #endregion
}
