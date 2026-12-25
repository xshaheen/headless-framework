// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.RegularExpressions;

namespace Headless.Logging.Internal;

/// <summary>
/// Runs every scanner on the original text and replaces each union of overlapping ranges once, so no scanner's match is
/// hidden by another's replacement. A failed scan withholds the whole text.
/// </summary>
internal sealed class MergingLogTextRedactor(ILogTextScanner[] scanners, string replacement) : ISpanLogTextRedactor
{
    public string Redact(string text)
    {
        try
        {
            var matches = _Scan(text);

            return matches is null ? text : _Replace(text, matches);
        }
        catch (RegexMatchTimeoutException)
        {
            // The same result as a timed-out MaskText pattern.
            return replacement;
        }
#pragma warning disable CA1031 // A log call is the boundary: a scanner is caller code that can throw anything, and the entry still logs without the text.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            return RedactionFailure.Text(text, ex);
        }
    }

    public bool IsMatch(ReadOnlySpan<char> text)
    {
        try
        {
            foreach (var scanner in scanners)
            {
                if (scanner.Scan(text).Count > 0)
                {
                    return true;
                }
            }

            return false;
        }
#pragma warning disable CA1031 // Fail closed: force the full string path so Redact withholds the text.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            return true;
        }
    }

    // Null when nothing matched, so a clean text costs no list.
    private List<(int Start, int End)>? _Scan(string text)
    {
        List<(int Start, int End)>? matches = null;

        foreach (var scanner in scanners)
        {
            var ranges = scanner.Scan(text);

            for (var i = 0; i < ranges.Count; i++)
            {
                // Throws when the range does not fit the text, which withholds the whole text.
                var (start, length) = ranges[i].GetOffsetAndLength(text.Length);

                if (length > 0)
                {
                    matches ??= [];
                    matches.Add((start, start + length));
                }
            }
        }

        return matches;
    }

    private string _Replace(string text, List<(int Start, int End)> matches)
    {
        matches.Sort(static (left, right) => left.Start.CompareTo(right.Start));

        var builder = new StringBuilder(text.Length);
        var position = 0;
        var (start, end) = matches[0];

        for (var i = 1; i < matches.Count; i++)
        {
            var next = matches[i];

            // Ranges that only touch stay separate, as two adjacent matches of one pattern do.
            if (next.Start < end)
            {
                end = Math.Max(end, next.End);
                continue;
            }

            builder.Append(text, position, start - position).Append(replacement);
            position = end;
            (start, end) = next;
        }

        return builder
            .Append(text, position, start - position)
            .Append(replacement)
            .Append(text, end, text.Length - end)
            .ToString();
    }
}
