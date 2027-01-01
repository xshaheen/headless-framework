// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Per-open resource limits enforced before and during CSV and <c>.xlsx</c> parsing.</summary>
public sealed class TabularLimitsOptions
{
    /// <summary>Maximum encoded input stream size in bytes. Default: 50 MiB.</summary>
    public long MaxBytes { get; set; } = 50 * 1024 * 1024;

    /// <summary>Maximum number of data rows allowed per open. Default: 250,000.</summary>
    public int MaxRows { get; set; } = 250_000;

    /// <summary>Maximum number of columns allowed per open. Default: 256.</summary>
    public int MaxColumns { get; set; } = 256;

    /// <summary>Maximum character length of a single CSV record or <c>.xlsx</c> row/cell payload. Default: 1 MiB (1,048,576 chars).</summary>
    public int MaxRecordLength { get; set; } = 1024 * 1024;

    /// <summary>
    /// Optional maximum number of characters in the value of one CSV field, without its enclosing quotes. A longer
    /// field fails with <c>g:tabular_field_length_exceeded</c> and its row number.
    /// <see cref="TabularQuoteMode.Tolerant" /> checks it while the field is read, so a quote that never closes stops
    /// early, and counts surrounding whitespace that <see cref="TabularReadOptions.TrimWhitespace" /> removes. The other
    /// modes check the returned value once the record is split. Ignored for <c>.xlsx</c>. Default:
    /// <see langword="null" />, no limit beyond <see cref="MaxRecordLength" />.
    /// </summary>
    public int? MaxFieldLength { get; set; }

    /// <summary>
    /// Optional maximum for the memory, in bytes, that an open <c>.xlsx</c> workbook keeps: the copy of a
    /// non-seekable input, the shared strings, the styles and sheet names, and the row being read. A read that needs
    /// more fails with <c>g:tabular_retained_memory_limit_exceeded</c> while the data is loading. The count is an
    /// estimate and leaves out parser buffers of fixed size. Default: <see langword="null" />, no limit beyond the
    /// other limits.
    /// </summary>
    public long? MaxRetainedBytes { get; set; }

    /// <summary>Zip-archive limits checked before an <c>.xlsx</c> reader opens the package.</summary>
    public TabularZipLimitsOptions Zip { get; set; } = new();
}

/// <summary>Zip-bomb protection limits checked on every <c>.xlsx</c> archive before parsing.</summary>
public sealed class TabularZipLimitsOptions
{
    /// <summary>Maximum number of zip entries allowed in an <c>.xlsx</c> archive. Default: 1,000.</summary>
    public int MaxEntries { get; set; } = 1_000;

    /// <summary>
    /// Maximum bytes read while loading an archive's central directory, including its end records and comment. Stops an
    /// archive with a huge number of entry headers before all of them are allocated. Default: 4 MiB.
    /// </summary>
    public long MaxCentralDirectoryBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>Maximum total declared uncompressed bytes across all entries in an <c>.xlsx</c> archive. Default: 250 MiB.</summary>
    public long MaxUncompressedBytes { get; set; } = 250 * 1024 * 1024;

    /// <summary>
    /// Maximum allowed overall or per-entry compression ratio (declared uncompressed bytes / compressed bytes).
    /// Must be a finite number greater than 1. Checked once uncompressed size exceeds
    /// <see cref="RatioThresholdBytes" />. Default: 100.
    /// </summary>
    public double MaxCompressionRatio { get; set; } = 100.0;

    /// <summary>
    /// Minimum uncompressed bytes before compression ratio enforcement applies, avoiding false positives on tiny XML
    /// metadata entries. Default: 64 KiB.
    /// </summary>
    public long RatioThresholdBytes { get; set; } = 64 * 1024;
}
