// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using Headless.Checks;
using Headless.IO;
using Headless.Primitives;
using Headless.Serializer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Blobs.Azure;

/// <summary>
/// <see cref="IBlobStorage"/> implementation backed by Azure Blob Storage.
/// Also implements <see cref="IPresignedUrlBlobStorage"/> using Azure SAS (Shared Access Signature) tokens.
/// </summary>
/// <remarks>
/// <para>
/// Requires a <see cref="BlobServiceClient"/> registered in DI before calling the setup extension. The client
/// must be built with a <c>StorageSharedKeyCredential</c> or a user-delegation key to generate SAS URIs;
/// a bare SAS-token or anonymous connection will throw <see cref="InvalidOperationException"/> on presigned URL
/// calls.
/// </para>
/// <para>
/// Container lifecycle (create/exists/delete) is intentionally <b>not</b> implemented here — it lives on the
/// separately-registered <see cref="IBlobContainerManager"/> capability (<see cref="AzureBlobContainerManager"/>).
/// <see cref="UploadAsync"/> never auto-creates a missing container; a missing container surfaces as an error.
/// </para>
/// </remarks>
internal sealed class AzureBlobStorage(
    BlobServiceClient blobServiceClient,
    IMimeTypeProvider mimeTypeProvider,
    TimeProvider timeProvider,
    IOptions<AzureStorageOptions> optionAccessor,
    IBlobNamingNormalizer normalizer,
    ILogger<AzureBlobStorage> logger
) : IBlobStorage, IPresignedUrlBlobStorage, IStorageJsonOptionsSource
{
    public JsonSerializerOptions StorageJsonOptions { get; init; } = JsonConstants.DefaultStorageJsonOptions;

    // The Azure Blob Batch API caps a single batch at 256 sub-requests.
    private const int _MaxBlobBatchSize = 256;

    private readonly AzureStorageOptions _option = optionAccessor.Value;

    // Azure rejects writes to a missing container (ContainerNotFound) and this type never creates one.
    public bool RequiresContainerProvisioning => true;

    #region Upload

    public async ValueTask UploadAsync(
        BlobLocation location,
        Stream content,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(content);

        var (container, key) = BlobLocationResolver.Resolve(location, normalizer);
        var blobClient = blobServiceClient.GetBlobContainerClient(container).GetBlobClient(key);

        var httpHeader = new BlobHttpHeaders
        {
            // Azure serves the blob with this Content-Type, so a caller's explicit type wins over the extension guess.
            ContentType = contentType ?? mimeTypeProvider.GetMimeType(location.Path),
            CacheControl = _option.CacheControl,
        };

        // Copies the caller's metadata (never mutated — it may be shared across a BulkUploadAsync batch) and layers
        // the framework uploadDate/extension keys on top.
        var effectiveMetadata = BlobStorageHelpers.BuildEffectiveMetadata(
            metadata,
            timeProvider.GetUtcNow(),
            location.Path
        );

        // Seekable streams are rewound to position 0 before upload. Non-seekable streams are passed straight
        // through to the Azure SDK, which streams them as-is — non-seekable handling is provider-specific and is
        // not a uniform promise (folds M1).
        if (content.CanSeek && content.Position != 0)
        {
            content.Seek(0, SeekOrigin.Begin);
        }

        await blobClient
            .UploadAsync(content, httpHeader, effectiveMetadata, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    #endregion

    #region Bulk Upload

    public async ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
        string container,
        IReadOnlyCollection<BlobUploadRequest> blobs,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(container);
        Argument.IsNotNull(blobs);

        return await BlobStorageHelpers
            .RunBulkAsync(
                container,
                blobs,
                _option.MaxBulkParallelism,
                static blob => blob.Path,
                async (location, blob, ct) =>
                {
                    await UploadAsync(location, blob.Stream, blob.ContentType, blob.Metadata, ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Delete

    public async ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        var (container, key) = BlobLocationResolver.Resolve(location, normalizer);
        var blobClient = blobServiceClient.GetBlobContainerClient(container).GetBlobClient(key);

        var response = await blobClient
            .DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return response.Value;
    }

    #endregion

    #region Bulk Delete

    public async ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(container);
        Argument.IsNotNull(paths);
        cancellationToken.ThrowIfCancellationRequested();

        if (paths.Count == 0)
        {
            return [];
        }

        var items = paths.AsIReadOnlyList();
        var results = new BlobBulkResult[items.Count];

        // First pass: build the location (validates) and resolve the container + key through the single seam, then
        // materialize the blob URI for the batch API. An unaddressable key (traversal, reserved sidecar suffix,
        // etc.) fails that one item here without aborting the batch; addressable items carry their input index and
        // identity into the chunked batch-delete second pass.
        var batchEntries = new List<(int Index, BlobLocation Location, Uri Uri)>(items.Count);

        for (var i = 0; i < items.Count; i++)
        {
            try
            {
                var location = new BlobLocation(container, items[i]);
                var (azureContainer, key) = BlobLocationResolver.Resolve(location, normalizer);
                var uri = blobServiceClient.GetBlobContainerClient(azureContainer).GetBlobClient(key).Uri;
                batchEntries.Add((i, location, uri));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                results[i] = BlobBulkResult.Failed(container, items[i], e);
            }
        }

        if (batchEntries.Count > 0)
        {
            var batchClient = blobServiceClient.GetBlobBatchClient();

            // Chunk to stay within the 256 sub-request batch limit. Each chunk's responses are positional, so
            // responses[j] is the outcome for chunk[j].
            foreach (var chunk in batchEntries.Chunk(_MaxBlobBatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var batch = batchClient.CreateBatch();
                    var responses = new List<(int Index, BlobLocation Location, Response Response)>(chunk.Length);

                    foreach (var entry in chunk)
                    {
                        var response = batch.DeleteBlob(entry.Uri, DeleteSnapshotsOption.IncludeSnapshots);
                        responses.Add((entry.Index, entry.Location, response));
                    }

                    await batchClient
                        .SubmitBatchAsync(batch, throwOnAnyFailure: false, cancellationToken)
                        .ConfigureAwait(false);

                    foreach (var response in responses)
                    {
                        results[response.Index] = MapDeleteResponse(response.Location, response.Response);
                    }
                }
                catch (OperationCanceledException oce)
                    when (oce.CancellationToken == cancellationToken || cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    foreach (var entry in chunk)
                    {
                        results[entry.Index] = BlobBulkResult.Failed(entry.Location, e);
                    }
                }
            }
        }

        return results;
    }

    // Maps a single Azure batch sub-response: success -> Deleted; a 404 means the blob was already gone -> neither
    // deleted nor failed ("not found"); any other error (403/429/5xx) -> a failure so callers see the real cause
    // rather than a misleading "not found", per the IBlobStorage.BulkDeleteAsync contract.
    // internal (not private) so the 404 -> not found contract is pinned by a deterministic unit test: Azurite reports
    // an already-absent blob as success, so the live integration path cannot observe the 404 branch (see the two
    // Skip-ped bulk_delete_reports_* conformance tests).
    internal static BlobBulkResult MapDeleteResponse(BlobLocation location, Response response)
    {
        return _ReadDeleteResponse(response) switch
        {
            (true, _) => BlobBulkResult.Succeeded(location),
            (_, { } failure) => BlobBulkResult.Failed(location, failure),
            _ => BlobBulkResult.NotFound(location),
        };
    }

    private static (bool Deleted, RequestFailedException? Failure) _ReadDeleteResponse(Response response)
    {
        // BlobBatchClient's DelayedResponse leaves Response.IsError false when throwOnAnyFailure is false, so inspect
        // the HTTP status code as well as IsError.
        if (response.Status == 404)
        {
            return (Deleted: false, Failure: null);
        }

        if (!response.IsError && response.Status is >= 200 and < 300)
        {
            return (Deleted: true, Failure: null);
        }

        return (Deleted: false, new RequestFailedException(response.Status, response.ReasonPhrase));
    }

    // Deletes already-resolved container-relative keys directly via the batch API, bypassing BlobLocation
    // re-validation. Used by DeleteAllAsync, whose keys come from listing the backend and may legally include shapes
    // BlobLocation rejects. Returns the number deleted and appends per-entry or per-chunk failures to failures so the
    // caller can keep attempting remaining pages before throwing one AggregateException.
    private async ValueTask<int> _DeleteResolvedKeysAsync(
        BlobContainerClient containerClient,
        IReadOnlyList<string> resolvedKeys,
        List<Exception> failures,
        CancellationToken cancellationToken
    )
    {
        var batchClient = blobServiceClient.GetBlobBatchClient();
        var deleted = 0;

        foreach (var chunk in resolvedKeys.Chunk(_MaxBlobBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var batch = batchClient.CreateBatch();
            var responses = new List<Response>(chunk.Length);

            foreach (var key in chunk)
            {
                var uri = containerClient.GetBlobClient(key).Uri;
                responses.Add(batch.DeleteBlob(uri, DeleteSnapshotsOption.IncludeSnapshots));
            }

            try
            {
                await batchClient
                    .SubmitBatchAsync(batch, throwOnAnyFailure: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException oce)
                when (oce.CancellationToken == cancellationToken || cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                failures.Add(e);

                continue;
            }

            foreach (var response in responses)
            {
                var (wasDeleted, failure) = _ReadDeleteResponse(response);

                if (failure is not null)
                {
                    failures.Add(failure);
                }
                else if (wasDeleted)
                {
                    deleted++;
                }
            }
        }

        return deleted;
    }

    public async ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);

        // Resolve the container + prefix through the single seam (the prefix was already path-security validated at
        // BlobQuery construction), so delete-by-prefix cannot escape into traversal or an un-normalized container.
        var (azureContainer, prefix) = BlobLocationResolver.ResolveQuery(query, normalizer);
        var containerClient = blobServiceClient.GetBlobContainerClient(azureContainer);

        // Names only — DeleteAll does not need metadata, just the container-relative keys to bulk-delete.
        var pages = containerClient
            .GetBlobsAsync(
                traits: BlobTraits.None,
                states: BlobStates.None,
                prefix: prefix,
                cancellationToken: cancellationToken
            )
            .AsPages(pageSizeHint: query.PageSize);

        var count = 0;
        List<Exception> failures = [];

        await using var enumerator = pages.GetAsyncEnumerator(cancellationToken);

        try
        {
            while (true)
            {
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }
                }
                catch (RequestFailedException e)
                    when (e.Status == 404 && string.Equals(e.ErrorCode, "ContainerNotFound", StringComparison.Ordinal))
                {
                    // A missing container means there is nothing to delete.
                    break;
                }

                var names = enumerator.Current.Values.Select(static blob => blob.Name).ToArray();

                if (names.Length == 0)
                {
                    continue;
                }

                // Listed names are already-resolved backend keys for this container; delete them directly instead of
                // re-wrapping in new BlobLocation. A backend key whose shape BlobLocation rejects (an out-of-band
                // reserved-suffix or traversal key written outside the framework) would otherwise hard-fail the
                // re-validation and leave the container permanently un-clearable.
                count += await _DeleteResolvedKeysAsync(containerClient, names, failures, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (failures.Count > 0)
            {
                throw new AggregateException($"DeleteAllAsync failed with {failures.Count} failure(s).", failures);
            }
        }
        catch (Exception e)
        {
            // Surface the partial progress before propagating so a mid-enumeration failure is not silent.
            logger.LogDeleteAllPartialFailure(e, count, azureContainer, prefix);

            throw;
        }

        logger.LogFinishedDeletingFiles(count, azureContainer, prefix);

        return count;
    }

    #endregion

    #region Move / Copy

    public async ValueTask<bool> CopyAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (oldContainer, oldKey) = BlobLocationResolver.Resolve(source, normalizer);
        var (newContainer, newKey) = BlobLocationResolver.Resolve(destination, normalizer);

        if (
            string.Equals(oldContainer, newContainer, StringComparison.Ordinal)
            && string.Equals(oldKey, newKey, StringComparison.Ordinal)
        )
        {
            // A resolved self-copy is a no-op; copying a blob onto itself has nothing to do.
            return true;
        }

        var oldBlobClient = blobServiceClient.GetBlobContainerClient(oldContainer).GetBlobClient(oldKey);
        var newBlobClient = blobServiceClient.GetBlobContainerClient(newContainer).GetBlobClient(newKey);

        try
        {
            var copyResult = await newBlobClient
                .StartCopyFromUriAsync(oldBlobClient.Uri, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            // WaitForCompletionAsync returns only once the copy has completed (otherwise it throws), so reaching
            // here means the copy succeeded.
            await copyResult.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            // A missing source blob OR container yields a graceful failure (false), not an exception: the
            // cross-provider conformance contract requires copy/move against a missing source to not throw.
            return false;
        }
    }

    public async ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (sourceContainer, sourceKey) = BlobLocationResolver.Resolve(source, normalizer);
        var (destinationContainer, destinationKey) = BlobLocationResolver.Resolve(destination, normalizer);

        if (
            string.Equals(sourceContainer, destinationContainer, StringComparison.Ordinal)
            && string.Equals(sourceKey, destinationKey, StringComparison.Ordinal)
        )
        {
            // A resolved self-move is a no-op: a self-copy then DeleteAsync(source) would delete the blob.
            return true;
        }

        // Non-atomic copy-then-delete; the shared helper owns reject-occupied, treats a false source delete (the
        // source was already gone — a concurrent delete raced the move) as a completed move, and rolls the
        // destination copy back only when the source delete throws with the source confirmed intact (see
        // MoveViaCopyThenDeleteAsync).
        return await BlobStorageHelpers
            .MoveViaCopyThenDeleteAsync(
                destinationExistsAsync: ct => ExistsAsync(destination, ct),
                copyAsync: ct => CopyAsync(source, destination, ct),
                deleteSourceAsync: ct => DeleteAsync(source, ct),
                sourceExistsAsync: ct => ExistsAsync(source, ct),
                rollbackDestinationAsync: async _ => await _RollbackMoveCopyAsync(destination).ConfigureAwait(false),
                logDestinationKeptSourceGone: e => logger.LogMoveKeptDestinationSourceGone(e, source.ToString()),
                logSourceCheckFailed: e => logger.LogMoveSourceCheckFailed(e, source.ToString()),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // Best-effort rollback of a move's copy. Uses CancellationToken.None so cleanup still runs even when the move
    // was cancelled, and swallows (logs) failures so the caller still observes the original outcome/exception rather
    // than a rollback error.
    private async Task _RollbackMoveCopyAsync(BlobLocation destination)
    {
        try
        {
            await DeleteAsync(destination, CancellationToken.None).ConfigureAwait(false);
            logger.LogMoveFailedRolledBack(destination.ToString());
        }
        catch (Exception e)
        {
            logger.LogMoveRollbackFailed(e, destination.ToString());
        }
    }

    #endregion

    #region Exists

    public async ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        var (container, key) = BlobLocationResolver.Resolve(location, normalizer);
        var blobClient = blobServiceClient.GetBlobContainerClient(container).GetBlobClient(key);

        var response = await blobClient.ExistsAsync(cancellationToken).ConfigureAwait(false);

        return response.Value;
    }

    #endregion

    #region Download / Info

    public async ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        var (container, key) = BlobLocationResolver.Resolve(location, normalizer);
        var blobClient = blobServiceClient.GetBlobContainerClient(container).GetBlobClient(key);

        try
        {
            // Stream content and metadata together in a single network round trip (DownloadStreamingAsync
            // returns BlobDownloadStreamingResult carrying Content and Details.Metadata), avoiding
            // sequential GetPropertiesAsync + OpenReadAsync round trips. A missing blob/container 404s
            // here and maps to null below.
            var download = await blobClient
                .DownloadStreamingAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var details = download.Value.Details;
            var metadata = BlobStorageHelpers.ToUserMetadata(_ToMetadata(details.Metadata));

            return new(
                download.Value.Content,
                location.Path,
                metadata,
                details.ContentLength,
                string.IsNullOrEmpty(details.ContentType) ? null : details.ContentType
            );
        }
        catch (RequestFailedException e)
            when (e.ErrorCode == BlobErrorCode.BlobNotFound || e.ErrorCode == BlobErrorCode.ContainerNotFound)
        {
            return null;
        }
    }

    public async ValueTask<BlobInfo?> GetBlobInfoAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        // M3 fold: argument validation is owned by the BlobLocation constructor, so there is no IsNotNull vs
        // IsNotNullOrEmpty divergence between this method and the rest of the surface.
        var (container, key) = BlobLocationResolver.Resolve(location, normalizer);
        var blobClient = blobServiceClient.GetBlobContainerClient(container).GetBlobClient(key);

        Response<BlobProperties>? blobProperties;

        try
        {
            blobProperties = await blobClient
                .GetPropertiesAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }

        if (!blobProperties.HasValue)
        {
            return null;
        }

        var properties = blobProperties.Value;

        return new BlobInfo
        {
            BlobKey = key,
            Size = properties.ContentLength,
            Created = properties.CreatedOn,
            Modified = properties.LastModified,
            // M2 fold: the GetProperties response carries the per-blob metadata; surface the caller's keys only
            // (the framework uploadDate/extension keys are stripped). The list path strips identically, so the two
            // stay consistent.
            Metadata = BlobStorageHelpers.ToUserMetadata(_ToMetadata(properties.Metadata)),
        };
    }

    #endregion

    #region List

    public async ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);

        var (container, prefix) = BlobLocationResolver.ResolveQuery(query, normalizer);
        var containerClient = blobServiceClient.GetBlobContainerClient(container);

        // List omits per-object metadata by default; request the Metadata trait only when the caller opts in via
        // BlobQuery.IncludeMetadata so listings are uniform with the other providers. Without the trait the SDK returns
        // no metadata, so _ToBlobInfo yields a null Metadata.
        var traits = query.IncludeMetadata ? BlobTraits.Metadata : BlobTraits.None;

        // Unwrap the shared opaque envelope before handing the native cursor to the SDK, so a malformed/forged caller
        // token fails as a clean ArgumentException instead of surfacing a raw RequestFailedException.
        var nativeToken = BlobStorageHelpers.DecodeContinuationToken(query.ContinuationToken);

        // Request one native Azure page sized to PageSize, resuming from the native continuation token when present.
        var pages = containerClient
            .GetBlobsAsync(
                traits: traits,
                states: BlobStates.None,
                prefix: prefix,
                cancellationToken: cancellationToken
            )
            .AsPages(nativeToken, query.PageSize);

        await using var enumerator = pages.GetAsyncEnumerator(cancellationToken);

        try
        {
            if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                return BlobPage.Empty;
            }
        }
        catch (RequestFailedException e)
            when (e.Status == 404 && string.Equals(e.ErrorCode, "ContainerNotFound", StringComparison.Ordinal))
        {
            // A missing container lists as empty rather than throwing.
            return BlobPage.Empty;
        }

        var page = enumerator.Current;
        var items = new List<BlobInfo>(page.Values.Count);

        foreach (var blobItem in page.Values)
        {
            items.Add(_ToBlobInfo(blobItem));
        }

        // Wrap Azure's native ContinuationToken in the shared opaque envelope (symmetric with the decode above); an
        // empty/null native token marks the last page. The token is round-tripped by callers into a new BlobQuery.
        var continuationToken = string.IsNullOrEmpty(page.ContinuationToken)
            ? null
            : BlobStorageHelpers.EncodeContinuationToken(page.ContinuationToken);

        return new BlobPage(items, continuationToken);
    }

    // Projects an Azure BlobItem into the provider-agnostic BlobInfo, including any list-returned metadata. Zero-byte
    // blobs are intentionally NOT filtered out — an empty blob is a real, listable object on Azure.
    private static BlobInfo _ToBlobInfo(BlobItem blobItem)
    {
        return new BlobInfo
        {
            BlobKey = blobItem.Name,
            Size = blobItem.Properties.ContentLength ?? 0,
            Created = blobItem.Properties.CreatedOn ?? DateTimeOffset.MinValue,
            Modified = blobItem.Properties.LastModified ?? DateTimeOffset.MinValue,
            Metadata = BlobStorageHelpers.ToUserMetadata(_ToMetadata(blobItem.Metadata)),
        };
    }

    // Converts an Azure metadata dictionary (non-null string values) into the contract's read-only shape, or null
    // when empty so BlobInfo.Metadata stays absent rather than an empty dictionary.
    private static Dictionary<string, string>? _ToMetadata(IDictionary<string, string>? metadata)
    {
        if (metadata is not { Count: > 0 })
        {
            return null;
        }

        return new(metadata, StringComparer.Ordinal);
    }

    #endregion

    #region Presigned Urls

    /// <inheritdoc />
    /// <remarks>A SAS grants write permission but cannot constrain the request's content type or size.</remarks>
    public PresignedUploadConstraintKinds SupportedUploadConstraints => PresignedUploadConstraintKinds.None;

    /// <inheritdoc />
    /// <remarks>
    /// The <paramref name="options"/> are signed into the SAS as its <c>rscd</c> and <c>rsct</c> fields, which Azure
    /// returns as the response's <c>Content-Disposition</c> and <c>Content-Type</c>.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="expiry"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the <see cref="BlobServiceClient"/> cannot generate a SAS URI (no account key or user-delegation credentials).</exception>
    public async ValueTask<Uri> GetPresignedDownloadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        var presigned = await GetPresignedDownloadUrlWithExpiryAsync(location, expiry, options, cancellationToken)
            .ConfigureAwait(false);

        return presigned.Url;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="expiry"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the <see cref="BlobServiceClient"/> cannot generate a SAS URI (no account key or user-delegation credentials).</exception>
    public ValueTask<PresignedBlobUrl> GetPresignedDownloadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        return _GetPresignedUrlAsync(location, expiry, BlobSasPermissions.Read, options, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A SAS grants write permission but cannot constrain the request's content type or size, so
    /// <paramref name="constraints"/> is ignored.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="expiry"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the <see cref="BlobServiceClient"/> cannot generate a SAS URI (no account key or user-delegation credentials).</exception>
    public async ValueTask<Uri> GetPresignedUploadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    )
    {
        var presigned = await GetPresignedUploadUrlWithExpiryAsync(location, expiry, constraints, cancellationToken)
            .ConfigureAwait(false);

        return presigned.Url;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="expiry"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the <see cref="BlobServiceClient"/> cannot generate a SAS URI (no account key or user-delegation credentials).</exception>
    public ValueTask<PresignedBlobUrl> GetPresignedUploadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    )
    {
        return _GetPresignedUrlAsync(
            location,
            expiry,
            BlobSasPermissions.Create | BlobSasPermissions.Write,
            downloadOptions: null,
            cancellationToken
        );
    }

    /// <summary>Builds a SAS-signed presigned URL for a blob with the given permissions and expiry.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="expiry"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the <see cref="BlobServiceClient"/> was not built with signing credentials and cannot generate a SAS URI.
    /// </exception>
    private async ValueTask<PresignedBlobUrl> _GetPresignedUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        BlobSasPermissions permissions,
        PresignedDownloadOptions? downloadOptions,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Argument.IsPositive(expiry);

        // Route the validated location through the same BlobLocation seam as the data plane so the container/key are
        // validated and normalized identically.
        var (azureContainer, key) = BlobLocationResolver.Resolve(location, normalizer);

        var blobClient = blobServiceClient.GetBlobContainerClient(azureContainer).GetBlobClient(key);

        // The SAS encodes its expiry in whole seconds, dropping the fraction, so drop it here to report what is signed.
        var expiresAt = timeProvider.GetUtcNow().Add(expiry).TruncateToSeconds();

        var builder = new BlobSasBuilder
        {
            BlobContainerName = blobClient.BlobContainerName,
            BlobName = blobClient.Name,
            Resource = "b",
            ExpiresOn = expiresAt,
            // The SAS is a bearer credential; restrict it to HTTPS so it can't be replayed over plaintext HTTP.
            // When the client targets an http:// endpoint (an emulator such as Azurite), allow http too — the
            // emulator rejects an https-only (spr=https) SAS. Real Azure endpoints are https, so this stays
            // HTTPS-only in production.
            Protocol = string.Equals(blobClient.Uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                ? SasProtocol.Https
                : SasProtocol.HttpsAndHttp,
        };

        builder.SetPermissions(permissions);

        if (downloadOptions?.FileName is { } fileName)
        {
            builder.ContentDisposition = BlobStorageHelpers.BuildAttachmentContentDisposition(fileName);
        }

        if (downloadOptions?.ContentType is { } contentType)
        {
            builder.ContentType = contentType;
        }

        // Account-key (StorageSharedKeyCredential) clients can sign the SAS locally.
        if (blobClient.CanGenerateSasUri)
        {
            return new PresignedBlobUrl(blobClient.GenerateSasUri(builder), expiresAt);
        }

        // AAD / DefaultAzureCredential / Managed Identity clients have no account key, so fall back to a
        // user-delegation SAS. This requires the identity to hold an RBAC role granting
        // "Microsoft.Storage/storageAccounts/blobServices/generateUserDelegationKey" (e.g. "Storage Blob Delegator")
        // plus a data role for the GET/PUT itself. The delegation key — and therefore the SAS — is capped at 7 days.
        var userDelegationKey = await _GetUserDelegationKeyAsync(expiresAt, cancellationToken).ConfigureAwait(false);

        var sas = builder.ToSasQueryParameters(userDelegationKey, blobServiceClient.AccountName);
        var uriBuilder = new BlobUriBuilder(blobClient.Uri) { Sas = sas };

        return new PresignedBlobUrl(uriBuilder.ToUri(), expiresAt);
    }

    // Requesting a delegation key is a service round trip; one key signs any number of SAS tokens, so a page that
    // mints a URL per item would otherwise pay one round trip per URL. The cached key is reused while it outlives
    // the requested SAS expiry, and replaced (never extended) once a request needs a later expiry.
    private static readonly TimeSpan _MinDelegationKeyLifetime = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _delegationKeyLock = new(1, 1);
    private UserDelegationKey? _delegationKey;

    private async ValueTask<UserDelegationKey> _GetUserDelegationKeyAsync(
        DateTimeOffset sasExpiresOn,
        CancellationToken cancellationToken
    )
    {
        if (Volatile.Read(ref _delegationKey) is { } cached && cached.SignedExpiresOn >= sasExpiresOn)
        {
            return cached;
        }

        await _delegationKeyLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Another caller may have refreshed the key while this one waited.
            if (_delegationKey is { } refreshed && refreshed.SignedExpiresOn >= sasExpiresOn)
            {
                return refreshed;
            }

            // Ask for at least the minimum lifetime so short-lived SAS requests share one key, but never shorten a
            // longer requested expiry: the service rejects anything past 7 days, which maps to the error below.
            var minKeyExpiresOn = timeProvider.GetUtcNow().Add(_MinDelegationKeyLifetime);
            var keyExpiresOn = sasExpiresOn > minKeyExpiresOn ? sasExpiresOn : minKeyExpiresOn;

            UserDelegationKey key;

            try
            {
                var response = await blobServiceClient
                    .GetUserDelegationKeyAsync(startsOn: null, expiresOn: keyExpiresOn, cancellationToken)
                    .ConfigureAwait(false);

                key = response.Value;
            }
            // Azure.Core surfaces a single failed attempt as RequestFailedException and an exhausted retry sequence as an
            // AggregateException of them (a host that never resolves fails every attempt), so both shapes mean the same
            // thing here: the client cannot obtain a delegation key.
            catch (Exception e)
                when (e is RequestFailedException
                    || (
                        e is AggregateException aggregate
                        && aggregate.InnerExceptions.All(x => x is RequestFailedException)
                    )
                )
            {
                throw new InvalidOperationException(
                    "Unable to generate a presigned URL. The BlobServiceClient cannot sign with an account key and "
                        + "requesting a user-delegation key failed. Use a client built with an account key "
                        + "(StorageSharedKeyCredential), or a TokenCredential whose identity has the 'Storage Blob "
                        + "Delegator' role (plus a data role), and keep the requested expiry within 7 days.",
                    e
                );
            }

            Volatile.Write(ref _delegationKey, key);

            return key;
        }
        finally
        {
            _delegationKeyLock.Release();
        }
    }

    #endregion

    #region Dispose

    private bool _disposed;

    public ValueTask DisposeAsync()
    {
        // The keyed IPresignedUrlBlobStorage forward and the keyed IBlobStorage resolve to this same instance, so
        // the DI container tracks it twice and disposes it twice — guard so the dispose path stays idempotent. The
        // BlobServiceClient is owned by DI / the caller's clientFactory, not by this engine, so it is not disposed.
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _delegationKeyLock.Dispose();

        return ValueTask.CompletedTask;
    }

    #endregion
}

internal static partial class AzureBlobStorageLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "MoveFailedRolledBack",
        Level = LogLevel.Warning,
        Message = "Move failed for {Blob}, rolled back the destination copy"
    )]
    internal static partial void LogMoveFailedRolledBack(this ILogger logger, string blob);

    [LoggerMessage(
        EventId = 2,
        EventName = "MoveRollbackFailed",
        Level = LogLevel.Error,
        Message = "Move rollback failed for {Blob}: could not delete the copied blob; a duplicate may remain"
    )]
    internal static partial void LogMoveRollbackFailed(this ILogger logger, Exception exception, string blob);

    [LoggerMessage(
        EventId = 3,
        EventName = "FinishedDeletingFiles",
        Level = LogLevel.Trace,
        Message = "Finished deleting {FileCount} files in {Container} under prefix {Prefix}"
    )]
    internal static partial void LogFinishedDeletingFiles(
        this ILogger logger,
        int fileCount,
        string container,
        string? prefix
    );

    [LoggerMessage(
        EventId = 4,
        EventName = "DeleteAllPartialFailure",
        Level = LogLevel.Error,
        Message = "DeleteAllAsync failed after deleting {DeletedCount} files in {Container} under prefix {Prefix}"
    )]
    internal static partial void LogDeleteAllPartialFailure(
        this ILogger logger,
        Exception exception,
        int deletedCount,
        string container,
        string? prefix
    );

    [LoggerMessage(
        EventId = 5,
        EventName = "MoveKeptDestinationSourceGone",
        Level = LogLevel.Warning,
        Message = "Move source {Blob} was already gone after its delete faulted; kept the destination copy"
    )]
    internal static partial void LogMoveKeptDestinationSourceGone(
        this ILogger logger,
        Exception exception,
        string blob
    );

    [LoggerMessage(
        EventId = 6,
        EventName = "MoveSourceCheckFailed",
        Level = LogLevel.Warning,
        Message = "Could not verify move source {Blob} after its delete faulted; skipping the destination rollback (both copies may remain)"
    )]
    internal static partial void LogMoveSourceCheckFailed(this ILogger logger, Exception exception, string blob);
}
