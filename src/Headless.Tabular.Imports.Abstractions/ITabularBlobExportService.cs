// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;

namespace Headless.Tabular;

/// <summary>
/// Streams CSV and <c>.xlsx</c> exports into <see cref="IBlobStorage" /> with optional size- or row-bounded multi-part
/// splitting that repeats headers in every part and optionally mints presigned download URLs.
/// </summary>
[PublicAPI]
public interface ITabularBlobExportService
{
    /// <summary>Streams rows into one or more blobs in <see cref="IBlobStorage" />, repeating headers in every split part.</summary>
    ValueTask<TabularExportResult> ExportToBlobsAsync(
        TabularBlobExportRequest request,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Request to stream a tabular export into <see cref="IBlobStorage" />, optionally split into bounded parts.</summary>
[PublicAPI]
public sealed record TabularBlobExportRequest
{
    /// <summary>Target blob container (must already be provisioned).</summary>
    public required string Container { get; init; }

    /// <summary>
    /// Base blob path prefix inside <see cref="Container" /> (without extension when multi-part; e.g. <c>"exports/orders-2026"</c>).
    /// </summary>
    public required string PathPrefix { get; init; }

    /// <summary>Output file format.</summary>
    public required TabularFormat Format { get; init; }

    /// <summary>Optional write options (culture, injection policy, RTL sheet, number formats).</summary>
    public TabularWriteOptions? WriteOptions { get; init; }

    /// <summary>
    /// Optional maximum approximate bytes per part. When set and output exceeds this budget, the export splits into
    /// numbered parts (<c>-part-0001</c>, <c>-part-0002</c>, ...) with the header row repeated in every part.
    /// </summary>
    public long? MaxPartBytes { get; init; }

    /// <summary>Optional maximum rows per part. Combines with <see cref="MaxPartBytes" /> when both are set.</summary>
    public int? MaxRowsPerPart { get; init; }

    /// <summary>
    /// Optional expiry for minting presigned download URLs when the configured <see cref="IBlobStorage" /> implements
    /// <see cref="IPresignedUrlBlobStorage" />.
    /// </summary>
    public TimeSpan? PresignedDownloadExpiry { get; init; }

    /// <summary>Optional download file name suggested on presigned URLs.</summary>
    public string? DownloadFileName { get; init; }

    /// <summary>Optional custom blob metadata applied to each exported part.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Summary of a completed <see cref="ITabularBlobExportService.ExportToBlobsAsync" /> operation.</summary>
[PublicAPI]
public sealed record TabularExportResult
{
    /// <summary>Output format of the exported parts.</summary>
    public required TabularFormat Format { get; init; }

    /// <summary>Total data rows written across all parts (excluding repeated header rows).</summary>
    public required int TotalRows { get; init; }

    /// <summary>Total byte size across all uploaded parts.</summary>
    public required long TotalBytes { get; init; }

    /// <summary>Ordered exported blob parts.</summary>
    public required IReadOnlyList<TabularExportPart> Parts { get; init; }
}

/// <summary>One uploaded file part produced by <see cref="ITabularBlobExportService.ExportToBlobsAsync" />.</summary>
[PublicAPI]
public sealed record TabularExportPart
{
    /// <summary>One-based part sequence number.</summary>
    public required int PartNumber { get; init; }

    /// <summary>Blob location of this part.</summary>
    public required BlobLocation Location { get; init; }

    /// <summary>Data rows written in this part (excluding header).</summary>
    public required int RowCount { get; init; }

    /// <summary>Exact uploaded byte size.</summary>
    public required long ByteLength { get; init; }

    /// <summary>Lowercase hex SHA-256 hash of the uploaded part bytes.</summary>
    public required string ContentSha256 { get; init; }

    /// <summary>Optional presigned download URL when requested and supported by the blob provider.</summary>
    public Uri? DownloadUrl { get; init; }
}
