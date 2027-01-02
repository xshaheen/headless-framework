// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;

namespace Headless.OpenApi;

/// <summary>
/// Writes a .NET regular expression as the ECMA-262 one a JSON Schema <c>pattern</c> holds.
/// </summary>
/// <remarks>
/// JavaScript has no <c>\A</c>, <c>\Z</c>, or <c>\z</c>, and refuses to compile them in Unicode mode, so a generated client
/// that holds one fails to load. Its <c>^</c> and <c>$</c> match only the ends of the text, as <c>\A</c> and <c>\z</c> do.
/// </remarks>
internal static class EcmaPattern
{
    public static string Of(string expression)
    {
        if (!expression.Contains('\\', StringComparison.Ordinal))
        {
            return expression;
        }

        var pattern = new StringBuilder(expression.Length);

        for (var i = 0; i < expression.Length; i++)
        {
            if (expression[i] is not '\\' || i + 1 == expression.Length)
            {
                pattern.Append(expression[i]);

                continue;
            }

            // Reading the escaped character with its backslash keeps an escaped backslash before an A or a z as it is.
            i++;
            _ = expression[i] switch
            {
                'A' => pattern.Append('^'),
                'z' => pattern.Append('$'),
                'Z' => pattern.Append(@"(?=\n?$)"),
                var other => pattern.Append('\\').Append(other),
            };
        }

        return pattern.ToString();
    }
}
