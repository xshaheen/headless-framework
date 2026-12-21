// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;

namespace Headless.Tabular;

/// <summary>Options controlling a single tabular read operation.</summary>
/// <remarks>
/// <see cref="Culture" /> always defaults to <see cref="CultureInfo.InvariantCulture" /> and never reads
/// <see cref="CultureInfo.CurrentCulture" />, so parsing does not drift with ambient request or job culture.
/// </remarks>
[PublicAPI]
public sealed class TabularReadOptions
{
    /// <summary>Explicit parse culture for numbers, dates, and booleans. Default: <see cref="CultureInfo.InvariantCulture" />.</summary>
    public CultureInfo Culture { get; init; } = CultureInfo.InvariantCulture;

    /// <summary>
    /// Optional explicit text encoding for CSV input. When <see langword="null" /> (and <see cref="CodePage" /> is
    /// <see langword="null" />), the reader accepts UTF-8 (with or without BOM) and UTF-16 with BOM using strict
    /// decoding that rejects invalid bytes instead of guessing a code page.
    /// </summary>
    public Encoding? Encoding { get; init; }

    /// <summary>
    /// Optional explicit numeric code page (for example, <c>1256</c> for Windows-1256 Arabic) when the caller knows
    /// the CSV uses a legacy encoding. The host must register <c>CodePagesEncodingProvider</c> for legacy code pages.
    /// Ignored when <see cref="Encoding" /> is set.
    /// </summary>
    public int? CodePage { get; init; }

    /// <summary>Whether the first non-directive row contains column headers. Default: <see langword="true" />.</summary>
    public bool HasHeaderRow { get; init; } = true;

    /// <summary>
    /// Explicit CSV field delimiter (for example, <c>","</c> or <c>";"</c>). When <see langword="null" />, the CSV
    /// reader honors an Excel <c>sep=</c> directive line if present and otherwise sniffs among <c>,;\t|</c>.
    /// </summary>
    public string? Delimiter { get; init; }

    /// <summary>Optional <c>.xlsx</c> worksheet name to read. When <see langword="null" />, <see cref="SheetIndex" /> is used.</summary>
    public string? SheetName { get; init; }

    /// <summary>Zero-based <c>.xlsx</c> worksheet index to read when <see cref="SheetName" /> is <see langword="null" />. Default: 0.</summary>
    public int SheetIndex { get; init; }

    /// <summary>Whether to trim leading and trailing whitespace from string cell values. Default: <see langword="false" />.</summary>
    public bool TrimWhitespace { get; init; }

    /// <summary>Optional per-open limits override. When <see langword="null" />, the configured <c>TabularOptions.Limits</c> apply.</summary>
    public TabularLimitsOptions? Limits { get; init; }
}
