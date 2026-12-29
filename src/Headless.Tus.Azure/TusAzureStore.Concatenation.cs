// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Headless.Checks;
using Headless.Tus.Internal;
using Headless.Tus.Models;
using tusdotnet.Interfaces;
using tusdotnet.Models;
using tusdotnet.Models.Concatenation;

namespace Headless.Tus;

public sealed partial class TusAzureStore : ITusConcatenationStore
{
    /// <summary>
    /// Returns the TUS concatenation type for the given file.
    /// </summary>
    /// <param name="fileId">the TUS file identifier</param>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>
    /// a <c>FileConcatPartial</c> for partial uploads, a <c>FileConcatFinal</c> carrying the
    /// constituent partial file IDs for final uploads, or <see langword="null"/> if the file is a
    /// regular (non-concatenated) upload or does not exist
    /// </returns>
    public async Task<FileConcat?> GetUploadConcatAsync(string fileId, CancellationToken cancellationToken)
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);

        var blobClient = _GetBlobClient(fileId);
        var tusFile = await _LoadFileAsync(blobClient, fileId, cancellationToken).ConfigureAwait(false);

        if (tusFile == null)
        {
            return null;
        }

        return tusFile.Metadata.ConcatType switch
        {
            "partial" => new FileConcatPartial(),
            "final" => new FileConcatFinal(tusFile.Metadata.PartialUploads),
            _ => null,
        };
    }

    /// <summary>
    /// Creates a new partial TUS file that will later be combined into a final upload via
    /// <c>CreateFinalFileAsync</c>.
    /// </summary>
    /// <param name="uploadLength">total bytes that will be uploaded to this partial file</param>
    /// <param name="metadata">
    /// raw TUS metadata string from the Upload-Metadata header, or <see langword="null"/>
    /// </param>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>the unique file identifier assigned to the new partial upload</returns>
    /// <exception cref="RequestFailedException">
    /// The application's file id provider returned an id that already has a blob (409 or 412): another upload's, or
    /// this one's own when the connection broke after the write and the SDK sent it again.
    /// </exception>
    public async Task<string> CreatePartialFileAsync(
        long uploadLength,
        string? metadata,
        CancellationToken cancellationToken
    )
    {
        var fileId = await _fileIdProvider.CreateId(metadata).ConfigureAwait(false);
        var blobClient = _GetBlobClient(fileId);

        try
        {
            // Metadata
            var blobMetadata = TusAzureMetadata.FromTus(metadata);

            blobMetadata.CreatedAt = _timeProvider.GetUtcNow();
            // Same Creation-Defer-Length contract as CreateFileAsync: -1 means "length not yet known".
            blobMetadata.UploadLength = uploadLength >= 0 ? uploadLength : null;
            blobMetadata.ConcatType = "partial";

            var httpHeaders = await _blobHttpHeadersProvider
                .GetBlobHttpHeadersAsync(blobMetadata.ToUser())
                .ConfigureAwait(false);
            var etag = await _CreateBlobAsync(
                    blobClient,
                    conditions =>
                        blobClient.UploadAsync(
                            content: Stream.Null,
                            httpHeaders: httpHeaders,
                            metadata: blobMetadata.ToAzure(),
                            conditions: conditions,
                            cancellationToken: cancellationToken
                        ),
                    cancellationToken
                )
                .ConfigureAwait(false);

            // As for CreateFileAsync: the rest of the creating request starts from the blob just written.
            _memo.Set(blobClient.Name, TusAzureFile.Created(fileId, blobClient.Name, etag, blobMetadata, httpHeaders));

            _logger.LogCreatedPartialFile(fileId, uploadLength);

            return fileId;
        }
        catch (Exception e)
        {
            _logger.LogFailedToCreatePartialFile(e, uploadLength);

            throw;
        }
    }

    /// <summary>
    /// Concatenates a set of completed partial uploads into a single final blob and returns the
    /// new file identifier.
    /// </summary>
    /// <param name="partialFiles">
    /// ordered array of partial TUS file identifiers to concatenate; must be non-empty and each
    /// file must already be fully uploaded
    /// </param>
    /// <param name="metadata">
    /// raw TUS metadata string for the resulting final file, or <see langword="null"/>
    /// </param>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>the unique file identifier of the newly created final upload blob</returns>
    /// <remarks>
    /// Attempts server-side block copy (<c>StageBlockFromUri</c>) for efficiency; falls back to
    /// streaming download-and-re-upload when the operation is not supported (e.g., Azurite
    /// emulator). All partial files must be marked complete before calling this method.
    /// <para>
    /// <paramref name="cancellationToken"/> stops the copy. The commit that creates the final blob ignores it,
    /// so a caller that gives up at that point never leaves a final upload it was not told about.
    /// </para>
    /// <para>
    /// With <see cref="TusAzureStoreOptions.DeletePartialFilesOnConcat"/>, that commit also marks the partials
    /// for deletion, and the mark is cleared once they are gone. A cleanup pass finishes the deletion when this
    /// call could not.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">thrown if <paramref name="partialFiles"/> is null</exception>
    /// <exception cref="ArgumentException">thrown if <paramref name="partialFiles"/> is empty</exception>
    /// <exception cref="TusStoreException">
    /// thrown if any partial file id is invalid, does not exist, is not a partial upload, or has
    /// not been fully uploaded
    /// </exception>
    /// <exception cref="RequestFailedException">
    /// thrown if the application's file id provider returned an id that already has a blob (409 or 412), which stays
    /// as it was: another upload's, or this one's own when the connection broke after the commit and the SDK sent it
    /// again
    /// </exception>
    public async Task<string> CreateFinalFileAsync(
        string[] partialFiles,
        string? metadata,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(partialFiles);

        var fileId = await _fileIdProvider.CreateId(metadata).ConfigureAwait(false);
        var blockBlobClient = _GetBlockBlobClient(fileId);

        try
        {
            // Validate all partial files exist and are complete. This is a separate pass from the copy below,
            // so a concurrent PATCH/Delete on a partial between validation and copy is a known TOCTOU window;
            // callers that mutate partials concurrently with concatenation must serialize via a lock provider.
            var validatedPartials = await _ValidatePartialFilesAsync(partialFiles, cancellationToken)
                .ConfigureAwait(false);

            // Parse TUS metadata
            var blobMetadata = TusAzureMetadata.FromTus(metadata);

            // Concatenate all partial files
            long totalSize = 0;
            var blockIds = new List<string>();
            var blockNumber = 0;
            var blockToken = _NewBlockToken();

            // Try server-side copy first (most performant - data stays in Azure)
            // Falls back to streaming if not supported (e.g., Azurite emulator)
            var useServerSideCopy = true;

            foreach (var partial in validatedPartials)
            {
                var partialFileId = partial.FileId;
                var verifiedLength = partial.VerifiedLength;
                var partialBlobClient = _GetBlobClient(partialFileId);
                var partialBlockBlobClient = _GetBlockBlobClient(partialFileId);

                // Get the partial file's committed blocks
                var partialBlocks = await _GetCommittedBlocksAsync(partialBlockBlobClient, cancellationToken)
                    .ConfigureAwait(false);

                // Track offset within this partial file (not across all files), bounded to VerifiedLength
                // so any unverified trailing blocks are never copied into the final blob.
                long partialOffset = 0;

                foreach (var block in partialBlocks)
                {
                    if (partialOffset >= verifiedLength)
                    {
                        break;
                    }

                    var newBlockId = _GenerateBlockId(blockToken, blockNumber++);
                    var blockRange = new HttpRange(partialOffset, block.SizeLong);

                    if (useServerSideCopy)
                    {
                        try
                        {
                            // Server-side copy: data stays in Azure, no download/upload
                            var options = new StageBlockFromUriOptions { SourceRange = blockRange };
                            await blockBlobClient
                                .StageBlockFromUriAsync(partialBlobClient.Uri, newBlockId, options, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (RequestFailedException ex) when (ex.Status is 501 or 403)
                        {
                            // Server-side copy unavailable: 501 = not implemented (e.g. Azurite); 403 = the
                            // source blob is not readable via its bare URI (a private container needs a SAS on
                            // the source). Both are permanent for this deployment, so switch to streaming
                            // download+upload for this block and all remaining ones.
                            useServerSideCopy = false;
                            _logger.LogStageBlockFromUriNotSupported(ex.Status);

                            await _StageBlockViaStreamingAsync(
                                    blockBlobClient,
                                    partialBlobClient,
                                    newBlockId,
                                    blockRange,
                                    block.SizeLong,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        // Streaming fallback: download and re-upload
                        await _StageBlockViaStreamingAsync(
                                blockBlobClient,
                                partialBlobClient,
                                newBlockId,
                                blockRange,
                                block.SizeLong,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }

                    blockIds.Add(newBlockId);
                    partialOffset += block.SizeLong;
                    totalSize += block.SizeLong;
                }

                if (partialOffset != verifiedLength)
                {
                    throw new TusStoreException(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Partial file {partialFileId} committed blocks ({partialOffset} bytes) do not match its verified length ({verifiedLength} bytes)."
                        )
                    );
                }
            }

            // Create final file metadata
            blobMetadata.UploadLength = totalSize;
            blobMetadata.CreatedAt = _timeProvider.GetUtcNow();
            blobMetadata.ConcatType = "final";
            blobMetadata.PartialUploads = partialFiles;
            blobMetadata.DeletesPartials = _options.DeletePartialFilesOnConcat;

            // A concat final persists tus_partial_uploads (comma-joined ids, unbounded count) on top of
            // the verbatim Upload-Metadata, so the composed metadata can exceed Azure's 8 KB cap even
            // though each part passed its own guard. Fail with an actionable message instead of the
            // opaque Azure 400 the commit below would otherwise raise.
            blobMetadata.EnsureWithinAzureMetadataLimit();

            // Commit all blocks to create the final file, applying the same content-type/HTTP headers as the regular
            // and partial create paths (CreateFileAsync / CreatePartialFileAsync).
            _EnsureWithinBlockLimit(blockIds.Count);
            var httpHeaders = await _blobHttpHeadersProvider
                .GetBlobHttpHeadersAsync(blobMetadata.ToUser())
                .ConfigureAwait(false);

            // A cancelled commit may still land, and nobody would then know the id of the upload it created.
            cancellationToken.ThrowIfCancellationRequested();
            var etag = await _CreateBlobAsync(
                    blockBlobClient,
                    conditions =>
                        blockBlobClient.CommitBlockListAsync(
                            blockIds,
                            new CommitBlockListOptions
                            {
                                Metadata = blobMetadata.ToAzure(),
                                HttpHeaders = httpHeaders,
                                Conditions = conditions,
                            },
                            CancellationToken.None
                        ),
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            _logger.LogCreatedFinalFile(fileId, partialFiles.Length, totalSize);

            if (blobMetadata.DeletesPartials)
            {
                await _FinishDeletingPartialsAsync(
                        _GetBlobClient(fileId),
                        fileId,
                        blobMetadata,
                        etag,
                        _tenantScope?.GetSegment()
                    )
                    .ConfigureAwait(false);
            }

            return fileId;
        }
        catch (Exception e)
        {
            _logger.LogFailedToCreateFinalFile(e, string.Join(", ", partialFiles));

            throw;
        }
    }

    /// <summary>
    /// Stages a block by downloading from source and uploading to destination.
    /// Used as fallback when server-side copy is not available.
    /// </summary>
    private static async Task _StageBlockViaStreamingAsync(
        BlockBlobClient destinationClient,
        BlobClient sourceClient,
        string blockId,
        HttpRange sourceRange,
        long blockSize,
        CancellationToken cancellationToken
    )
    {
        var downloadResponse = await sourceClient
            .DownloadStreamingAsync(new BlobDownloadOptions { Range = sourceRange }, cancellationToken)
            .ConfigureAwait(false);

        // BlobDownloadStreamingResult owns the live network stream; dispose it so the connection is
        // released even on the upload path below. Block size is bounded by Azure's 100 MB block limit.
        using var download = downloadResponse.Value;

        // Copy to MemoryStream since StageBlockAsync requires seekable stream with Length
        await using var buffer = new MemoryStream((int)blockSize);
        await download.Content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        buffer.Position = 0;

        await destinationClient
            .StageBlockAsync(blockId, buffer, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the partial uploads a final upload that stays is marked to delete, then clears the mark. Never throws:
    /// the final blob is already committed, and the mark stays for the next cleanup pass until this succeeds.
    /// </summary>
    /// <param name="blobClient">the final upload's blob</param>
    /// <param name="fileId">the final upload's file id</param>
    /// <param name="metadata">the final upload's metadata, all of which the clearing write keeps</param>
    /// <param name="etag">the ETag the blob had with that metadata</param>
    /// <param name="tenant">the tenant segment the final upload and its partials are kept under</param>
    private async Task _FinishDeletingPartialsAsync(
        BlobClient blobClient,
        string fileId,
        TusAzureMetadata metadata,
        ETag etag,
        string? tenant
    )
    {
        try
        {
            await _DeletePartialsAsync(metadata, tenant).ConfigureAwait(false);

            metadata.DeletesPartials = false;
            await blobClient
                .SetMetadataAsync(
                    metadata.ToAzure(),
                    new BlobRequestConditions { IfMatch = etag },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        catch (RequestFailedException e) when (e.Status is 412 or 404)
        {
            // Another writer changed the final upload, whose metadata this call must not overwrite, or deleted it. The
            // next pass reads what is there now. The emulator answers 412 for a missing blob, and Azure 404.
        }
#pragma warning disable CA1031 // The final upload is durable whatever happened to its partials, and the mark brings a pass back.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogFailedToFinishDeletingPartialFiles(e, fileId);
        }
        finally
        {
            _memo.Remove(blobClient.Name);
        }
    }

    /// <summary>
    /// Deletes every partial upload of a final upload, going on after one that fails. It takes no token: whoever asked
    /// for the deletion already has, or no longer needs, the final upload.
    /// </summary>
    /// <remarks>
    /// Callers that delete the final upload run this first and stop when it throws, so the mark that names the
    /// remaining partials never goes with its blob.
    /// </remarks>
    /// <exception cref="RequestFailedException">Storage refused to delete a partial; the others were still tried.</exception>
    private async Task _DeletePartialsAsync(TusAzureMetadata metadata, string? tenant)
    {
        ExceptionDispatchInfo? failure = null;

        // The same partial may be listed multiple times in one Upload-Concat; delete each once. The
        // deletes are unconditional: the final blob already holds a copy of every partial, so a partial
        // is consumed whatever happened to it since it was copied.
        foreach (var partialFileId in (metadata.PartialUploads ?? []).Distinct(StringComparer.Ordinal))
        {
            try
            {
                var blobClient = _containerClient.GetBlobClient(
                    TusBlobName.Build(_options.BlobPrefix, partialFileId, tenant)
                );
                await _DeleteBlobAsync(blobClient, partialFileId, conditions: null, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogFailedToDeletePartialFileAfterConcat(e, partialFileId);
                failure ??= ExceptionDispatchInfo.Capture(e);
            }
        }

        failure?.Throw();
    }

    private async Task<List<TusAzureFile>> _ValidatePartialFilesAsync(
        string[] partialFiles,
        CancellationToken cancellationToken
    )
    {
        // The tus Concatenation extension explicitly allows a partial to "be used multiple times to
        // form a final resource", including repeated entries in one Upload-Concat list — each
        // occurrence is copied again, so no duplicate check here.
        //
        // All failures throw TusStoreException (tusdotnet maps it to 400 + message): these are
        // client-caused states, and tusdotnet's own UploadConcatForConcatenateFiles requirement
        // pre-validates them per request — reaching one here means a TOCTOU race or store-direct use.
        var validated = new List<TusAzureFile>(partialFiles.Length);

        foreach (var partialFileId in partialFiles)
        {
            await _EnsureValidFileIdAsync(partialFileId).ConfigureAwait(false);

            var blobClient = _GetBlobClient(partialFileId);

            var blobInfo = await _LoadFileAsync(blobClient, partialFileId, cancellationToken).ConfigureAwait(false)
                ?? throw new TusStoreException($"Partial file {partialFileId} does not exist");

            // Verify it's a partial file
            var concatType = blobInfo.Metadata.ConcatType;

            if (!string.Equals(concatType, "partial", StringComparison.Ordinal))
            {
                throw new TusStoreException($"File {partialFileId} is not a partial file");
            }

            // Verify the partial file is complete
            var uploadLength = blobInfo.Metadata.UploadLength;

            if (!uploadLength.HasValue)
            {
                throw new TusStoreException($"Partial file {partialFileId} has no upload length");
            }

            if (blobInfo.VerifiedLength < uploadLength.Value)
            {
                FormattableString message =
                    $"Partial file {partialFileId} is incomplete ({blobInfo.VerifiedLength}/{uploadLength.Value} bytes)";

                throw new TusStoreException(message.ToString(CultureInfo.InvariantCulture));
            }

            validated.Add(blobInfo);
        }

        return validated;
    }
}
