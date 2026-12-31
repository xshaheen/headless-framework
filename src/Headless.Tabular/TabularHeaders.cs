// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Column naming and row position rules shared by the CSV and <c>.xlsx</c> readers.</summary>
internal static class TabularHeaders
{
    /// <summary>Validates the header and first data row positions and returns the one-based first data row.</summary>
    public static int ResolveStartRow(TabularReadOptions options)
    {
        if (options.HasHeaderRow && options.HeaderRowIndex < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HeaderRowIndex must be at least 1.");
        }

        var startRow = options.StartRow ?? (options.HasHeaderRow ? options.HeaderRowIndex + 1 : 1);
        if (startRow < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartRow must be at least 1.");
        }

        if (options.HasHeaderRow && startRow <= options.HeaderRowIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartRow must be greater than HeaderRowIndex.");
        }

        return startRow;
    }

    /// <summary>Names <paramref name="count" /> columns <c>Column1</c>, <c>Column2</c>, and so on.</summary>
    public static string[] Synthesize(int count)
    {
        var headers = new string[count];
        for (var i = 0; i < count; i++)
        {
            headers[i] = $"Column{(i + 1).ToString(CultureInfo.InvariantCulture)}";
        }

        return headers;
    }

    /// <summary>Maps each named column to its first position, ignoring case.</summary>
    public static Dictionary<string, int> BuildIndex(string[] headers)
    {
        var map = new Dictionary<string, int>(headers.Length, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < headers.Length; i++)
        {
            if (!string.IsNullOrEmpty(headers[i]))
            {
                map.TryAdd(headers[i], i);
            }
        }

        return map;
    }
}
