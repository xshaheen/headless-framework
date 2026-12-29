// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular.Csv;

/// <summary>Validates explicit single-character CSV delimiters for readers, writers, and staged imports.</summary>
internal static class CsvDelimiter
{
    public static char? ParseOptional(string? delimiter, string paramName = "Delimiter") =>
        delimiter is null ? null : Parse(delimiter, paramName);

    public static char Parse(string? delimiter, string paramName = "Delimiter")
    {
        if (delimiter is null || delimiter.Length != 1)
        {
            throw new ArgumentException("CSV delimiter must be a single character.", paramName);
        }

        var value = delimiter[0];
        if (value is '\r' or '\n' or '"')
        {
            throw new ArgumentException(
                "CSV delimiter cannot be a carriage return, line feed, or double quote.",
                paramName
            );
        }

        return value;
    }
}
