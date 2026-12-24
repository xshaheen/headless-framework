// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;

namespace Headless.Logging.Internal;

/// <summary>Redacts the values of a URL query string for the request lines and the request span.</summary>
internal static class QueryValues
{
    private const string _Redacted = "Redacted";

    /// <summary>
    /// Keeps each parameter's name, which says what the request did, and replaces its value: <c>?a=1&amp;b=</c> becomes
    /// <c>?a=Redacted&amp;b=</c>. A parameter with no <c>=</c> is replaced whole, because a token can be passed bare
    /// (<c>?sk_live_abc</c>): <c>?a=1&amp;flag</c> becomes <c>?a=Redacted&amp;Redacted</c>. The leading <c>?</c> is
    /// optional and kept as it is.
    /// </summary>
    /// <returns>The redacted query, or the same instance when nothing changed.</returns>
    public static string Redact(string query)
    {
        var start = query.StartsWith('?', StringComparison.Ordinal) ? 1 : 0;
        var builder = new StringBuilder(query.Length).Append(query, 0, start);
        var first = true;
        var changed = false;

        foreach (var range in query.AsSpan(start).Split('&'))
        {
            var parameter = query.AsSpan(start)[range];

            if (!first)
            {
                builder.Append('&');
            }

            first = false;
            var equals = parameter.IndexOf('=');

            if (parameter.IsEmpty || equals == parameter.Length - 1)
            {
                builder.Append(parameter);
            }
            else if (equals < 0)
            {
                builder.Append(_Redacted);
                changed = true;
            }
            else
            {
                builder.Append(parameter[..(equals + 1)]).Append(_Redacted);
                changed = true;
            }
        }

        return changed ? builder.ToString() : query;
    }
}
