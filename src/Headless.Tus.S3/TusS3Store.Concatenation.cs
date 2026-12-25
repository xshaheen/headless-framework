// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Checks;
using Headless.Tus.Internal;
using Microsoft.Extensions.Logging;
using tusdotnet.Models;

namespace Headless.Tus;

public sealed partial class TusS3Store
{
    /// <summary>
    /// Builds a final upload from completed partial uploads and returns its file identifier.
    /// </summary>
    /// <param name="partialFiles">
    /// the partial uploads to concatenate, in order; a partial may be listed more than once, as the tus spec allows
    /// </param>
    /// <param name="metadata">raw TUS metadata string for the final upload, or <see langword="null"/></param>
    /// <param name="cancellationToken">token to cancel the build</param>
    /// <returns>the file identifier of the final upload, complete when this returns</returns>
    /// <remarks>
    /// <para>
    /// The final upload gets its own part size, chosen as for an upload of the summed length. A part whose bytes lie
    /// inside one partial's finished object is copied by the provider with a ranged part copy and never passes through
    /// the store; a part that spans partials is read into a pooled buffer and uploaded. Every part except the last is
    /// exactly the part size, which R2 requires whatever the partials' sizes are. A final upload below one part is
    /// written in one request, and an empty one as an empty object.
    /// </para>
    /// <para>
    /// The build owns a state object from before its first write until its completed record exists, as an upload in
    /// progress does, so a build whose process stops is found by the cleanup: <see cref="RemoveExpiredFilesAsync"/>
    /// removes it once it is 24 hours old, and tells nobody, because no client ever received its id. A build that
    /// fails in a running process removes what it wrote at once. The partial uploads are kept either way.
    /// </para>
    /// <para>
    /// Cancelling stops the build while it reads and copies the partials. Once those bytes are stored the build runs
    /// to its end, so a caller that gives up then never leaves a finished object without its record.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="partialFiles"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="partialFiles"/> is empty.</exception>
    /// <exception cref="TusStoreException">
    /// A partial id is invalid, the upload does not exist or is not a partial upload, a partial is incomplete or its
    /// finished object is missing, the metadata is malformed, or the summed length needs parts larger than
    /// <see cref="TusS3StoreOptions.MaxPartSize"/>.
    /// </exception>
    /// <exception cref="AmazonS3Exception">
    /// Storage refused a request, or the cleanup removed the build because it ran for more than 24 hours.
    /// </exception>
    public async Task<string> CreateFinalFileAsync(
        string[] partialFiles,
        string? metadata,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(partialFiles);

        // The partial uploads and the final upload belong to one tenant: the request's.
        var keys = _Keys();

        // Set once this build owns a state object, so a failure after it knows there is something to remove.
        string? ownedFileId = null;

        try
        {
            _EnsureValidMetadata(metadata);

            var lengths = await _LoadPartialLengthsAsync(keys, partialFiles, cancellationToken).ConfigureAwait(false);
            var length = lengths.Sum();
            var partSize = TusS3PartSize.ForUpload(length, _options);
            var fileId = TusS3Keys.EnsureValid(await _fileIdProvider.CreateId(metadata).ConfigureAwait(false));
            var plan = TusS3ConcatPlan.Create(lengths, partSize);

            var state = new TusS3UploadState
            {
                // Completing, not active: every byte is already stored in the partials, and no append may touch it.
                Status = TusS3UploadStatus.Completing,
                PreFinalOffset = 0,
                PartSize = partSize,
                UploadLength = length,
                Metadata = metadata,
                Concat = new TusS3ConcatInfo(TusS3ConcatKind.Final, partialFiles),
                // No client re-sends a build whose answer it never got, so only this expiry ends one that stopped.
                ExpiresAtBeforeCompleting = TusUploadLifetime.After(
                    _timeProvider.GetUtcNow(),
                    _InterruptedCreationExpiration
                ),
            };

            // From here on every write goes without the caller's token: a write that is cancelled may still have
            // landed, and the build could then not tell what it has to remove. The token still stops the reads and
            // the part copies, which is where the time goes.
            cancellationToken.ThrowIfCancellationRequested();
            var upload = await _stateStore
                .CreateAsync(keys, fileId, state, CancellationToken.None)
                .ConfigureAwait(false);
            ownedFileId = fileId;

            if (plan.Count <= 1)
            {
                await _PutFinalObjectAsync(keys, fileId, partialFiles, metadata, plan, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                upload = await _BuildFinalMultipartUploadAsync(
                        keys,
                        fileId,
                        partialFiles,
                        upload,
                        plan,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // A final upload has no removal deadline until the application sets one.
            await _RecordFinishedObjectAsync(keys, fileId, upload, lifetime: null).ConfigureAwait(false);

            _logger.LogS3FinalFileCreated(
                fileId,
                partialFiles.Length,
                length,
                plan.Count,
                plan.Count > 1 ? plan.Count(part => part.IsCopy) : 0
            );

            return fileId;
        }
        catch (Exception e)
        {
            _logger.LogS3FinalFileCreateFailed(e, string.Join(", ", partialFiles));

            if (ownedFileId is not null)
            {
                await _RemoveFailedBuildAsync(keys, ownedFileId).ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>
    /// Removes what a failed build wrote, the way the cleanup would once the build's state expires. Whatever this
    /// leaves, the cleanup finds through that state.
    /// </summary>
    private async Task _RemoveFailedBuildAsync(TusS3Keys keys, string fileId)
    {
        try
        {
            var upload = await _stateStore
                .ReadIncompleteAsync(keys, fileId, CancellationToken.None)
                .ConfigureAwait(false);

            // No state: the build was recorded to its end and only the answer was lost, or a pass removed it.
            if (upload?.State is not { } state)
            {
                return;
            }

            // A record beside a build that has not reached its own is another upload's, under an id the provider handed
            // out twice. The finished object is that upload's too, so only what this build added goes.
            if (
                state.Status == TusS3UploadStatus.Completing
                && await _stateStore.ReadCompletedAsync(keys, fileId, CancellationToken.None).ConfigureAwait(false)
                    is not null
            )
            {
                if (state.MultipartUploadId is { } uploadId)
                {
                    await _AbortMultipartUploadIfExistsAsync(keys, fileId, uploadId, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                await _stateStore.DeleteKeyAsync(keys.Info(fileId), CancellationToken.None).ConfigureAwait(false);

                return;
            }

            await _RemoveAbandonedUploadAsync(keys, fileId, upload, beforeRemove: null, CancellationToken.None)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The build already failed with its own exception, which the caller rethrows; the cleanup finishes the removal.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogS3FinalFileRemoveFailed(e, fileId);
        }
        finally
        {
            _stateStore.Forget(keys, fileId);
        }
    }

    // tusdotnet checks the partials before calling the store, but holds no lock while it builds the final upload, so
    // a partial may have changed since; the store checks again and reads each length from the completed record.
    private async Task<long[]> _LoadPartialLengthsAsync(
        TusS3Keys keys,
        string[] partialFiles,
        CancellationToken cancellationToken
    )
    {
        var lengths = new long[partialFiles.Length];

        for (var i = 0; i < partialFiles.Length; i++)
        {
            var partialFileId = partialFiles[i];
            await _EnsureValidFileIdAsync(partialFileId).ConfigureAwait(false);

            var upload = await _stateStore.LoadAsync(keys, partialFileId, cancellationToken).ConfigureAwait(false)
                ?? throw new TusStoreException($"Partial file {partialFileId} does not exist");

            if ((upload.Completed?.Concat ?? upload.State?.Concat) is not { Kind: TusS3ConcatKind.Partial })
            {
                throw new TusStoreException($"File {partialFileId} is not a partial file");
            }

            if (upload.State is { } state)
            {
                if (state.Status == TusS3UploadStatus.Gone || _MultipartUploadLifetimePassed(state))
                {
                    throw new TusStoreException($"Partial file {partialFileId} does not exist");
                }

                throw new TusStoreException(
                    state.UploadLength is { } uploadLength
                        ? string.Create(
                            CultureInfo.InvariantCulture,
                            $"Partial file {partialFileId} is incomplete ({state.Offset}/{uploadLength} bytes)"
                        )
                        : $"Partial file {partialFileId} is incomplete (its length is not declared yet)"
                );
            }

            lengths[i] = upload.Completed!.UploadLength;
        }

        return lengths;
    }

    private async Task _PutFinalObjectAsync(
        TusS3Keys keys,
        string fileId,
        string[] partialFiles,
        string? metadata,
        IReadOnlyList<TusS3ConcatPart> plan,
        CancellationToken cancellationToken
    )
    {
        if (plan.Count == 0)
        {
            await _PutFinishedObjectAsync(keys, fileId, metadata, [], 0).ConfigureAwait(false);

            return;
        }

        var part = plan[0];
        var buffer = _appendServices.PartPool.Rent((int)part.Length);

        try
        {
            await _ReadConcatSourcesAsync(keys, partialFiles, part, buffer, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await _PutFinishedObjectAsync(keys, fileId, metadata, buffer, (int)part.Length).ConfigureAwait(false);
        }
        finally
        {
            _appendServices.ReturnPartBuffer(buffer);
        }
    }

    /// <summary>Copies or uploads every part of a final upload larger than one part, then completes it.</summary>
    /// <remarks>
    /// The parts are copied on the request token: no lock covers the build and the client has no answer until it ends,
    /// so a client that gives up should stop it.
    /// </remarks>
    /// <returns>the build's state as last written, which records the multipart upload</returns>
    private async Task<TusS3LoadedUpload> _BuildFinalMultipartUploadAsync(
        TusS3Keys keys,
        string fileId,
        string[] partialFiles,
        TusS3LoadedUpload upload,
        IReadOnlyList<TusS3ConcatPart> plan,
        CancellationToken cancellationToken
    )
    {
        var state = upload.State!;
        var uploadId = await _CreateMultipartUploadAsync(keys, fileId, state.Metadata, CancellationToken.None)
            .ConfigureAwait(false);

        state.MultipartUploadId = uploadId;
        state.MultipartUploadCreatedAt = _timeProvider.GetUtcNow();

        try
        {
            // Before the first part, so whoever removes the build can abort the parts it holds.
            upload = await _stateStore.UpdateAsync(keys, fileId, upload, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            await _AbortUnrecordedFinalUploadAsync(keys, fileId, uploadId).ConfigureAwait(false);

            throw;
        }

        var etags = new PartETag[plan.Count];
        var parallelOptions = new ParallelOptions
        {
            // Copies hold no memory, but streamed parts each hold one part buffer, so the same bound as a PATCH's
            // part uploads keeps the request's memory to the configured number of parts.
            MaxDegreeOfParallelism = _options.MaxConcurrentPartUploads,
            CancellationToken = cancellationToken,
        };

        await Parallel
            .ForEachAsync(plan, parallelOptions, async (part, token) =>
            {
                var etag = part.IsCopy
                    ? await _CopyFinalPartAsync(keys, fileId, uploadId, partialFiles, part, token).ConfigureAwait(false)
                    : await _StreamFinalPartAsync(keys, fileId, uploadId, partialFiles, part, token)
                        .ConfigureAwait(false);

                etags[part.Number - 1] = new PartETag(part.Number, etag);
            })
            .ConfigureAwait(false);

        var request = new CompleteMultipartUploadRequest
        {
            BucketName = _options.Bucket,
            Key = keys.FinishedObject(fileId),
            UploadId = uploadId,
            PartETags = [.. etags],
        };

        cancellationToken.ThrowIfCancellationRequested();
        await _s3.CompleteMultipartUploadAsync(request, CancellationToken.None).ConfigureAwait(false);

        return upload;
    }

    private async Task<string> _CopyFinalPartAsync(
        TusS3Keys keys,
        string fileId,
        string uploadId,
        string[] partialFiles,
        TusS3ConcatPart part,
        CancellationToken cancellationToken
    )
    {
        var source = part.Sources[0];
        var partialFileId = partialFiles[source.PartialIndex];

        var request = new CopyPartRequest
        {
            SourceBucket = _options.Bucket,
            SourceKey = keys.FinishedObject(partialFileId),
            DestinationBucket = _options.Bucket,
            DestinationKey = keys.FinishedObject(fileId),
            UploadId = uploadId,
            PartNumber = part.Number,
            FirstByte = source.Offset,
            LastByte = source.Offset + source.Length - 1,
        };

        try
        {
            var response = await _s3.CopyPartAsync(request, cancellationToken).ConfigureAwait(false);

            return response.ETag;
        }
        catch (AmazonS3Exception e) when (_IsMissingObject(e))
        {
            throw new TusStoreException($"Partial file {partialFileId} does not exist");
        }
    }

    private async Task<string> _StreamFinalPartAsync(
        TusS3Keys keys,
        string fileId,
        string uploadId,
        string[] partialFiles,
        TusS3ConcatPart part,
        CancellationToken cancellationToken
    )
    {
        var buffer = _appendServices.PartPool.Rent((int)part.Length);

        try
        {
            await _ReadConcatSourcesAsync(keys, partialFiles, part, buffer, cancellationToken).ConfigureAwait(false);

            return await TusS3Requests
                .UploadPartAsync(
                    _s3,
                    _options,
                    keys.FinishedObject(fileId),
                    uploadId,
                    part.Number,
                    buffer,
                    (int)part.Length,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            _appendServices.ReturnPartBuffer(buffer);
        }
    }

    // The ranges fill non-overlapping slices of the buffer, so they are read concurrently, under the same bound as
    // the part uploads because each read holds a connection.
    private async Task _ReadConcatSourcesAsync(
        TusS3Keys keys,
        string[] partialFiles,
        TusS3ConcatPart part,
        byte[] buffer,
        CancellationToken cancellationToken
    )
    {
        var positions = new int[part.Sources.Count];

        for (var i = 1; i < positions.Length; i++)
        {
            positions[i] = positions[i - 1] + (int)part.Sources[i - 1].Length;
        }

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _options.MaxConcurrentPartUploads,
            CancellationToken = cancellationToken,
        };

        await Parallel
            .ForAsync(0, positions.Length, parallelOptions, async (i, token) =>
            {
                var source = part.Sources[i];
                var partialFileId = partialFiles[source.PartialIndex];

                try
                {
                    await TusS3Requests
                        .ReadRangeAsync(
                            _s3,
                            _options.Bucket,
                            keys.FinishedObject(partialFileId),
                            source.Offset,
                            buffer.AsMemory(positions[i], (int)source.Length),
                            () =>
                                $"The finished object of file {partialFileId} holds fewer bytes than its upload recorded.",
                            token
                        )
                        .ConfigureAwait(false);
                }
                catch (AmazonS3Exception e) when (_IsMissingObject(e))
                {
                    throw new TusStoreException($"Partial file {partialFileId} does not exist");
                }
            })
            .ConfigureAwait(false);
    }

    // Nothing but this build knows the multipart upload when the write that records it failed.
    private async Task _AbortUnrecordedFinalUploadAsync(TusS3Keys keys, string fileId, string uploadId)
    {
        try
        {
            await _AbortMultipartUploadIfExistsAsync(keys, fileId, uploadId, CancellationToken.None)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The build already failed with its own exception, which the caller rethrows; a failed abort leaves an empty multipart upload.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogS3FinalFileAbortFailed(e, fileId, uploadId);
        }
    }

    // A ranged read or part copy whose source object is gone: the partial was removed after it was checked.
    private static bool _IsMissingObject(AmazonS3Exception exception)
    {
        return exception.StatusCode is HttpStatusCode.NotFound && exception.HasErrorCode(TusS3ErrorCodes.NoSuchKey);
    }
}

internal static partial class TusS3StoreConcatenationLog
{
    [LoggerMessage(
        EventId = 3255,
        EventName = "S3FinalFileCreated",
        Level = LogLevel.Information,
        Message = "Created final file {FileId} from {PartialCount} partial files, {UploadLength} bytes in {PartCount} parts ({CopiedPartCount} copied by the provider)"
    )]
    internal static partial void LogS3FinalFileCreated(
        this ILogger logger,
        string fileId,
        int partialCount,
        long uploadLength,
        int partCount,
        int copiedPartCount
    );

    [LoggerMessage(
        EventId = 3256,
        EventName = "S3FinalFileCreateFailed",
        Level = LogLevel.Error,
        Message = "Failed to create a final file from partial files {PartialFileIds}"
    )]
    internal static partial void LogS3FinalFileCreateFailed(this ILogger logger, Exception e, string partialFileIds);

    [LoggerMessage(
        EventId = 3257,
        EventName = "S3FinalFileAbortFailed",
        Level = LogLevel.Warning,
        Message = "Failed to abort the multipart upload {UploadId} of final file {FileId}; it holds no parts and stays until the provider aborts it under a bucket lifecycle rule"
    )]
    internal static partial void LogS3FinalFileAbortFailed(
        this ILogger logger,
        Exception e,
        string fileId,
        string uploadId
    );

    [LoggerMessage(
        EventId = 3258,
        EventName = "S3FinalFileRemoveFailed",
        Level = LogLevel.Warning,
        Message = "Failed to remove what the failed build of final file {FileId} wrote; the expired-upload cleanup removes it once the build is 24 hours old"
    )]
    internal static partial void LogS3FinalFileRemoveFailed(this ILogger logger, Exception e, string fileId);
}
