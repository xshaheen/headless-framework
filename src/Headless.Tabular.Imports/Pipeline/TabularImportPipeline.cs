// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Headless.Blobs;
using Headless.Checks;
using Headless.Context;
using Headless.Hosting;
using Headless.IO;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Tabular.Csv;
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
    // JobContract enforces [1s, 30d] on IdempotencyTtl, but those limits are internal to Headless.Jobs.
    private static readonly TimeSpan _MinJobIdempotencyTtl = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _MaxJobIdempotencyTtl = TimeSpan.FromDays(30);

    public async ValueTask<TabularImportRun> StageAsync(
        TabularImportStageRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        TabularRequestResolver.ValidateImportType(request.ImportType);
        Argument.IsNotNullOrWhiteSpace(request.FileName);
        TabularRequestResolver.ValidatePortableText(
            request.FileName,
            TabularImportFieldLimits.FileNameMaxLength,
            nameof(request.FileName)
        );
        Argument.IsNotNull(request.Culture);
        TabularRequestResolver.ValidatePortableText(
            request.Culture.Name,
            TabularImportFieldLimits.CultureNameMaxLength,
            nameof(request.Culture)
        );
        Argument.IsNotNull(request.Content);
        Argument.CanRead(request.Content);

        // Verify a handler is registered for this import type before uploading bytes.
        if (!handlers.Contains(request.ImportType))
        {
            throw new TabularException(TabularImportsErrors.TabularImportHandlerNotFound(request.ImportType));
        }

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

        _ = CsvDelimiter.ParseOptional(request.Delimiter, nameof(request.Delimiter));
        Argument.IsInEnum(request.QuoteMode, paramName: nameof(TabularImportStageRequest.QuoteMode));

        var previewTtl = resolver.ResolvePreviewTtl(request.PreviewTtl);
        var extension = request.Format switch
        {
            TabularFormat.Csv => "csv",
            TabularFormat.Xlsx => "xlsx",
            _ => throw new TabularException(TabularErrors.TabularUnsupportedFormat(request.Format.ToString())),
        };

        var blobStorage = _ResolveBlobStorage(options);
        var trimmedPrefix = options.StagingPrefix?.Trim('/');
        var prefix = string.IsNullOrWhiteSpace(trimmedPrefix) ? string.Empty : $"{trimmedPrefix}/";
        var blobPath = $"{prefix}{Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture)}.{extension}";
        var location = new BlobLocation(options.StagingContainer, blobPath);

        // Copy through SizeLimitedReadStream into a temporary file to compute SHA-256 and exact byte count cleanly
        // without buffering multi-megabyte uploads in managed memory. Insert the Staged ledger row BEFORE uploading
        // bytes to blob storage so a crash during or after upload can never leave an unowned orphan blob.
        var tempPath = Path.Combine(Path.GetTempPath(), $"headless-tabular-stage-{Guid.NewGuid():N}.{extension}");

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

            string sha256;
            long byteLength;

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
                    QuoteMode = request.QuoteMode,
                    SheetName = request.SheetName,
                    SheetIndex = request.SheetIndex,
                    HasHeaderRow = request.HasHeaderRow,
                    TrimWhitespace = request.TrimWhitespace,
                },
                PreviewTtl = previewTtl,
            };

            var stagedRun = await store.InsertStagedAsync(insert, cancellationToken).ConfigureAwait(false);

            var contentType =
                request.Format == TabularFormat.Csv
                    ? "text/csv; charset=utf-8"
                    : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["sha256"] = sha256 };

            try
            {
                await blobStorage
                    .UploadAsync(location, tempStream, contentType, metadata, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Clean up uploaded bytes first; only delete the ledger row once blob deletion succeeds so a failed
                // delete keeps the run cancelled for the sweeper while a clean delete frees the ImportId for retry.
                var blobDeleted = await _TryDeleteBlobBestEffortAsync(blobStorage, location).ConfigureAwait(false);
                if (blobDeleted)
                {
                    if (!await _TryDeleteStagedRunBestEffortAsync(insert.Key, location).ConfigureAwait(false))
                    {
                        await _TryCancelStagedRunBestEffortAsync(insert.Key).ConfigureAwait(false);
                        await _TryMarkBlobDeletedBestEffortAsync(insert.Key).ConfigureAwait(false);
                    }
                }
                else
                {
                    await _TryCancelStagedRunBestEffortAsync(insert.Key).ConfigureAwait(false);
                }

                throw;
            }

            // Re-check the ledger row after upload: if a concurrent CancelAsync or sweep expired/cancelled the run
            // mid-upload (and potentially marked BlobDeleted = true before the bytes landed), delete the uploaded
            // blob immediately so it can never be orphaned.
            var currentRun = await store.GetAsync(insert.Key, cancellationToken).ConfigureAwait(false);
            if (currentRun is null || currentRun.Status != TabularImportStatus.Staged || currentRun.BlobDeleted)
            {
                await _TryDeleteBlobBestEffortAsync(blobStorage, location).ConfigureAwait(false);
                var status = currentRun?.Status ?? TabularImportStatus.Expired;
                if (status == TabularImportStatus.Expired)
                {
                    throw new TabularException(TabularImportsErrors.TabularImportExpired(importId));
                }

                throw new TabularException(TabularImportsErrors.TabularImportInvalidState(importId, status.ToString()));
            }

            return currentRun;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    public async ValueTask<TabularImportPreview> PreviewAsync(
        string importId,
        TabularImportPreviewRequest? request = null,
        CancellationToken cancellationToken = default
    )
    {
        if (request?.MaxErrors is { } requestedMaxErrors)
        {
            Argument.IsPositiveOrZero(requestedMaxErrors, paramName: nameof(request));
        }

        var key = resolver.ResolveKey(importId);
        var stored = await store.GetWithOptionsAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new TabularException(TabularImportsErrors.TabularImportNotFound());

        var run = stored.Run;
        if (
            run.Status == TabularImportStatus.Expired
            || (
                run.Status is TabularImportStatus.Staged or TabularImportStatus.Previewed
                && stored.StoreNow is { } storeNow
                && run.ExpiresAt <= storeNow
            )
        )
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
                    RowResults = previewResult.RowResults,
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

        if (request.ConfirmedBy is not null)
        {
            TabularRequestResolver.ValidatePortableKeyText(
                request.ConfirmedBy,
                TabularImportFieldLimits.ConfirmedByMaxLength,
                allowEmpty: true,
                nameof(request.ConfirmedBy)
            );
        }

        var metadata = TabularRequestResolver.ValidateAndCloneMetadata(request.Metadata, nameof(request.Metadata));
        var mode = request.Mode ?? resolver.CurrentOptions.DefaultConfirmMode;

        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(request), mode, "Unsupported confirm mode.");
        }

        if (unitOfWork is not null && mode == TabularConfirmMode.Inline)
        {
            throw new InvalidOperationException(
                "Enlisted confirmation supports TabularConfirmMode.Job or TabularConfirmMode.Outbox. Use ConfirmAsync without a unit of work for inline execution."
            );
        }

        var jobScheduler = unitOfWork is null && mode == TabularConfirmMode.Job ? _ResolveJobScheduler() : null;
        var queue = unitOfWork is null && mode == TabularConfirmMode.Outbox ? _ResolveQueue() : null;

        var transition = await store
            .TryBeginConfirmAsync(
                unitOfWork,
                key,
                normalizedSha,
                mode,
                request.AllowInvalidRows,
                request.ConfirmedBy,
                metadata,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!transition.NewlyConfirmed && transition.Run.Status != TabularImportStatus.Confirming)
        {
            return new TabularImportConfirmResult { Run = transition.Run, NewlyConfirmed = false };
        }

        var effectiveMode = transition.NewlyConfirmed ? mode : transition.Run.ConfirmMode ?? mode;
        var args = new TabularImportConfirmArgs(key.TenantId, key.ImportId);

        switch (effectiveMode)
        {
            case TabularConfirmMode.Inline:
            {
                if (unitOfWork is not null)
                {
                    return new TabularImportConfirmResult { Run = transition.Run, NewlyConfirmed = false };
                }

                try
                {
                    var finalRun = await ExecuteConfirmAsync(importId, cancellationToken).ConfigureAwait(false);
                    return new TabularImportConfirmResult
                    {
                        Run = finalRun,
                        NewlyConfirmed = transition.NewlyConfirmed,
                    };
                }
                catch (TabularException ex)
                    when (!transition.NewlyConfirmed
                        && string.Equals(
                            ex.Code,
                            TabularImportsErrors.Codes.TabularImportLeaseConflict,
                            StringComparison.Ordinal
                        )
                    )
                {
                    return new TabularImportConfirmResult { Run = transition.Run, NewlyConfirmed = false };
                }
            }

            case TabularConfirmMode.Job:
            {
                var jobId = await _EnqueueConfirmJobAsync(
                        unitOfWork,
                        jobScheduler,
                        key,
                        args,
                        transition.NewlyConfirmed,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return new TabularImportConfirmResult
                {
                    Run = transition.Run,
                    NewlyConfirmed = transition.NewlyConfirmed,
                    JobId = jobId,
                };
            }

            case TabularConfirmMode.Outbox:
            {
                PublishReceipt receipt;
                var messageId = _BuildConfirmDispatchKey(key);

                if (unitOfWork is not null)
                {
                    receipt = await unitOfWork
                        .Outbox.EnqueueAsync(
                            TabularImportTopics.Confirm,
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
                    var resolvedQueue = queue ?? _ResolveQueue();
                    receipt = await resolvedQueue
                        .EnqueueAsync(
                            TabularImportTopics.Confirm,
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
                    NewlyConfirmed = transition.NewlyConfirmed,
                    MessageId = receipt.MessageId,
                };
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(request), effectiveMode, "Unsupported confirm mode.");
        }
    }

    public async ValueTask<TabularImportRun> ExecuteConfirmAsync(
        string importId,
        CancellationToken cancellationToken = default
    )
    {
        var key = resolver.ResolveKey(importId);
        var options = resolver.CurrentOptions;
        var holder = _ResolveConfirmLeaseHolder();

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

        if (!handlers.TryGet(run.ImportType, out var adapter))
        {
            // This host does not register the handler; release the lease so a host that does can run it at once.
            TabularLog.ConfirmHandlerNotRegistered(logger, key.ImportId, run.ImportType);
            await _TryReleaseLeaseSafelyAsync(key, leaseGeneration).ConfigureAwait(false);
            adapter = handlers.GetRequired(run.ImportType);
        }

        TabularImportRun? completedRun = null;
        IBlobStorage blobStorage;
        List<ITabularImportExecutionHook> hooks = [];
        var settledFailed = false;
        var inCompletingHook = false;

        try
        {
            blobStorage = _ResolveBlobStorage(options);

            await using var scope = scopeFactory.CreateAsyncScope();
            hooks = _ResolveExecutionHooks(scope.ServiceProvider, adapter);

            async ValueTask executeCoreAsync(CancellationToken ct)
            {
                try
                {
                    await using var download = await blobStorage
                        .OpenReadStreamAsync(run.StagedBlob, ct)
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
                        .OpenAsync(download.Stream, run.Format, readOptions, ct)
                        .ConfigureAwait(false);

                    await adapter
                        .ExecuteConfirmAsync(
                            run,
                            leaseGeneration,
                            rowReader,
                            culture,
                            options.ChunkSize,
                            (uow, checkpoint, checkpointCt) =>
                                uow is not null
                                    ? uow.Tabular.RecordChunkCheckpointAsync(checkpoint, checkpointCt)
                                    : store.RecordChunkCheckpointAsync(
                                        unitOfWork: null,
                                        checkpoint,
                                        options.ConfirmLeaseDuration,
                                        checkpointCt
                                    ),
                            scope.ServiceProvider,
                            ct
                        )
                        .ConfigureAwait(false);

                    completedRun = await store
                        .CompleteConfirmAsync(
                            key,
                            leaseGeneration,
                            hooks.Count > 0
                                ? async (completionUnit, completingRun, completionCt) =>
                                {
                                    inCompletingHook = true;
                                    await _InvokeOnCompletingHooksAsync(
                                            hooks,
                                            completionUnit,
                                            completingRun,
                                            completionCt
                                        )
                                        .ConfigureAwait(false);
                                    inCompletingHook = false;
                                }
                                : null,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);

                    await _InvokeOnCompletedHooksAsync(hooks, completedRun).ConfigureAwait(false);
                }
                catch (TabularException ex)
                    when (!inCompletingHook
                        && !string.Equals(
                            ex.Code,
                            TabularImportsErrors.Codes.TabularImportLeaseConflict,
                            StringComparison.Ordinal
                        )
                    )
                {
                    TabularImportRun failedRun;
                    try
                    {
                        failedRun = await store
                            .FailConfirmAsync(key, leaseGeneration, ex.Code, ex.Message, CancellationToken.None)
                            .ConfigureAwait(false);
                        settledFailed = true;
                    }
                    catch
                    {
                        // The run is still Confirming, so the caller must see a failure it retries, not the coded one that says
                        // the run is settled. With the lease released, that retry records the failure at once.
                        TabularLog.FailedToRecordTerminalFailure(logger, key.ImportId, ex.Code, ex);
                        await _TryReleaseLeaseSafelyAsync(key, leaseGeneration).ConfigureAwait(false);
                        throw;
                    }

                    await _InvokeOnFailedHooksAsync(hooks, failedRun, ex).ConfigureAwait(false);
                    throw;
                }
            }

            if (hooks.Count == 0)
            {
                await executeCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Func<CancellationToken, ValueTask> next = executeCoreAsync;
                for (var i = hooks.Count - 1; i >= 0; i--)
                {
                    var hook = hooks[i];
                    var currentNext = next;
                    next = ct => hook.OnExecuteConfirmAsync(run, currentNext, ct);
                }

                await next(cancellationToken).ConfigureAwait(false);
            }

            if (completedRun is null)
            {
                throw new InvalidOperationException(
                    $"An {nameof(ITabularImportExecutionHook)} returned from {nameof(ITabularImportExecutionHook.OnExecuteConfirmAsync)} without invoking next for tabular import '{key.ImportId}'."
                );
            }
        }
        catch (OperationCanceledException)
        {
            // Release the lease so the next attempt resumes immediately from LastCommittedRow.
            await _TryReleaseLeaseSafelyAsync(key, leaseGeneration).ConfigureAwait(false);
            throw;
        }
        catch (TabularException ex)
            when (!inCompletingHook
                && string.Equals(
                    ex.Code,
                    TabularImportsErrors.Codes.TabularImportLeaseConflict,
                    StringComparison.Ordinal
                )
            )
        {
            // Another worker already took over the lease; do not overwrite its state or release its lease.
            throw;
        }
        catch (TabularException) when (settledFailed)
        {
            throw;
        }
        catch (TabularException ex) when (!inCompletingHook)
        {
            TabularImportRun failedRun;
            try
            {
                failedRun = await store
                    .FailConfirmAsync(key, leaseGeneration, ex.Code, ex.Message, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // The run is still Confirming, so the caller must see a failure it retries, not the coded one that says
                // the run is settled. With the lease released, that retry records the failure at once.
                TabularLog.FailedToRecordTerminalFailure(logger, key.ImportId, ex.Code, ex);
                await _TryReleaseLeaseSafelyAsync(key, leaseGeneration).ConfigureAwait(false);
                throw;
            }

            await _InvokeOnFailedHooksAsync(hooks, failedRun, ex).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            // Non-tabular exceptions (e.g., transient DB outage, hook fault, or crash) leave Confirming resumable;
            // release the lease so a retry resumes immediately from LastCommittedRow instead of waiting for lease expiry.
            TabularLog.ConfirmChunkFailed(logger, key.ImportId, ex);
            await _TryReleaseLeaseSafelyAsync(key, leaseGeneration).ConfigureAwait(false);
            throw;
        }

        // Once CompleteConfirmAsync has settled the run, blob cleanup is best effort and never alters the outcome;
        // anything left behind is cleaned up by the next sweep when DeleteStagedBlobOnComplete is enabled.
        if (options.DeleteStagedBlobOnComplete)
        {
            if (
                await _TryDeleteBlobBestEffortAsync(blobStorage, run.StagedBlob).ConfigureAwait(false)
                && await _TryMarkBlobDeletedBestEffortAsync(key).ConfigureAwait(false)
            )
            {
                completedRun = completedRun with { BlobDeleted = true };
            }
        }

        return completedRun;
    }

    public ValueTask<bool> CancelAsync(string importId, CancellationToken cancellationToken = default)
    {
        var key = resolver.ResolveKey(importId);
        return store.CancelAsync(key, cancellationToken);
    }

    private static List<ITabularImportExecutionHook> _ResolveExecutionHooks(
        IServiceProvider scopedServices,
        ITabularImportHandlerAdapter adapter
    )
    {
        var hooks = new List<ITabularImportExecutionHook>();
        foreach (var hook in scopedServices.GetServices<ITabularImportExecutionHook>())
        {
            if (!hooks.Exists(existing => ReferenceEquals(existing, hook)))
            {
                hooks.Add(hook);
            }
        }

        if (
            adapter.ResolveExecutionHook(scopedServices) is { } handlerHook
            && !hooks.Exists(existing => ReferenceEquals(existing, handlerHook))
        )
        {
            hooks.Add(handlerHook);
        }

        return hooks;
    }

    private static async ValueTask _InvokeOnCompletingHooksAsync(
        List<ITabularImportExecutionHook> hooks,
        IUnitOfWork unitOfWork,
        TabularImportRun completingRun,
        CancellationToken cancellationToken
    )
    {
        foreach (var hook in hooks)
        {
            await hook.OnCompletingAsync(unitOfWork, completingRun, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask _InvokeOnCompletedHooksAsync(
        List<ITabularImportExecutionHook> hooks,
        TabularImportRun completedRun
    )
    {
        foreach (var hook in hooks)
        {
            try
            {
                await hook.OnCompletedAsync(completedRun, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TabularLog.ExecutionHookFailed(logger, completedRun.ImportId, hook.GetType().Name, "OnCompleted", ex);
            }
        }
    }

    private async ValueTask _InvokeOnFailedHooksAsync(
        List<ITabularImportExecutionHook> hooks,
        TabularImportRun failedRun,
        Exception failure
    )
    {
        foreach (var hook in hooks)
        {
            try
            {
                await hook.OnFailedAsync(failedRun, failure, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TabularLog.ExecutionHookFailed(logger, failedRun.ImportId, hook.GetType().Name, "OnFailed", ex);
            }
        }
    }

    private string _ResolveConfirmLeaseHolder()
    {
        const int maxHostLength = 160;
        var hostName = hostIdentity.HostName?.Trim();
        if (string.IsNullOrEmpty(hostName))
        {
            hostName = "tabular-worker";
        }
        else if (hostName.Length > maxHostLength)
        {
            // Avoid splitting a UTF-16 surrogate pair at the truncation boundary.
            var cut = char.IsHighSurrogate(hostName[maxHostLength - 1]) ? maxHostLength - 1 : maxHostLength;
            hostName = hostName[..cut].TrimEnd();
            if (hostName.Length == 0)
            {
                hostName = "tabular-worker";
            }
        }

        return $"{hostName}#{Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)}";
    }

    private async ValueTask _TryReleaseLeaseSafelyAsync(TabularImportRunKey key, long leaseGeneration)
    {
        try
        {
            await store.ReleaseConfirmLeaseAsync(key, leaseGeneration, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TabularLog.FailedToReleaseConfirmLease(logger, key.ImportId, ex);
        }
    }

    private async ValueTask<Guid> _EnqueueConfirmJobAsync(
        IUnitOfWork? unitOfWork,
        IJobScheduler? resolvedScheduler,
        TabularImportRunKey key,
        TabularImportConfirmArgs args,
        bool newlyConfirmed,
        CancellationToken cancellationToken
    )
    {
        var baseKey = _BuildConfirmDispatchKey(key);
        var idempotencyTtl = _ClampJobIdempotencyTtl(resolver.CurrentOptions.MaxPreviewTtl);
        var tenantId = string.IsNullOrEmpty(key.TenantId) ? null : key.TenantId;
        var description = $"tabular.import-confirm:{key.ImportId}";

        JobOptions buildOptions(string idempotencyKey) =>
            new()
            {
                IdempotencyKey = idempotencyKey,
                IdempotencyTtl = idempotencyTtl,
                TenantId = tenantId,
                Description = description,
                // The run is already Confirming; skipping the job under an app-wide lateness default would strand it.
                DisableMaxLateness = true,
            };

        var jobOptions = buildOptions(baseKey);
        Guid jobId;

        if (unitOfWork is not null)
        {
            jobId = await unitOfWork.Jobs.EnqueueAsync(args, jobOptions, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var scheduler = resolvedScheduler ?? _ResolveJobScheduler();
            jobId = await scheduler.EnqueueAsync(args, jobOptions, cancellationToken).ConfigureAwait(false);
        }

        // Repeating ConfirmAsync on a still-Confirming run must not stay stranded behind an unexpired idempotency
        // reservation whose previous confirm job already reached a terminal state (such as Failed after retries).
        if (newlyConfirmed)
        {
            return jobId;
        }

        var inspector = _TryResolveJobInspector(unitOfWork);
        if (inspector is null)
        {
            return jobId;
        }

        var existingRun = await inspector.GetRunAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (existingRun is not null && !_IsTerminalJobStatus(existingRun.Status))
        {
            return jobId;
        }

        // Walk deterministic retry-attempt keys (tabular-confirm:{hash}:r1, :r2, ...) so concurrent re-confirms
        // after a terminal or purged failure still deduplicate onto one fresh job while skipping past dead reservations.
        const int maxRetrySlotChecks = 64;
        for (var attempt = 1; attempt <= maxRetrySlotChecks; attempt++)
        {
            var retryOptions = buildOptions(string.Create(CultureInfo.InvariantCulture, $"{baseKey}:r{attempt}"));
            var candidateId = unitOfWork is not null
                ? await unitOfWork.Jobs.EnqueueAsync(args, retryOptions, cancellationToken).ConfigureAwait(false)
                : await (resolvedScheduler ?? _ResolveJobScheduler())
                    .EnqueueAsync(args, retryOptions, cancellationToken)
                    .ConfigureAwait(false);

            var candidateRun = await inspector.GetRunAsync(candidateId, cancellationToken).ConfigureAwait(false);
            if (candidateRun is not null && !_IsTerminalJobStatus(candidateRun.Status))
            {
                return candidateId;
            }
        }

        // Fallback past bounded deterministic slots: enqueue a fresh job with a unique reservation key.
        var fallbackOptions = buildOptions($"{baseKey}:r-{Guid.NewGuid():N}");
        return unitOfWork is not null
            ? await unitOfWork.Jobs.EnqueueAsync(args, fallbackOptions, cancellationToken).ConfigureAwait(false)
            : await (resolvedScheduler ?? _ResolveJobScheduler())
                .EnqueueAsync(args, fallbackOptions, cancellationToken)
                .ConfigureAwait(false);
    }

    private IJobInspector? _TryResolveJobInspector(IUnitOfWork? unitOfWork)
    {
        if (unitOfWork is not null)
        {
            return unitOfWork.GetFeature<IUnitOfWorkJobs>()?.BindInspector(unitOfWork);
        }

        return serviceProvider.GetService<IJobInspector>();
    }

    private static bool _IsTerminalJobStatus(JobStatus status) =>
        status
            is JobStatus.Failed
                or JobStatus.Cancelled
                or JobStatus.Skipped
                or JobStatus.Succeeded
                or JobStatus.DueDone;

    private async ValueTask<bool> _TryDeleteStagedRunBestEffortAsync(TabularImportRunKey key, BlobLocation expectedBlob)
    {
        try
        {
            return await store.DeleteStagedRunAsync(key, expectedBlob, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TabularLog.FailedToCancelStagedRunAfterUploadFailure(logger, key.ImportId, ex);
            return false;
        }
    }

    private async ValueTask _TryCancelStagedRunBestEffortAsync(TabularImportRunKey key)
    {
        try
        {
            await store.CancelAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TabularLog.FailedToCancelStagedRunAfterUploadFailure(logger, key.ImportId, ex);
        }
    }

    private IJobScheduler _ResolveJobScheduler() =>
        serviceProvider.GetService<IJobScheduler>()
        ?? throw new InvalidOperationException(
            "TabularConfirmMode.Job requires Headless.Jobs (AddHeadlessJobs and tabular.UseJobsConfirm())."
        );

    private ICommittedQueue _ResolveQueue() =>
        serviceProvider.GetService<ICommittedQueue>()
        ?? throw new InvalidOperationException(
            "TabularConfirmMode.Outbox requires Headless.Messaging (AddHeadlessMessaging and tabular.UseOutboxConfirm())."
        );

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

    private async ValueTask<bool> _TryMarkBlobDeletedBestEffortAsync(TabularImportRunKey key)
    {
        try
        {
            await store.MarkBlobDeletedAsync(key, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            TabularLog.FailedToMarkBlobDeleted(logger, key.ImportId, ex);
            return false;
        }
    }

    private static string _BuildConfirmDispatchKey(TabularImportRunKey key)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{key.TenantId}\0{key.ImportId}"), hash);
        return $"tabular-confirm:{Convert.ToHexStringLower(hash)}";
    }

    private static TimeSpan _ClampJobIdempotencyTtl(TimeSpan ttl) =>
        ttl < _MinJobIdempotencyTtl ? _MinJobIdempotencyTtl
        : ttl > _MaxJobIdempotencyTtl ? _MaxJobIdempotencyTtl
        : ttl;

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
            QuoteMode = stored.QuoteMode,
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
        Message = "Tabular import '{ImportId}' failed while executing chunks; releasing lease so a retry can resume from the last committed row."
    )]
    public static partial void ConfirmChunkFailed(ILogger logger, string importId, Exception exception);

    [LoggerMessage(
        EventId = 8102,
        Level = LogLevel.Warning,
        Message = "Tabular import '{ImportId}' failed with '{Code}', but the store could not record the failure; the import stays confirming until a retry records it."
    )]
    public static partial void FailedToRecordTerminalFailure(
        ILogger logger,
        string importId,
        string code,
        Exception exception
    );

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

    [LoggerMessage(
        EventId = 8105,
        Level = LogLevel.Warning,
        Message = "Tabular import retention skipped {FailedCount} run(s) whose staged blob could not be deleted; they will retry on the next pass."
    )]
    public static partial void RetentionBlobDeletesFailed(ILogger logger, int failedCount);

    [LoggerMessage(
        EventId = 8106,
        Level = LogLevel.Warning,
        Message = "Failed to release confirm lease for tabular import '{ImportId}'."
    )]
    public static partial void FailedToReleaseConfirmLease(ILogger logger, string importId, Exception exception);

    [LoggerMessage(
        EventId = 8107,
        Level = LogLevel.Warning,
        Message = "Failed to record staged blob deletion for completed tabular import '{ImportId}'; sweep will retry."
    )]
    public static partial void FailedToMarkBlobDeleted(ILogger logger, string importId, Exception exception);

    [LoggerMessage(
        EventId = 8108,
        Level = LogLevel.Warning,
        Message = "Failed to delete orphaned tabular export blob '{Container}/{Path}' after export failure."
    )]
    public static partial void FailedToDeleteOrphanedExportBlob(
        ILogger logger,
        string container,
        string path,
        Exception exception
    );

    [LoggerMessage(
        EventId = 8109,
        Level = LogLevel.Warning,
        Message = "Tabular import '{ImportId}' requires handler '{ImportType}', which is not registered on this host; releasing lease so another host can resume it."
    )]
    public static partial void ConfirmHandlerNotRegistered(ILogger logger, string importId, string importType);

    [LoggerMessage(
        EventId = 8110,
        Level = LogLevel.Warning,
        Message = "Tabular import execution hook '{HookType}' failed during {Phase} for import '{ImportId}'."
    )]
    public static partial void ExecutionHookFailed(
        ILogger logger,
        string importId,
        string hookType,
        string phase,
        Exception exception
    );

    [LoggerMessage(
        EventId = 8111,
        Level = LogLevel.Warning,
        Message = "Failed to cancel staged tabular import '{ImportId}' after blob upload failure; expiry sweep will clean it up."
    )]
    public static partial void FailedToCancelStagedRunAfterUploadFailure(
        ILogger logger,
        string importId,
        Exception exception
    );
}
