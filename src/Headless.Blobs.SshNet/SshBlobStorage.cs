// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Serializer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Headless.Blobs.SshNet;

/// <summary>
/// <see cref="IBlobStorage"/> implementation backed by an SFTP server via the Renci SSH.NET library.
/// </summary>
/// <remarks>
/// <para>
/// Connections are managed by an internal <see cref="SftpClientPool"/> that the DI container owns; this engine never
/// disposes it. Every operation routes its address through <see cref="BlobLocationResolver"/>, so path security
/// (traversal, control characters, absolute paths, reserved sidecar suffix) is enforced once at
/// <see cref="BlobLocation"/>/<see cref="BlobQuery"/> construction and provider normalization is applied in a single
/// seam — no method re-implements key building (folds H3).
/// </para>
/// <para>
/// SFTP has no native per-file metadata, so metadata is stored in a companion "sidecar" file next to the blob
/// (<c>"&lt;blobpath&gt;" + <see cref="BlobStorageHelpers.SidecarSuffix"/></c>). Writes are content-first, then the
/// sidecar; a missing sidecar reads as no metadata. Reading metadata or info costs an extra round trip
/// (acknowledged). Sidecars are filtered from <see cref="ListAsync"/> and are deleted/moved/copied alongside their
/// blob so re-uploading a key without metadata cannot resurrect stale metadata.
/// </para>
/// <para>
/// SFTP supports no server-side pagination: <see cref="ListAsync"/> recursively enumerates, sorts by key, and encodes
/// a lexicographic <i>start-after-key</i> continuation token. Full enumeration re-scans per page (an emulated tier,
/// weaker stability than S3/Azure native tokens). Non-seekable upload streams are passed through to the SFTP write
/// stream without buffering; seekable streams are rewound to position 0 first. An upload whose source is not a
/// <see cref="MemoryStream"/> takes its connection from <see cref="SftpClientPool.UploadStreams"/>.
/// </para>
/// </remarks>
internal sealed partial class SshBlobStorage(
    SftpClientPool pool,
    IBlobNamingNormalizer normalizer,
    IJsonSerializer serializer,
    IOptionsMonitor<SshBlobStorageOptions> options,
    TimeProvider timeProvider,
    ILogger<SshBlobStorage> logger
) : IBlobStorage, IStorageJsonOptionsSource
{
    public JsonSerializerOptions StorageJsonOptions { get; init; } = JsonConstants.DefaultStorageJsonOptions;

    // Writes create only container-relative parent directories; a missing top-level container directory throws.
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

        var (blobPath, sidecarPath) = _ResolvePaths(location);

        logger.LogSavingBlob(blobPath);

        // Rewind seekable streams; non-seekable streams pass through to the SFTP write stream unbuffered.
        if (content.CanSeek && content.Position != 0)
        {
            content.Seek(0, SeekOrigin.Begin);
        }

        // Copies the caller's metadata (never mutated) and layers the framework keys on top; uploadDate is what
        // GetBlobInfoAsync uses to recover the blob's Created timestamp.
        var payload = BlobStorageHelpers.BuildEffectiveMetadata(metadata, timeProvider.GetUtcNow(), location.Path);

        // A source that is not in memory is read while the client is held, at the sender's pace: a signed-URL request
        // body arrives as fast as the client sends it, even when buffered and seekable. Those uploads take the upload
        // pool, so a slow sender never holds a connection the store's deletes, listings, or info reads need.
        var uploadPool = content is MemoryStream ? pool : pool.UploadStreams;
        var client = await uploadPool.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReplaceBlobAsync(
                    client,
                    blobPath,
                    sidecarPath,
                    async (contentTemp, sidecarTemp, ct) =>
                    {
                        // Content first, creating only container-relative parent directories on demand. The top-level
                        // container must already exist because explicit container lifecycle lives on
                        // IBlobContainerManager.
                        try
                        {
                            await _WriteAllAsync(client, contentTemp, content, ct).ConfigureAwait(false);
                        }
                        catch (SftpPathNotFoundException e)
                        {
                            logger.LogErrorSavingBlobCreatingDirectory(e, blobPath);
                            await _EnsureParentDirectoryAsync(client, blobPath, ct).ConfigureAwait(false);
                            await _WriteAllAsync(client, contentTemp, content, ct).ConfigureAwait(false);
                        }

                        await _WriteSidecarAsync(client, sidecarTemp, payload, ct).ConfigureAwait(false);

                        return true;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            await uploadPool.ReleaseAsync(client).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Replaces the blob at <paramref name="blobPath"/> and its sidecar through temporary siblings that
    /// <paramref name="writeAsync"/> fills; it returns whether it wrote a sidecar, and returning
    /// <see langword="false"/> means it never created the sidecar temporary.
    /// </summary>
    /// <remarks>
    /// Each temporary is renamed over its final path only after every write succeeded, so a fault or cancellation
    /// midway leaves the previous blob and its metadata untouched. The temporaries end in the sidecar suffix, so
    /// listings and deletes skip them.
    /// </remarks>
    internal async Task ReplaceBlobAsync(
        ISftpClient client,
        string blobPath,
        string sidecarPath,
        Func<string, string, CancellationToken, Task<bool>> writeAsync,
        CancellationToken cancellationToken
    )
    {
        var contentTemp = BlobStorageHelpers.BuildTempUploadPath(blobPath);
        var sidecarTemp = BlobStorageHelpers.BuildTempUploadPath(blobPath);

        // Each temporary counts as present until its rename returns, so a failure at any step still removes every
        // partial write, while a successful replace spends no remove request on a path that is already gone.
        var contentTempPending = true;
        var sidecarTempPending = true;

        try
        {
            var hasSidecar = await writeAsync(contentTemp, sidecarTemp, cancellationToken).ConfigureAwait(false);
            sidecarTempPending = hasSidecar;

            // Content rename first, then sidecar: a crash between the two pairs the new content with the old
            // metadata rather than the reverse. Once the content is replaced the sidecar must follow, so its
            // rename or removal ignores cancellation.
            await _ReplaceFileAsync(client, contentTemp, blobPath, cancellationToken).ConfigureAwait(false);
            contentTempPending = false;

            if (hasSidecar)
            {
                await _ReplaceFileAsync(client, sidecarTemp, sidecarPath, CancellationToken.None).ConfigureAwait(false);
                sidecarTempPending = false;
            }
            else
            {
                // A blob replaced without metadata must not inherit the previous occupant's sidecar.
                await _DeleteFileIfExistsAsync(client, sidecarPath, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            // After a failure, remove the partial writes; the request token may already be cancelled, so the
            // cleanup does not use it.
            if (contentTempPending)
            {
                await _DeleteTempFileAsync(client, contentTemp).ConfigureAwait(false);
            }

            if (sidecarTempPending)
            {
                await _DeleteTempFileAsync(client, sidecarTemp).ConfigureAwait(false);
            }
        }
    }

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
                options.CurrentValue.MaxConcurrentOperations,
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
        var (blobPath, sidecarPath) = _ResolvePaths(location);

        logger.LogDeletingBlob(blobPath);

        var client = await pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var deleted = await _DeleteFileIfExistsAsync(client, blobPath, cancellationToken).ConfigureAwait(false);

            // Remove the metadata sidecar alongside the blob so a later re-upload of the same key without metadata
            // cannot resurrect stale metadata. Once the blob delete has finished, sidecar cleanup runs uncancelled and
            // best-effort so a late cancellation or cleanup fault neither orphans the sidecar nor reports a completed
            // delete as failed.
            await _DeleteSidecarBestEffortAsync(client, sidecarPath).ConfigureAwait(false);

            return deleted;
        }
        finally
        {
            await pool.ReleaseAsync(client).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(container);
        Argument.IsNotNull(paths);

        return await BlobStorageHelpers
            .RunBulkAsync(
                container,
                paths,
                options.CurrentValue.MaxConcurrentOperations,
                static path => path,
                async (location, _, ct) => await DeleteAsync(location, ct).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);

        // Resolve container + prefix through the single seam (the prefix was already path-security validated at
        // BlobQuery construction), so delete-by-prefix cannot escape into traversal or an un-normalized container.
        var (container, prefix) = BlobLocationResolver.ResolveQuery(query, normalizer);

        logger.LogDeletingAllByPrefix(prefix);

        var client = await pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Narrow enumeration to the deepest safe directory implied by prefix (matching ListAsync), instead of
            // walking the entire container root over SFTP.
            var (startDirectory, relativePrefix) = GetEnumerationScope(container, prefix);

            // Collect matches first, then delete: deleting while enumerating would mutate the directory under the
            // recursive listing. Sidecars are removed only after their owning blob delete succeeds.
            var toDelete = new List<string>();
            var count = 0;

            await foreach (
                var (key, _) in _EnumerateBlobsAsync(client, startDirectory, relativePrefix, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                // Sidecars are deleted as companions of their blob, never matched directly.
                if (BlobStorageHelpers.IsSidecarKey(key))
                {
                    continue;
                }

                if (prefix is not null && !key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                toDelete.Add(_CombinePath(container, key));
            }

            // Attempt every matched entry even after a failure: per-entry errors are collected and surfaced as one
            // AggregateException at the end (the uniform DeleteAll contract), so one bad entry cannot abort the rest.
            List<Exception>? failures = null;

            foreach (var blobPath in toDelete)
            {
                try
                {
                    if (await _DeleteFileIfExistsAsync(client, blobPath, cancellationToken).ConfigureAwait(false))
                    {
                        count++;
                    }
                }
                catch (OperationCanceledException oce)
                    when (oce.CancellationToken == cancellationToken || cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    (failures ??= []).Add(e);
                    continue;
                }

                // Remove the companion sidecar only after the blob itself is gone; a refused blob keeps its metadata.
                await _DeleteSidecarBestEffortAsync(client, blobPath + BlobStorageHelpers.SidecarSuffix)
                    .ConfigureAwait(false);
            }

            if (failures is { Count: > 0 })
            {
                throw new AggregateException($"DeleteAllAsync failed for {failures.Count} blob(s).", failures);
            }

            return count;
        }
        finally
        {
            await pool.ReleaseAsync(client).ConfigureAwait(false);
        }
    }

    #endregion

    #region Move / Copy

    public async ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Move is a non-atomic copy-then-delete (folds L4) that rejects an occupied destination: an existing
        // destination is never overwritten (Move returns false), and the source is removed only after the copy
        // succeeds. The metadata sidecar moves with the blob (CopyAsync copies it, DeleteAsync removes the
        // source's). The source delete is two-step (blob file, then sidecar), so a sidecar-second fault can leave
        // the source blob already gone — the shared helper rolls the destination copy back only when the source
        // blob is confirmed intact (see MoveViaCopyThenDeleteAsync).
        var (sourceBlobPath, sourceSidecarPath) = _ResolvePaths(source);

        if (string.Equals(sourceBlobPath, _ResolvePaths(destination).BlobPath, StringComparison.Ordinal))
        {
            // A resolved self-move is a no-op: copy-then-delete on the same path would zero then delete the blob.
            return true;
        }

        return await BlobStorageHelpers
            .MoveViaCopyThenDeleteAsync(
                destinationExistsAsync: ct => ExistsAsync(destination, ct),
                copyAsync: ct => CopyAsync(source, destination, ct),
                deleteSourceAsync: ct => DeleteAsync(source, ct),
                sourceExistsAsync: ct => ExistsAsync(source, ct),
                rollbackDestinationAsync: async deleteException =>
                {
                    logger.LogMoveRollback(deleteException, source.ToString(), destination.ToString());

                    // Compensating delete so the original is preserved; swallow a rollback failure (best-effort).
                    try
                    {
                        await DeleteAsync(destination, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception rollbackError)
                    {
                        logger.LogMoveRollbackFailed(rollbackError, destination.ToString());
                    }
                },
                logDestinationKeptSourceGone: e =>
                    logger.LogMoveKeptDestinationSourceGone(e, sourceBlobPath, sourceSidecarPath),
                logSourceCheckFailed: e => logger.LogMoveSourceCheckFailed(e, sourceBlobPath),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Exists

    public async ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        var (blobPath, _) = _ResolvePaths(location);

        logger.LogCheckingBlobExists(blobPath);

        var client = await pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // SFTP's own exists answers true for a directory, but a directory is not a blob: GetBlobInfoAsync and the
            // other providers report it missing, and a move must not treat a directory key as an occupied destination.
            var file = await client.GetAsync(blobPath, cancellationToken).ConfigureAwait(false);

            return !file.IsDirectory;
        }
        catch (SftpPathNotFoundException)
        {
            return false;
        }
        finally
        {
            await pool.ReleaseAsync(client).ConfigureAwait(false);
        }
    }

    #endregion

    #region Download / Info

    public async ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        var (blobPath, sidecarPath) = _ResolvePaths(location);

        logger.LogGettingFileStream(blobPath);

        // The returned stream holds its client at the reader's pace, so it comes from the read-stream pool and never
        // takes a connection the store's own operations need.
        var streamPool = pool.ReadStreams;
        var client = await streamPool.AcquireAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var file = await client.GetAsync(blobPath, cancellationToken).ConfigureAwait(false);

            if (file.IsDirectory)
            {
                logger.LogBlobInfoIsDirectory(blobPath);
                await streamPool.ReleaseAsync(client).ConfigureAwait(false);

                return null;
            }

            // Read the sidecar first (fully consumed and its handle closed) so the content handle below is free to own
            // the pooled client until the caller disposes the returned stream.
            var metadata = await _ReadSidecarAsync(client, sidecarPath, cancellationToken).ConfigureAwait(false);

            var sftpStream = await client
                .OpenAsync(blobPath, FileMode.Open, FileAccess.Read, cancellationToken)
                .ConfigureAwait(false);

            var wrappedStream = new PooledClientStream(sftpStream, client, streamPool);

            return new BlobDownloadResult(wrappedStream, location.Path, BlobStorageHelpers.ToUserMetadata(metadata));
        }
        catch (SftpPathNotFoundException ex)
        {
            logger.LogFileStreamNotFound(ex, blobPath);
            await streamPool.ReleaseAsync(client).ConfigureAwait(false);

            return null;
        }
        catch
        {
            await streamPool.ReleaseAsync(client).ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<BlobInfo?> GetBlobInfoAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        // Resolve through the single seam (folds H3 on this path too): the key is validated + normalized identically
        // to where the blob was written, so info and upload address the same file.
        var (container, key) = BlobLocationResolver.Resolve(location, normalizer);
        var blobPath = _CombinePath(container, key);
        var sidecarPath = blobPath + BlobStorageHelpers.SidecarSuffix;

        logger.LogGettingBlobInfo(blobPath);

        var client = await pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ISftpFile file;

            try
            {
                file = await client.GetAsync(blobPath, cancellationToken).ConfigureAwait(false);
            }
            catch (SftpPathNotFoundException ex)
            {
                logger.LogBlobInfoNotFound(ex, blobPath);

                return null;
            }

            if (file.IsDirectory)
            {
                logger.LogBlobInfoIsDirectory(blobPath);

                return null;
            }

            var metadata = await _ReadSidecarAsync(client, sidecarPath, cancellationToken).ConfigureAwait(false);

            return _ToBlobInfo(file, key, metadata);
        }
        finally
        {
            await pool.ReleaseAsync(client).ConfigureAwait(false);
        }
    }

    #endregion

    #region List

    public async ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);

        var (container, prefix) = BlobLocationResolver.ResolveQuery(query, normalizer);

        var startAfter = BlobStorageHelpers.DecodeContinuationToken(query.ContinuationToken);

        var client = await pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // SFTP has no server-side listing filter, but a path-like prefix can still start recursion at the deepest
            // safe directory implied by that prefix. File-name-only prefixes fall back to the container root.
            var (startDirectory, relativePrefix) = GetEnumerationScope(container, prefix);

            // Hold at most PageSize+1 items so a full window signals that a further page remains. Compute the +1 in
            // long space and clamp the initial capacity so a caller passing PageSize == int.MaxValue ("everything in
            // one page") cannot overflow the capacity/threshold into a negative value.
            var windowLimit = (long)query.PageSize + 1;
            var pageWindow = new List<BlobInfo>((int)Math.Min(windowLimit, 1024));

            // Index of the largest key in a full window. Most keys past that point are rejected against it, so the
            // window is rescanned only after a replacement changes its largest key, not once per file.
            var maxIndex = -1;

            await foreach (
                var (key, file) in _EnumerateBlobsAsync(client, startDirectory, relativePrefix, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                if (BlobStorageHelpers.IsSidecarKey(key))
                {
                    continue;
                }

                if (prefix is not null && !key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                if (startAfter is not null && string.CompareOrdinal(key, startAfter) <= 0)
                {
                    continue;
                }

                if (pageWindow.Count >= windowLimit)
                {
                    if (maxIndex < 0)
                    {
                        maxIndex = BlobStorageHelpers.IndexOfMaxKey(pageWindow, static item => item.BlobKey);
                    }

                    if (string.CompareOrdinal(key, pageWindow[maxIndex].BlobKey) >= 0)
                    {
                        continue;
                    }
                }

                // List omits per-object metadata by default (it would cost a sidecar read per file); it is populated
                // post-trim only when the caller opts in via BlobQuery.IncludeMetadata. GetBlobInfoAsync remains the
                // authoritative source for Metadata and the sidecar-derived Created timestamp.
                var item = _ToBlobInfo(file, key, metadata: null);

                if (pageWindow.Count < windowLimit)
                {
                    pageWindow.Add(item);
                    continue;
                }

                pageWindow[maxIndex] = item;
                maxIndex = BlobStorageHelpers.IndexOfMaxKey(pageWindow, static item => item.BlobKey);
            }

            pageWindow.Sort(static (a, b) => string.CompareOrdinal(a.BlobKey, b.BlobKey));

            string? continuationToken = null;

            if (pageWindow.Count > query.PageSize)
            {
                pageWindow.RemoveAt(pageWindow.Count - 1);
                continuationToken = BlobStorageHelpers.EncodeContinuationToken(pageWindow[^1].BlobKey);
            }

            // Populate metadata only for the final page entries when the caller opts in: one sidecar read per
            // returned blob (not per enumerated file), reusing the acquired client. This also recovers the accurate
            // sidecar-derived Created timestamp that the default null-metadata path falls back to last-write-time for.
            if (query.IncludeMetadata)
            {
                for (var i = 0; i < pageWindow.Count; i++)
                {
                    var current = pageWindow[i];
                    var sidecarPath = _CombinePath(container, current.BlobKey) + BlobStorageHelpers.SidecarSuffix;
                    var rawMetadata = await _ReadSidecarAsync(client, sidecarPath, cancellationToken)
                        .ConfigureAwait(false);

                    pageWindow[i] = new BlobInfo
                    {
                        BlobKey = current.BlobKey,
                        Created = BlobStorageHelpers.ParseUploadDate(rawMetadata, fallback: current.Modified),
                        Modified = current.Modified,
                        Size = current.Size,
                        Metadata = BlobStorageHelpers.ToUserMetadata(rawMetadata),
                    };
                }
            }

            return new BlobPage(pageWindow, continuationToken);
        }
        finally
        {
            await pool.ReleaseAsync(client).ConfigureAwait(false);
        }
    }

    #endregion

    #region Path / Sidecar Helpers

    private (string BlobPath, string SidecarPath) _ResolvePaths(BlobLocation location)
    {
        var (container, key) = BlobLocationResolver.Resolve(location, normalizer);
        var blobPath = _CombinePath(container, key);

        return (blobPath, blobPath + BlobStorageHelpers.SidecarSuffix);
    }

    private static string _CombinePath(string container, string key)
    {
        return string.IsNullOrEmpty(key) ? container : $"{container}/{key}";
    }

    internal static (string Directory, string RelativePrefix) GetEnumerationScope(string container, string? prefix)
    {
        var prefixDirectory = BlobStorageHelpers.GetPrefixDirectory(prefix);

        return prefixDirectory.Length == 0
            ? (container, "")
            : ($"{container}/{prefixDirectory[..^1]}", prefixDirectory);
    }

    private async Task _WriteSidecarAsync(
        ISftpClient client,
        string sidecarPath,
        IReadOnlyDictionary<string, string> payload,
        CancellationToken cancellationToken
    )
    {
        var bytes = serializer.SerializeToBytes(payload)!;

        await using var sidecarStream = await client
            .OpenAsync(sidecarPath, FileMode.Create, FileAccess.Write, cancellationToken)
            .ConfigureAwait(false);

        await sidecarStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<string, string>?> _ReadSidecarAsync(
        ISftpClient client,
        string sidecarPath,
        CancellationToken cancellationToken
    )
    {
        Stream sidecarStream;

        try
        {
            sidecarStream = await client
                .OpenAsync(sidecarPath, FileMode.Open, FileAccess.Read, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            // A missing sidecar reads as no metadata (blob written out-of-band, or before metadata support).
            return null;
        }

        await using (sidecarStream.ConfigureAwait(false))
        {
            await using var buffer = new MemoryStream();
            await sidecarStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

            if (buffer.Length == 0)
            {
                return null;
            }

            // Deserialize straight out of the buffered bytes. The serializer reads ReadOnlyMemory, and GetBuffer is
            // safe on a parameterless MemoryStream (always publicly visible), so ToArray would only add a second full
            // copy of the sidecar payload.
            var payload = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);

            return serializer.Deserialize<Dictionary<string, string>>(payload);
        }
    }

    private static async Task _WriteAllAsync(
        ISftpClient client,
        string blobPath,
        Stream content,
        CancellationToken cancellationToken
    )
    {
        await using var sftpFileStream = await client
            .OpenAsync(blobPath, FileMode.Create, FileAccess.Write, cancellationToken)
            .ConfigureAwait(false);

        await content.CopyToAsync(sftpFileStream, cancellationToken).ConfigureAwait(false);
    }

    private async Task _EnsureParentDirectoryAsync(ISftpClient client, string path, CancellationToken cancellationToken)
    {
        var lastSlash = path.LastIndexOf('/', StringComparison.Ordinal);

        if (lastSlash <= 0)
        {
            // Top-level file (no parent directory beyond the connection root).
            return;
        }

        var directory = path[..lastSlash];

        // The segments come from the already-resolved (validated + normalized) blob path, so directory creation can
        // never act on a raw, un-validated segment — this is the upload/move half of the H3 fold.
        var segments = directory.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0)
        {
            return;
        }

        var current = string.Empty;

        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            current = current.Length == 0 ? segment : $"{current}/{segment}";

            if (await client.ExistsAsync(current, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (i == 0)
            {
                // The data plane never auto-creates the top-level container (same rule as the FileSystem provider,
                // which throws DirectoryNotFoundException here too). The type matters: an SftpPathNotFoundException
                // is indistinguishable from a genuine remote lookup miss, so a caller — or CopyAsync's own
                // source-not-found handling — would misread this provisioning error as a missing blob.
                throw new DirectoryNotFoundException(
                    $"Blob container '{segment}' does not exist. Ensure it through IBlobContainerManager before writing."
                );
            }

            logger.LogCreatingContainerSegment(segment);

            try
            {
                await client.CreateDirectoryAsync(current, cancellationToken).ConfigureAwait(false);
            }
            catch (SshException)
            {
                // A concurrent upload may have created this directory between the existence check and the create;
                // tolerate that race, but rethrow if the directory still does not exist.
                if (!await client.ExistsAsync(current, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }
            }
        }
    }

    /// <summary>Renames <paramref name="source"/> over <paramref name="destination"/>, replacing it.</summary>
    /// <remarks>
    /// SFTP's own rename fails when the destination exists, so the replace uses OpenSSH's <c>posix-rename</c>
    /// extension, which swaps the file in one step: a reader sees the old content or the new, never neither. A server
    /// without the extension gets move-aside-then-rename, which leaves a short window in which the blob is absent but
    /// never exposes a partial write and never loses the previous blob when the rename fails.
    /// </remarks>
    private async Task _ReplaceFileAsync(
        ISftpClient client,
        string source,
        string destination,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
#pragma warning disable CA1849 // RenameFileAsync has no posix flag; the synchronous overload is the only posix-rename API.
            client.RenameFile(source, destination, isPosix: true);
#pragma warning restore CA1849
        }
        catch (NotSupportedException)
        {
            await _ReplaceWithBackupAsync(client, source, destination).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Replaces <paramref name="destination"/> on a server without <c>posix-rename</c>. Deleting the old file before the
    /// rename lost both copies when the rename failed (the caller then deletes the temp file too), so the old file is
    /// moved aside first and put back if the new one cannot take its place. Once the swap starts it runs to the end,
    /// so the request token is not used.
    /// </summary>
    private async Task _ReplaceWithBackupAsync(ISftpClient client, string source, string destination)
    {
        var backup = BlobStorageHelpers.BuildTempUploadPath(destination);
        bool hasBackup;

        try
        {
            await client.RenameFileAsync(destination, backup, CancellationToken.None).ConfigureAwait(false);
            hasBackup = true;
        }
        catch (SftpPathNotFoundException)
        {
            hasBackup = false;
        }

        try
        {
            await client.RenameFileAsync(source, destination, CancellationToken.None).ConfigureAwait(false);
        }
        catch when (hasBackup)
        {
            await client.RenameFileAsync(backup, destination, CancellationToken.None).ConfigureAwait(false);

            throw;
        }

        // The replacement is already live at destination, so cleaning up the old backup must not fail the replace or
        // skip the companion sidecar swap.
        if (hasBackup)
        {
            await _DeleteTempFileAsync(client, backup).ConfigureAwait(false);
        }
    }

    private async Task _DeleteSidecarBestEffortAsync(ISftpClient client, string sidecarPath)
    {
        try
        {
            await _DeleteFileIfExistsAsync(client, sidecarPath, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SshException e)
        {
            logger.LogFailedToDeleteSidecar(e, sidecarPath);
        }
    }

    private async Task _DeleteTempFileAsync(ISftpClient client, string path)
    {
        try
        {
            await _DeleteFileIfExistsAsync(client, path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SshException e)
        {
            logger.LogFailedToDeleteTempFile(e, path);
        }
    }

    private static async Task<bool> _DeleteFileIfExistsAsync(
        ISftpClient client,
        string path,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await client.DeleteFileAsync(path, cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (SftpPathNotFoundException)
        {
            return false;
        }
        catch (SftpException)
        {
            // OpenSSH refuses to remove a directory with a generic SSH_FX_FAILURE (Linux unlink answers EISDIR), the
            // same status a real failure on a file carries. A directory is not a blob, so a delete of its key reports
            // not-found as ExistsAsync and the other providers do; any other refusal keeps its exception.
            if (await _IsDirectoryAsync(client, path, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            throw;
        }
    }

    private static async Task<bool> _IsDirectoryAsync(
        ISftpClient client,
        string path,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var file = await client.GetAsync(path, cancellationToken).ConfigureAwait(false);

            return file.IsDirectory;
        }
        catch (SftpException)
        {
            // The stat failed too: report "not a directory" so the caller rethrows the original delete failure.
            return false;
        }
    }

    #endregion

    #region Enumeration

    /// <summary>
    /// Recursively yields every regular file under <paramref name="sftpDirectory"/> as
    /// <c>(container-relative key, file)</c>. The relative key is tracked through the recursion rather than derived
    /// from absolute paths, so it is independent of the connection's working directory.
    /// </summary>
    private async IAsyncEnumerable<(string ObjectKey, ISftpFile File)> _EnumerateBlobsAsync(
        ISftpClient client,
        string sftpDirectory,
        string relativePrefix,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        IAsyncEnumerable<ISftpFile> files;

        try
        {
            files = client.ListDirectoryAsync(sftpDirectory, cancellationToken);
        }
        catch (SftpPathNotFoundException)
        {
            logger.LogDirectoryNotFound(sftpDirectory);
            yield break;
        }

        await foreach (var file in _SafeListDirectoryAsync(files, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (file.Name is "." or "..")
            {
                continue;
            }

            var relativeKey = relativePrefix.Length == 0 ? file.Name : $"{relativePrefix}{file.Name}";

            if (file.IsDirectory)
            {
                await foreach (
                    var item in _EnumerateBlobsAsync(
                            client,
                            $"{sftpDirectory}/{file.Name}",
                            $"{relativeKey}/",
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    yield return item;
                }

                continue;
            }

            if (!file.IsRegularFile)
            {
                continue;
            }

            yield return (relativeKey, file);
        }
    }

    private static async IAsyncEnumerable<ISftpFile> _SafeListDirectoryAsync(
        IAsyncEnumerable<ISftpFile> files,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var enumerator = files.GetAsyncEnumerator(cancellationToken);
        await using (enumerator.ConfigureAwait(false))
        {
            while (true)
            {
                bool hasNext;

                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (SftpPathNotFoundException)
                {
                    // Directory was deleted during iteration - stop enumeration.
                    yield break;
                }

                if (!hasNext)
                {
                    break;
                }

                yield return enumerator.Current;
            }
        }
    }

    #endregion

    #region Mapping / Tokens

    private static BlobInfo _ToBlobInfo(ISftpFile file, string objectKey, IReadOnlyDictionary<string, string>? metadata)
    {
        var modified = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);

        return new BlobInfo
        {
            BlobKey = objectKey,
            // Prefer the sidecar's recorded upload date when present; otherwise SFTP only exposes the last-write time.
            // Created reads the raw sidecar (framework keys intact); the returned Metadata exposes caller keys only.
            Created = BlobStorageHelpers.ParseUploadDate(metadata, fallback: modified),
            Modified = modified,
            Size = file.Length,
            Metadata = BlobStorageHelpers.ToUserMetadata(metadata),
        };
    }

    #endregion

    public ValueTask DisposeAsync()
    {
        // The pool is a DI-owned singleton shared with the container manager - it is not disposed here.
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Wrapper stream that releases the SFTP client back to the pool when disposed.
/// Allows the caller to own the stream lifetime while properly managing the pooled client.
/// </summary>
file sealed class PooledClientStream(Stream innerStream, ISftpClient client, SftpClientPool pool) : Stream
{
    private bool _disposed;

    public override bool CanRead => innerStream.CanRead;
    public override bool CanSeek => innerStream.CanSeek;
    public override bool CanWrite => innerStream.CanWrite;
    public override long Length => innerStream.Length;

    public override long Position
    {
        get => innerStream.Position;
        set => innerStream.Position = value;
    }

    public override void Flush()
    {
        innerStream.Flush();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return innerStream.Read(buffer, offset, count);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        return innerStream.Seek(offset, origin);
    }

    public override void SetLength(long value)
    {
        innerStream.SetLength(value);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        innerStream.Write(buffer, offset, count);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return innerStream.ReadAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return innerStream.ReadAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return innerStream.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return innerStream.WriteAsync(buffer, cancellationToken);
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        return innerStream.FlushAsync(cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            try
            {
                innerStream.Dispose();
            }
            finally
            {
                pool.Release(client);
                _disposed = true;
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            try
            {
                await innerStream.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await pool.ReleaseAsync(client).ConfigureAwait(false);
                _disposed = true;
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
