// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Blobs;
using Headless.Checks;
using Headless.Tabular.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Tabular.Export;

/// <summary>
/// Streams CSV and <c>.xlsx</c> exports into <see cref="IBlobStorage" /> with optional size- or row-bounded multi-part
/// splitting that repeats headers in every part and optionally mints presigned download URLs.
/// </summary>
internal sealed class TabularBlobExportService(
    ITabularWriter writer,
    IServiceProvider serviceProvider,
    IOptions<TabularImportsOptions> options,
    ILogger<TabularBlobExportService>? logger = null
) : ITabularBlobExportService
{
    private readonly ILogger<TabularBlobExportService> _logger = logger
        ?? NullLogger<TabularBlobExportService>.Instance;

    public async ValueTask<TabularExportResult> ExportToBlobsAsync(
        TabularBlobExportRequest request,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrWhiteSpace(request.Container);
        Argument.IsNotNullOrWhiteSpace(request.PathPrefix);
        Argument.IsNotNull(columns);
        Argument.IsNotNull(rows);

        if (request.MaxPartBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxPartBytes must be positive when specified.");
        }

        if (request.MaxRowsPerPart is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxRowsPerPart must be positive when specified.");
        }

        if (request.PresignedDownloadExpiry is { } presignExpiry && presignExpiry <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "PresignedDownloadExpiry must be positive when specified."
            );
        }

        var extension = _ExtensionFor(request.Format);
        var contentType = _ContentTypeFor(request.Format);
        var isMultiPart = request.MaxPartBytes is not null || request.MaxRowsPerPart is not null;
        var trimmedPrefix = _ValidatePathPrefixAndLocation(
            request.Container,
            request.PathPrefix,
            isMultiPart,
            extension
        );
        var validatedDownloadName = _ValidateDownloadFileName(
            request.DownloadFileName,
            isMultiPart,
            extension,
            contentType
        );

        var blobStorage = _ResolveBlobStorage();
        var writeOptions = request.WriteOptions ?? new TabularWriteOptions();
        var uploadedLocations = new List<BlobLocation>();

        try
        {
            if (!isMultiPart)
            {
                var part = await _WriteAndUploadSinglePartAsync(
                        blobStorage,
                        request,
                        trimmedPrefix,
                        validatedDownloadName,
                        columns,
                        rows,
                        writeOptions,
                        partNumber: 1,
                        isMultiPart: false,
                        extension,
                        contentType,
                        uploadedLocations,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return new TabularExportResult
                {
                    Format = request.Format,
                    TotalRows = part.RowCount,
                    TotalBytes = part.ByteLength,
                    Parts = [part],
                };
            }

            var parts = new List<TabularExportPart>();
            var currentBatch = new List<IReadOnlyList<TabularCellValue>>();
            long estimatedBytes = _EstimateHeaderBytes(columns);
            var partNumber = 0;
            var totalRows = 0;
            long totalBytes = 0;

            await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                var rowBytes = _EstimateRowBytes(row, request.Format);

                var exceedsRowBudget = request.MaxRowsPerPart is { } maxRows && currentBatch.Count >= maxRows;
                var exceedsByteBudget =
                    request.MaxPartBytes is { } maxBytes
                    && currentBatch.Count > 0
                    && estimatedBytes + rowBytes > maxBytes;

                if (exceedsRowBudget || exceedsByteBudget)
                {
                    partNumber++;
                    var uploaded = await _WriteAndUploadBatchPartAsync(
                            blobStorage,
                            request,
                            trimmedPrefix,
                            validatedDownloadName,
                            columns,
                            currentBatch,
                            writeOptions,
                            partNumber,
                            extension,
                            contentType,
                            uploadedLocations,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    parts.Add(uploaded);
                    totalRows += uploaded.RowCount;
                    totalBytes += uploaded.ByteLength;
                    currentBatch.Clear();
                    estimatedBytes = _EstimateHeaderBytes(columns);
                }

                currentBatch.Add(row);
                estimatedBytes += rowBytes;
            }

            if (currentBatch.Count > 0 || parts.Count == 0)
            {
                partNumber++;
                var uploaded = await _WriteAndUploadBatchPartAsync(
                        blobStorage,
                        request,
                        trimmedPrefix,
                        validatedDownloadName,
                        columns,
                        currentBatch,
                        writeOptions,
                        partNumber,
                        extension,
                        contentType,
                        uploadedLocations,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                parts.Add(uploaded);
                totalRows += uploaded.RowCount;
                totalBytes += uploaded.ByteLength;
            }

            return new TabularExportResult
            {
                Format = request.Format,
                TotalRows = totalRows,
                TotalBytes = totalBytes,
                Parts = parts,
            };
        }
        catch
        {
            await _TryDeleteUploadedBlobsAsync(blobStorage, uploadedLocations).ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<TabularExportPart> _WriteAndUploadSinglePartAsync(
        IBlobStorage blobStorage,
        TabularBlobExportRequest request,
        string trimmedPrefix,
        string? validatedDownloadName,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions writeOptions,
        int partNumber,
        bool isMultiPart,
        string extension,
        string contentType,
        List<BlobLocation> uploadedLocations,
        CancellationToken cancellationToken
    )
    {
        var rowCount = 0;
        var tempPath = Path.Combine(Path.GetTempPath(), $"headless-tabular-export-{Guid.NewGuid():N}.{extension}");
        try
        {
            await using var fileStream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 65_536,
                FileOptions.Asynchronous
            );

            await writer
                .WriteAsync(
                    fileStream,
                    request.Format,
                    columns,
                    _CountRowsAsync(rows, () => rowCount++, cancellationToken),
                    writeOptions,
                    cancellationToken
                )
                .ConfigureAwait(false);

            await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            var byteLength = fileStream.Length;
            fileStream.Position = 0;
            var sha256 = await _ComputeSha256HexAsync(fileStream, cancellationToken).ConfigureAwait(false);
            fileStream.Position = 0;

            return await _UploadAndPresignAsync(
                    blobStorage,
                    request,
                    trimmedPrefix,
                    validatedDownloadName,
                    fileStream,
                    partNumber,
                    isMultiPart,
                    rowCount,
                    byteLength,
                    sha256,
                    extension,
                    contentType,
                    uploadedLocations,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private async ValueTask<TabularExportPart> _WriteAndUploadBatchPartAsync(
        IBlobStorage blobStorage,
        TabularBlobExportRequest request,
        string trimmedPrefix,
        string? validatedDownloadName,
        IReadOnlyList<TabularColumn> columns,
        List<IReadOnlyList<TabularCellValue>> batch,
        TabularWriteOptions writeOptions,
        int partNumber,
        string extension,
        string contentType,
        List<BlobLocation> uploadedLocations,
        CancellationToken cancellationToken
    )
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"headless-tabular-export-{Guid.NewGuid():N}.{extension}");
        try
        {
            await using var fileStream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 65_536,
                FileOptions.Asynchronous
            );

            await writer
                .WriteAsync(fileStream, request.Format, columns, batch, writeOptions, cancellationToken)
                .ConfigureAwait(false);

            await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            var byteLength = fileStream.Length;
            fileStream.Position = 0;
            var sha256 = await _ComputeSha256HexAsync(fileStream, cancellationToken).ConfigureAwait(false);
            fileStream.Position = 0;

            return await _UploadAndPresignAsync(
                    blobStorage,
                    request,
                    trimmedPrefix,
                    validatedDownloadName,
                    fileStream,
                    partNumber,
                    isMultiPart: true,
                    batch.Count,
                    byteLength,
                    sha256,
                    extension,
                    contentType,
                    uploadedLocations,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static async ValueTask<TabularExportPart> _UploadAndPresignAsync(
        IBlobStorage blobStorage,
        TabularBlobExportRequest request,
        string trimmedPrefix,
        string? validatedDownloadName,
        Stream content,
        int partNumber,
        bool isMultiPart,
        int rowCount,
        long byteLength,
        string sha256,
        string extension,
        string contentType,
        List<BlobLocation> uploadedLocations,
        CancellationToken cancellationToken
    )
    {
        var blobPath = _BuildBlobPath(trimmedPrefix, partNumber, isMultiPart, extension);
        var location = new BlobLocation(request.Container, blobPath);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.Metadata is not null)
        {
            foreach (var kv in request.Metadata)
            {
                metadata[kv.Key] = kv.Value;
            }
        }

        metadata["sha256"] = sha256;
        metadata["part"] = partNumber.ToString(CultureInfo.InvariantCulture);
        metadata["rows"] = rowCount.ToString(CultureInfo.InvariantCulture);

        await blobStorage
            .UploadAsync(location, content, contentType, metadata, cancellationToken)
            .ConfigureAwait(false);
        uploadedLocations.Add(location);

        Uri? downloadUrl = null;
        if (request.PresignedDownloadExpiry is { } expiry && blobStorage is IPresignedUrlBlobStorage presigned)
        {
            PresignedDownloadOptions? downloadOptions = null;
            if (validatedDownloadName is not null)
            {
                var fileName = _BuildDownloadFileName(validatedDownloadName, partNumber, isMultiPart, extension);
                downloadOptions = new PresignedDownloadOptions { FileName = fileName, ContentType = contentType };
            }

            downloadUrl = await presigned
                .GetPresignedDownloadUrlAsync(location, expiry, downloadOptions, cancellationToken)
                .ConfigureAwait(false);
        }

        return new TabularExportPart
        {
            PartNumber = partNumber,
            Location = location,
            RowCount = rowCount,
            ByteLength = byteLength,
            ContentSha256 = sha256,
            DownloadUrl = downloadUrl,
        };
    }

    private async ValueTask _TryDeleteUploadedBlobsAsync(IBlobStorage blobStorage, List<BlobLocation> uploadedLocations)
    {
        foreach (var location in uploadedLocations)
        {
            try
            {
                await blobStorage.DeleteAsync(location, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TabularLog.FailedToDeleteOrphanedExportBlob(_logger, location.Container, location.Path, ex);
            }
        }
    }

    private static string _ValidatePathPrefixAndLocation(
        string container,
        string pathPrefix,
        bool isMultiPart,
        string extension
    )
    {
        var trimmedPrefix = pathPrefix.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmedPrefix))
        {
            throw new ArgumentException("PathPrefix must contain a non-empty blob path segment.", nameof(pathPrefix));
        }

        // Validate both the raw prefix (catching trailing ".." segments before suffixing) and the rendered probe path.
        _ = new BlobLocation(container, trimmedPrefix);
        var probePath = _BuildBlobPath(trimmedPrefix, partNumber: 1, isMultiPart, extension);
        _ = new BlobLocation(container, probePath);

        return trimmedPrefix;
    }

    private static string? _ValidateDownloadFileName(
        string? downloadFileName,
        bool isMultiPart,
        string extension,
        string contentType
    )
    {
        if (downloadFileName is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(downloadFileName))
        {
            throw new ArgumentException("DownloadFileName must not be empty or whitespace.", nameof(downloadFileName));
        }

        if (
            downloadFileName.Contains('/', StringComparison.Ordinal)
            || downloadFileName.Contains('\\', StringComparison.Ordinal)
        )
        {
            throw new ArgumentException(
                "DownloadFileName must not contain directory separators.",
                nameof(downloadFileName)
            );
        }

        var stem = Path.GetFileNameWithoutExtension(downloadFileName);
        if (
            string.IsNullOrWhiteSpace(stem)
            || string.Equals(downloadFileName, ".", StringComparison.Ordinal)
            || string.Equals(downloadFileName, "..", StringComparison.Ordinal)
        )
        {
            throw new ArgumentException("DownloadFileName must include a file name stem.", nameof(downloadFileName));
        }

        // Validate the raw name first so control characters in an extension stripped by multi-part naming are caught.
        _ = new PresignedDownloadOptions { FileName = downloadFileName, ContentType = contentType };

        var probeName = _BuildDownloadFileName(downloadFileName, partNumber: 1, isMultiPart, extension);
        _ = new PresignedDownloadOptions { FileName = probeName, ContentType = contentType };

        return downloadFileName;
    }

    private static string _BuildBlobPath(string trimmedPrefix, int partNumber, bool isMultiPart, string extension)
    {
        var suffix = $".{extension}";
        if (!isMultiPart)
        {
            return trimmedPrefix.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                ? trimmedPrefix
                : $"{trimmedPrefix}{suffix}";
        }

        var basePrefix =
            trimmedPrefix.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && trimmedPrefix.Length > suffix.Length
            && trimmedPrefix[^(suffix.Length + 1)] != '/'
                ? trimmedPrefix[..^suffix.Length]
                : trimmedPrefix;

        return $"{basePrefix}-part-{partNumber.ToString("D4", CultureInfo.InvariantCulture)}{suffix}";
    }

    private static string _BuildDownloadFileName(
        string downloadFileName,
        int partNumber,
        bool isMultiPart,
        string extension
    ) =>
        isMultiPart
            ? $"{Path.GetFileNameWithoutExtension(downloadFileName)}-part-{partNumber.ToString("D4", CultureInfo.InvariantCulture)}.{extension}"
            : downloadFileName;

    private IBlobStorage _ResolveBlobStorage()
    {
        var storeName = options.Value.BlobStoreName;
        if (!string.IsNullOrWhiteSpace(storeName))
        {
            return serviceProvider.GetRequiredKeyedService<IBlobStorage>(storeName);
        }

        return serviceProvider.GetRequiredService<IBlobStorage>();
    }

    private static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> _CountRowsAsync(
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> source,
        Action onRow,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await foreach (var row in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            onRow();
            yield return row;
        }
    }

    private static async ValueTask<string> _ComputeSha256HexAsync(Stream stream, CancellationToken cancellationToken)
    {
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static long _EstimateHeaderBytes(IReadOnlyList<TabularColumn> columns)
    {
        long total = 16;
        for (var i = 0; i < columns.Count; i++)
        {
            total += columns[i].EffectiveHeader.Length + 2;
        }

        return total;
    }

    private static long _EstimateRowBytes(IReadOnlyList<TabularCellValue> row, TabularFormat format)
    {
        long total = format == TabularFormat.Xlsx ? 32 : 4;
        for (var i = 0; i < row.Count; i++)
        {
            var cell = row[i];
            total += cell.Kind switch
            {
                TabularCellKind.Null => 1,
                TabularCellKind.Text => (cell.TextValue?.Length ?? 0) + 4,
                TabularCellKind.Integer => 12,
                TabularCellKind.Decimal => 16,
                TabularCellKind.Double => 16,
                TabularCellKind.Boolean => 6,
                TabularCellKind.DateOnly => 12,
                TabularCellKind.DateTime => 28,
                TabularCellKind.DateTimeOffset => 32,
                TabularCellKind.Formula => (cell.FormulaValue?.Length ?? 0) + 8,
                _ => 4,
            };
        }

        return format == TabularFormat.Xlsx ? Math.Max(16, total / 3) : total;
    }

    private static string _ExtensionFor(TabularFormat format) =>
        format switch
        {
            TabularFormat.Csv => "csv",
            TabularFormat.Xlsx => "xlsx",
            _ => throw new TabularException(TabularErrors.TabularUnsupportedFormat(format.ToString())),
        };

    private static string _ContentTypeFor(TabularFormat format) =>
        format switch
        {
            TabularFormat.Csv => "text/csv; charset=utf-8",
            TabularFormat.Xlsx => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            _ => "application/octet-stream",
        };
}
