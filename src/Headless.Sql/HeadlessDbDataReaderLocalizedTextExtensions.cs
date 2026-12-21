// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace System.Data.Common;

/// <summary>
/// Helpers for reading <see cref="LocalizedText"/> JSON columns from a <see cref="DbDataReader"/>.
/// </summary>
[PublicAPI]
public static class HeadlessDbDataReaderLocalizedTextExtensions
{
    /// <summary>
    /// Reads a <see cref="LocalizedText"/> column at <paramref name="ordinal"/>, returning
    /// <see cref="LocalizedText.Empty"/> when the column is <c>NULL</c>, blank, or <c>{}</c>.
    /// </summary>
    public static LocalizedText GetLocalizedText(this DbDataReader reader, int ordinal)
    {
        Argument.IsNotNull(reader);

        return reader.GetLocalizedTextOrNull(ordinal) ?? LocalizedText.Empty;
    }

    /// <summary>
    /// Reads a nullable <see cref="LocalizedText"/> column at <paramref name="ordinal"/>, returning
    /// <see langword="null"/> when the column is <c>NULL</c> or blank, and <see cref="LocalizedText.Empty"/> for <c>{}</c>.
    /// </summary>
    public static LocalizedText? GetLocalizedTextOrNull(this DbDataReader reader, int ordinal)
    {
        Argument.IsNotNull(reader);

        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        return LocalizedText.FromJson(reader.GetString(ordinal));
    }
}
