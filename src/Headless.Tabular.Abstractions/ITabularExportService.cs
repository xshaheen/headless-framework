// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;

namespace Headless.Tabular;

/// <summary>Streams CSV and <c>.xlsx</c> exports to HTTP/arbitrary streams or to <see cref="IBlobStorage" /> with optional multi-part splitting.</summary>
[PublicAPI]
public interface ITabularExportService
{
    /// <summary>Streams rows directly into <paramref name="destination" /> (such as an HTTP response body).</summary>
    ValueTask ExportToStreamAsync(
        Stream destination,
        TabularFormat format,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions? options = null,
        CancellationToken cancellationToken = default
    );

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

    /// <summary>Optional download file name passed to presigned URL options (base name; part suffix appended for multi-part exports).</summary>
    public string? DownloadFileName { get; init; }

    /// <summary>Optional blob metadata attached to every uploaded part.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>One uploaded file produced by <see cref="ITabularExportService.ExportToBlobsAsync" />.</summary>
[PublicAPI]
public sealed record TabularExportPart
{
    /// <summary>1-based part number.</summary>
    public required int PartNumber { get; init; }

    /// <summary>Location of the uploaded blob.</summary>
    public required BlobLocation Location { get; init; }

    /// <summary>Number of data rows written into this part (excluding header).</summary>
    public required int RowCount { get; init; }

    /// <summary>Size of the uploaded part in bytes.</summary>
    public required long ByteLength { get; init; }

    /// <summary>Lowercase hex SHA-256 digest of the uploaded part.</summary>
    public required string ContentSha256 { get; init; }

    /// <summary>Presigned download URL when requested and supported by the blob provider; otherwise <see langword="null" />.</summary>
    public Uri? DownloadUrl { get; init; }
}

/// <summary>Summary of a completed blob export across one or more parts.</summary>
[PublicAPI]
public sealed record TabularExportResult
{
    /// <summary>Output format produced.</summary>
    public required TabularFormat Format { get; init; }

    /// <summary>Total data rows written across all parts.</summary>
    public required int TotalRows { get; init; }

    /// <summary>Total bytes uploaded across all parts.</summary>
    public required long TotalBytes { get; init; }

    /// <summary>Ordered list of uploaded parts.</summary>
    public required IReadOnlyList<TabularExportPart> Parts { get; init; }
}
