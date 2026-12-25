// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Cryptography;
using Headless.Blobs;
using Headless.Checks;
using Headless.Context;
using Headless.Hosting;
using Headless.IO;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Tabular.Pipeline;

/// <summary>
/// Implements the preview-then-confirm tabular import pipeline over <see cref="IBlobStorage" />,
/// <see cref="ITabularImportStore" />, <see cref="ITabularReader" />, and Jobs / Messaging outbox confirm execution.
/// </summary>
internal sealed class TabularImportPipeline(
    ITabularImportStore store,
    ITabularReader reader,
    TabularImportHandlerRegistry handlers,
    TabularRequestResolver resolver,
    IServiceProvider serviceProvider,
    IServiceScopeFactory scopeFactory,
    IHostIdentityAccessor hostIdentity,
    ILogger<TabularImportPipeline> logger
) : ITabularImportPipeline
{
    public async ValueTask<TabularImportRun> StageAsync(
        TabularImportStageRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        TabularRequestResolver.ValidateImportType(request.ImportType);
        Argument.IsNotNullOrWhiteSpace(request.FileName);
        Argument.IsNotNull(request.Content);
        Argument.CanRead(request.Content);

        // Verify a handler is registered for this import type before uploading bytes.
        _ = handlers.GetRequired(request.ImportType);

        var options = resolver.CurrentOptions;
        var tenantId = resolver.ResolveTenantId();
        var importId = string.IsNullOrWhiteSpace(request.ImportId)
            ? Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture)
            : request.ImportId;

        TabularRequestResolver.ValidatePortableKeyText(
            importId,
            TabularImportFieldLimits.ImportIdMaxLength,
            allowEmpty: false,
            nameof(request.ImportId)
        );

        if (request.OwnerId is not null)
        {
            TabularRequestResolver.ValidatePortableKeyText(
                request.OwnerId,
                TabularImportFieldLimits.OwnerIdMaxLength,
                allowEmpty: true,
                nameof(request.OwnerId)
            );
        }

        var previewTtl = resolver.ResolvePreviewTtl(request.PreviewTtl);
        var extension = request.Format switch
        {
            TabularFormat.Csv => "csv",
            TabularFormat.Xlsx => "xlsx",
            _ => throw new TabularException(TabularErrors.TabularUnsupportedFormat(request.Format.ToString())),
        };

        var blobStorage = _ResolveBlobStorage(options);
        var prefix = string.IsNullOrWhiteSpace(options.StagingPrefix)
            ? string.Empty
            : $"{options.StagingPrefix.Trim('/')}/";
        var blobPath = $"{prefix}{importId}.{extension}";
        var location = new BlobLocation(options.StagingContainer, blobPath);

        // Copy through SizeLimitedReadStream into a temporary file to compute SHA-256 and exact byte count cleanly
        // without buffering multi-megabyte uploads in managed memory.
        var tempPath = Path.Combine(Path.GetTempPath(), $"headless-tabular-stage-{Guid.NewGuid():N}.{extension}");
        string sha256;
        long byteLength;

        try
        {
            await using var tempStream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 65_536,
                FileOptions.Asynchronous
            );

            try
            {
                await using var limited = new SizeLimitedReadStream(
                    request.Content,
                    resolver.CurrentFormatOptions.Limits.MaxBytes,
                    leaveOpen: true
                );
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[65_536];
                long total = 0;

                while (true)
                {
                    var read = await limited.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    hasher.AppendData(buffer, 0, read);
                    await tempStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    total += read;
                }

                byteLength = total;
                sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
            catch (StreamSizeLimitExceededException ex)
            {
                throw new TabularException(
                    TabularErrors.TabularByteLimitExceeded(resolver.CurrentFormatOptions.Limits.MaxBytes),
                    ex
                );
            }

            await tempStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            tempStream.Position = 0;

            var contentType =
                request.Format == TabularFormat.Csv
                    ? "text/csv; charset=utf-8"
                    : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["import-id"] = importId,
                ["import-type"] = request.ImportType,
                ["sha256"] = sha256,
            };
            if (!string.IsNullOrWhiteSpace(request.OwnerId))
            {
                metadata["owner-id"] = request.OwnerId;
            }

            await blobStorage
                .UploadAsync(location, tempStream, contentType, metadata, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        var insert = new TabularImportStageInsert
        {
            Key = new TabularImportRunKey(tenantId, importId),
            ImportType = request.ImportType,
            Format = request.Format,
            StagedBlob = location,
            FileName = request.FileName,
            ContentSha256 = sha256,
            ByteLength = byteLength,
            OwnerId = request.OwnerId,
            CultureName = request.Culture.Name,
            ReadOptions = new TabularImportStoredOptions
            {
                CodePage = request.CodePage,
                Delimiter = request.Delimiter,
                SheetName = request.SheetName,
                SheetIndex = request.SheetIndex,
                HasHeaderRow = request.HasHeaderRow,
                TrimWhitespace = request.TrimWhitespace,
            },
            PreviewTtl = previewTtl,
        };

        try
        {
            return await store.InsertStagedAsync(insert, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Clean up the orphaned staged blob if ledger insertion failed before ownership passed.
            await _TryDeleteBlobBestEffortAsync(blobStorage, location).ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<TabularImportPreview> PreviewAsync(
        string importId,
        TabularImportPreviewRequest? request = null,
        CancellationToken cancellationToken = default
    )
    {
        var key = resolver.ResolveKey(importId);
        var stored = await store.GetWithOptionsAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new TabularException(TabularImportsErrors.TabularImportNotFound(importId));

        var run = stored.Run;
        if (run.Status == TabularImportStatus.Expired)
        {
            throw new TabularException(TabularImportsErrors.TabularImportExpired(importId));
        }

        if (run.Status is not (TabularImportStatus.Staged or TabularImportStatus.Previewed))
        {
            throw new TabularException(TabularImportsErrors.TabularImportInvalidState(importId, run.Status.ToString()));
        }

        var adapter = handlers.GetRequired(run.ImportType);
        var options = resolver.CurrentOptions;
        var blobStorage = _ResolveBlobStorage(options);

        await using var download = await blobStorage
            .OpenReadStreamAsync(run.StagedBlob, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new TabularException(TabularImportsErrors.TabularImportBlobMissing(importId));

        var culture = _ResolveCulture(run.CultureName);
        var includeCellValues = request?.IncludeCellValues ?? false;
        var readOptions = _BuildReadOptions(
            stored.ReadOptions,
            culture,
            resolver.CurrentFormatOptions.Limits,
            includeCellValues
        );
        var maxErrors = request?.MaxErrors ?? options.DefaultMaxPreviewErrors;
        var maxSampleRows = Math.Max(0, request?.MaxSampleRows ?? 50);

        await using var rowReader = await reader
            .OpenAsync(download.Stream, run.Format, readOptions, cancellationToken)
            .ConfigureAwait(false);

        using var scope = scopeFactory.CreateScope();
        var previewResult = await adapter
            .PreviewAsync(
                rowReader,
                culture,
                options.ChunkSize,
                maxErrors,
                maxSampleRows,
                includeCellValues,
                scope.ServiceProvider,
                cancellationToken
            )
            .ConfigureAwait(false);

        var updatedRun = await store
            .RecordPreviewAsync(
                key,
                new TabularImportPreviewUpdate
                {
                    TotalRows = previewResult.TotalRows,
                    PreviewNewCount = previewResult.NewCount,
                    PreviewUpdateCount = previewResult.UpdateCount,
                    PreviewSkipCount = previewResult.SkipCount,
                    PreviewInvalidCount = previewResult.InvalidCount,
                    PreviewErrorCount = previewResult.ErrorCount,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return new TabularImportPreview
        {
            Run = updatedRun,
            Headers = rowReader.Headers,
            SampleRows = previewResult.SampleRows,
            Errors = previewResult.Errors,
            ErrorsTruncated = previewResult.ErrorsTruncated,
        };
    }

    public ValueTask<TabularImportConfirmResult> ConfirmAsync(
        string importId,
        TabularImportConfirmRequest request,
        CancellationToken cancellationToken = default
    ) => _ConfirmCoreAsync(unitOfWork: null, importId, request, cancellationToken);

    public ValueTask<TabularImportConfirmResult> ConfirmAsync(
        IUnitOfWork unitOfWork,
        string importId,
        TabularImportConfirmRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        return _ConfirmCoreAsync(unitOfWork, importId, request, cancellationToken);
    }

    private async ValueTask<TabularImportConfirmResult> _ConfirmCoreAsync(
        IUnitOfWork? unitOfWork,
        string importId,
        TabularImportConfirmRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        var key = resolver.ResolveKey(importId);
        var normalizedSha = TabularRequestResolver.NormalizeAndValidateSha256(
            request.ExpectedContentSha256,
            nameof(request.ExpectedContentSha256)
        );
        var mode = request.Mode ?? resolver.CurrentOptions.DefaultConfirmMode;

        if (unitOfWork is not null && mode == TabularConfirmMode.Inline)
        {
            throw new InvalidOperationException(
                "Enlisted confirmation supports TabularConfirmMode.Job or TabularConfirmMode.Outbox. Use ConfirmAsync without a unit of work for inline execution."
            );
        }

        var transition = await store
            .TryBeginConfirmAsync(unitOfWork, key, normalizedSha, mode, request.AllowInvalidRows, cancellationToken)
            .ConfigureAwait(false);

        if (!transition.NewlyConfirmed)
        {
            return new TabularImportConfirmResult { Run = transition.Run, NewlyConfirmed = false };
        }

        var args = new TabularImportConfirmArgs(key.TenantId, key.ImportId);

        switch (mode)
        {
            case TabularConfirmMode.Inline:
            {
                var finalRun = await ExecuteConfirmAsync(importId, cancellationToken).ConfigureAwait(false);
                return new TabularImportConfirmResult { Run = finalRun, NewlyConfirmed = true };
            }

            case TabularConfirmMode.Job:
            {
                Guid jobId;
                if (unitOfWork is not null)
                {
                    jobId = await unitOfWork
                        .Jobs.EnqueueAsync(
                            args,
                            new JobOptions
                            {
                                IdempotencyKey = $"tabular-confirm:{key.TenantId}:{key.ImportId}",
                                IdempotencyTtl = resolver.CurrentOptions.MaxPreviewTtl,
                                TenantId = string.IsNullOrEmpty(key.TenantId) ? null : key.TenantId,
                                Description = $"tabular.import-confirm:{key.ImportId}",
                            },
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    var scheduler = serviceProvider.GetService<IJobScheduler>()
                        ?? throw new InvalidOperationException(
                            "TabularConfirmMode.Job requires Headless.Jobs (AddHeadlessJobs and tabular.UseJobsConfirm())."
                        );

                    jobId = await scheduler
                        .EnqueueAsync(
                            args,
                            new JobOptions
                            {
                                IdempotencyKey = $"tabular-confirm:{key.TenantId}:{key.ImportId}",
                                IdempotencyTtl = resolver.CurrentOptions.MaxPreviewTtl,
                                TenantId = string.IsNullOrEmpty(key.TenantId) ? null : key.TenantId,
                                Description = $"tabular.import-confirm:{key.ImportId}",
                            },
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }

                return new TabularImportConfirmResult
                {
                    Run = transition.Run,
                    NewlyConfirmed = true,
                    JobId = jobId,
                };
            }

            case TabularConfirmMode.Outbox:
            {
                PublishReceipt receipt;
                var messageId = $"tabular-confirm:{key.TenantId}:{key.ImportId}";

                if (unitOfWork is not null)
                {
                    receipt = await unitOfWork
                        .Outbox.EnqueueAsync(
                            args,
                            new OutboxOptions
                            {
                                MessageId = messageId,
                                TenantId = string.IsNullOrEmpty(key.TenantId) ? null : key.TenantId,
                            },
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    var queue = serviceProvider.GetService<IQueue>()
                        ?? throw new InvalidOperationException(
                            "TabularConfirmMode.Outbox requires Headless.Messaging (AddHeadlessMessaging and tabular.UseOutboxConfirm())."
                        );

                    receipt = await queue
                        .EnqueueAsync(
                            args,
                            new QueueOptions
                            {
                                MessageId = messageId,
                                TenantId = string.IsNullOrEmpty(key.TenantId) ? null : key.TenantId,
                            },
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }

                return new TabularImportConfirmResult
                {
                    Run = transition.Run,
                    NewlyConfirmed = true,
                    MessageId = receipt.MessageId,
                };
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(request), mode, "Unsupported confirm mode.");
        }
    }

    public async ValueTask<TabularImportRun> ExecuteConfirmAsync(
        string importId,
        CancellationToken cancellationToken = default
    )
    {
        var key = resolver.ResolveKey(importId);
        var options = resolver.CurrentOptions;
        var holder = hostIdentity.HostName;

        var acquisition = await store
            .AcquireConfirmLeaseAsync(key, holder, options.ConfirmLeaseDuration, cancellationToken)
            .ConfigureAwait(false);

        if (acquisition.Status == TabularConfirmLeaseStatus.AlreadyTerminal)
        {
            return acquisition.StoredRun!.Run;
        }

        if (acquisition.Status == TabularConfirmLeaseStatus.Held)
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(importId));
        }

        var stored = acquisition.StoredRun!;
        var run = stored.Run;
        var leaseGeneration = acquisition.LeaseGeneration!.Value;
        var adapter = handlers.GetRequired(run.ImportType);
        var blobStorage = _ResolveBlobStorage(options);

        try
        {
            await using var download = await blobStorage
                .OpenReadStreamAsync(run.StagedBlob, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new TabularException(TabularImportsErrors.TabularImportBlobMissing(importId));

            var culture = _ResolveCulture(run.CultureName);
            var readOptions = _BuildReadOptions(
                stored.ReadOptions,
                culture,
                resolver.CurrentFormatOptions.Limits,
                includeCellValues: false
            );

            await using var rowReader = await reader
                .OpenAsync(download.Stream, run.Format, readOptions, cancellationToken)
                .ConfigureAwait(false);

            using var scope = scopeFactory.CreateScope();
            await adapter
                .ExecuteConfirmAsync(
                    run,
                    leaseGeneration,
                    rowReader,
                    culture,
                    options.ChunkSize,
                    (uow, checkpoint, ct) =>
                        _RecordCheckpointAsync(uow, key, checkpoint, options.ConfirmLeaseDuration, ct),
                    scope.ServiceProvider,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var blobDeleted = false;
            if (options.DeleteStagedBlobOnComplete)
            {
                blobDeleted = await _TryDeleteBlobBestEffortAsync(blobStorage, run.StagedBlob).ConfigureAwait(false);
            }

            return await store
                .CompleteConfirmAsync(key, leaseGeneration, blobDeleted, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Leave the run in Confirming with its lease to expire naturally so a later retry resumes from LastCommittedRow.
            throw;
        }
        catch (TabularException ex)
            when (string.Equals(
                    ex.Code,
                    TabularImportsErrors.Codes.TabularImportLeaseConflict,
                    StringComparison.Ordinal
                )
            )
        {
            // Another worker already took over the lease; do not overwrite its state.
            throw;
        }
        catch (TabularException ex)
        {
            await _TryFailSafelyAsync(key, leaseGeneration, ex.Code, ex.Message).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            // Non-tabular exceptions (e.g., transient DB outage or simulated crash) leave Confirming resumable if
            // lease expires; only coded TabularException marks terminal Failed unless callers choose otherwise.
            TabularLog.ConfirmChunkFailed(logger, key.ImportId, ex);
            throw;
        }
    }

    public ValueTask<bool> CancelAsync(string importId, CancellationToken cancellationToken = default)
    {
        var key = resolver.ResolveKey(importId);
        return store.CancelAsync(key, cancellationToken);
    }

    private async ValueTask _RecordCheckpointAsync(
        IUnitOfWork? unitOfWork,
        TabularImportRunKey key,
        TabularImportCheckpoint checkpoint,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await store
                .RecordChunkCheckpointAsync(unitOfWork, checkpoint, leaseDuration, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TabularException ex)
            when (unitOfWork is null
                && string.Equals(
                    ex.Code,
                    TabularImportsErrors.Codes.TabularImportLeaseConflict,
                    StringComparison.Ordinal
                )
            )
        {
            // A handler that recorded the checkpoint through unit.Tabular leaves the chunk unmarked, so this second
            // write is refused although the chunk is stored. After a real takeover the next fenced write still fails.
            var current = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (current?.Progress.LastCommittedRow != checkpoint.LastCommittedRow)
            {
                throw;
            }
        }
    }

    private async ValueTask _TryFailSafelyAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        string code,
        string message
    )
    {
        try
        {
            await store
                .FailConfirmAsync(key, leaseGeneration, code, message, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TabularLog.FailedToRecordTerminalFailure(logger, key.ImportId, ex);
        }
    }

    private IBlobStorage _ResolveBlobStorage(TabularImportsOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BlobStoreName))
        {
            return serviceProvider.GetRequiredKeyedService<IBlobStorage>(options.BlobStoreName);
        }

        return serviceProvider.GetRequiredService<IBlobStorage>();
    }

    private async ValueTask<bool> _TryDeleteBlobBestEffortAsync(IBlobStorage blobStorage, BlobLocation location)
    {
        try
        {
            await blobStorage.DeleteAsync(location, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            TabularLog.FailedToDeleteStagedBlob(logger, location.Container, location.Path, ex);
            return false;
        }
    }

    private static CultureInfo _ResolveCulture(string cultureName) =>
        string.IsNullOrEmpty(cultureName) ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(cultureName);

    private static TabularReadOptions _BuildReadOptions(
        TabularImportStoredOptions stored,
        CultureInfo culture,
        TabularLimitsOptions limits,
        bool includeCellValues
    ) =>
        new()
        {
            Culture = culture,
            CodePage = stored.CodePage,
            Delimiter = stored.Delimiter,
            SheetName = stored.SheetName,
            SheetIndex = stored.SheetIndex,
            HasHeaderRow = stored.HasHeaderRow,
            TrimWhitespace = stored.TrimWhitespace,
            Limits = limits,
            IncludeCellValues = includeCellValues,
        };
}

internal static partial class TabularLog
{
    [LoggerMessage(
        EventId = 8101,
        Level = LogLevel.Warning,
        Message = "Tabular import '{ImportId}' failed while executing chunks; lease remains resumable after expiry."
    )]
    public static partial void ConfirmChunkFailed(ILogger logger, string importId, Exception exception);

    [LoggerMessage(
        EventId = 8102,
        Level = LogLevel.Warning,
        Message = "Failed to record terminal failure state for tabular import '{ImportId}'."
    )]
    public static partial void FailedToRecordTerminalFailure(ILogger logger, string importId, Exception exception);

    [LoggerMessage(
        EventId = 8103,
        Level = LogLevel.Warning,
        Message = "Failed to delete staged tabular blob '{Container}/{Path}'; sweep will retry."
    )]
    public static partial void FailedToDeleteStagedBlob(
        ILogger logger,
        string container,
        string path,
        Exception exception
    );

    [LoggerMessage(
        EventId = 8104,
        Level = LogLevel.Warning,
        Message = "Background tabular import expiry sweep failed."
    )]
    public static partial void BackgroundSweepFailed(ILogger logger, Exception exception);
}
