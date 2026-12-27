// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Serializer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Blobs.FileSystem;

/// <summary>
/// <see cref="IBlobStorage"/> implementation backed by the local file system.
/// </summary>
/// <remarks>
/// <para>
/// All blobs are stored under the directory configured via <see cref="FileSystemBlobStorageOptions.BaseDirectoryPath"/>.
/// Every operation — including <see cref="GetBlobInfoAsync"/> — turns its <see cref="BlobLocation"/> into a backend
/// key through the single <see cref="BlobLocationResolver"/> seam, then maps the resolved key to a path under the base
/// directory and re-verifies the resolved full path stays inside it. A blob name that would escape the base directory
/// (traversal, absolute path) throws <see cref="ArgumentException"/> before any disk access (H2).
/// </para>
/// <para>
/// Blob metadata is stored in a companion ("sidecar") file next to the content, named
/// <c>"&lt;blob&gt;" + <see cref="BlobStorageHelpers.SidecarSuffix"/></c>. The write order is content-first then
/// sidecar, so a crash between the two reads back as a blob with no metadata rather than corrupt state. Sidecars are
/// excluded from every listing and are deleted/moved with their blob, so re-uploading a key without metadata cannot
/// resurrect a stale sidecar. Container/bucket lifecycle is not part of this data-plane type — it lives on the
/// separately-registered <see cref="FileSystemBlobContainerManager"/> capability; <see cref="UploadAsync"/> still
/// creates the intermediate path directories inherent to writing a blob.
/// </para>
/// </remarks>
internal sealed class FileSystemBlobStorage : IBlobStorage, IStorageJsonOptionsSource
{
    private readonly string _basePath;
    private readonly IJsonSerializer _serializer;
    private readonly IBlobNamingNormalizer _normalizer;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public JsonSerializerOptions StorageJsonOptions { get; init; } = JsonConstants.DefaultStorageJsonOptions;

    public FileSystemBlobStorage(
        IOptions<FileSystemBlobStorageOptions> optionsAccessor,
        IJsonSerializer serializer,
        IBlobNamingNormalizer normalizer,
        TimeProvider? timeProvider = null,
        ILogger<FileSystemBlobStorage>? logger = null
    )
    {
        Argument.IsNotNull(optionsAccessor);
        _basePath = optionsAccessor.Value.BaseDirectoryPath.NormalizePath().EnsureEndsWith(Path.DirectorySeparatorChar);
        _serializer = Argument.IsNotNull(serializer);
        _normalizer = Argument.IsNotNull(normalizer);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<FileSystemBlobStorage>.Instance;
    }

    // UploadAsync refuses a missing container directory (only intermediate path directories are created on write).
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
        cancellationToken.ThrowIfCancellationRequested();

        var (container, key, fullPath) = _ResolveLocation(location);
        var containerDirectory = _ContainerDirectory(container);

        if (!Directory.Exists(containerDirectory))
        {
            throw new DirectoryNotFoundException(
                $"Blob container '{container}' does not exist. Ensure it through IBlobContainerManager before uploading."
            );
        }

        var directory = Path.GetDirectoryName(fullPath);

        if (!string.IsNullOrEmpty(directory))
        {
            // Intermediate path creation is inherent to writing a blob; the top-level container was verified above.
            Directory.CreateDirectory(directory);
        }

        await _ReplaceBlobAsync(
                fullPath,
                async (contentTemp, sidecarTemp, ct) =>
                {
                    var streamOptions = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        Options = FileOptions.Asynchronous,
                    };

                    var fileStream = new FileStream(contentTemp, streamOptions);

                    try
                    {
                        if (content.CanSeek)
                        {
                            content.Position = 0;
                        }

                        await content.CopyToAsync(fileStream, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        await fileStream.DisposeAsync().ConfigureAwait(false);
                    }

                    await _WriteSidecarAsync(sidecarTemp, key, metadata, ct).ConfigureAwait(false);

                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the blob at <paramref name="fullPath"/> and its sidecar through temporary siblings that
    /// <paramref name="writeAsync"/> fills; it returns whether it wrote a sidecar.
    /// </summary>
    /// <remarks>
    /// Each temporary is renamed over its final path only after every write succeeded, so a fault or cancellation
    /// midway leaves the previous blob and its metadata untouched, and a reader opens either the old file or the new
    /// one, never a half-written file. The temporaries end in the sidecar suffix, so listings and deletes skip them.
    /// </remarks>
    private async ValueTask _ReplaceBlobAsync(
        string fullPath,
        Func<string, string, CancellationToken, ValueTask<bool>> writeAsync,
        CancellationToken cancellationToken
    )
    {
        var contentTemp = BlobStorageHelpers.BuildTempUploadPath(fullPath);
        var sidecarTemp = BlobStorageHelpers.BuildTempUploadPath(fullPath);

        try
        {
            var hasSidecar = await writeAsync(contentTemp, sidecarTemp, cancellationToken).ConfigureAwait(false);
            var sidecarPath = fullPath + BlobStorageHelpers.SidecarSuffix;

            // Content first, then sidecar: a crash between the two renames pairs the new content with the old
            // metadata, the same window the provider documents for a crash between the two writes.
            File.Move(contentTemp, fullPath, overwrite: true);

            if (hasSidecar)
            {
                File.Move(sidecarTemp, sidecarPath, overwrite: true);
            }
            else
            {
                // A blob replaced without metadata must not inherit the previous occupant's sidecar.
                File.Delete(sidecarPath);
            }
        }
        finally
        {
            _DeleteTempFile(contentTemp);
            _DeleteTempFile(sidecarTemp);
        }
    }

    private void _DeleteTempFile(string path)
    {
        try
        {
            // A no-op after a successful rename: the file is no longer there.
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogFailedToDeleteTempFile(e, path);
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

        // maxParallelism: 1 keeps the file-system batch effectively sequential (its ops are synchronous) while sharing
        // the per-item BlobLocation-construct + indexed-result + OCE-filter orchestration with the other providers.
        return await BlobStorageHelpers
            .RunBulkAsync(
                container,
                blobs,
                maxParallelism: 1,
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

    public ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (_, _, fullPath) = _ResolveLocation(location);

        return ValueTask.FromResult(_DeleteBlobAndSidecar(fullPath));
    }

    public async ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(container);
        Argument.IsNotNull(paths);

        // maxParallelism: 1 keeps the synchronous file-system deletes sequential while sharing the per-item
        // orchestration (BlobLocation construct + indexed result + OCE filter) with the other providers.
        return await BlobStorageHelpers
            .RunBulkAsync(
                container,
                paths,
                maxParallelism: 1,
                static path => path,
                (location, _, _) =>
                {
                    var (_, _, fullPath) = _ResolveLocation(location);

                    return ValueTask.FromResult(_DeleteBlobAndSidecar(fullPath));
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        // Resolve the container + prefix through the single seam (both were path-security validated at BlobQuery
        // construction), so delete-by-prefix can never escape into traversal.
        var (container, prefix) = BlobLocationResolver.ResolveQuery(query, _normalizer);
        var containerDirectory = _ContainerDirectory(container);

        if (!Directory.Exists(containerDirectory))
        {
            return ValueTask.FromResult(0);
        }

        var count = 0;
        List<Exception>? failures = null;
        var enumerationRoot = _FindEnumerationRoot(containerDirectory, prefix);

        if (enumerationRoot is null)
        {
            return ValueTask.FromResult(0);
        }

        foreach (var file in Directory.EnumerateFiles(enumerationRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var key = _ToBlobKey(file, containerDirectory);

            // Sidecars are never deleted on their own — they go with their blob below — and a prefix narrows the set.
            if (BlobStorageHelpers.IsSidecarKey(key))
            {
                continue;
            }

            if (prefix is not null && !key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            // Attempt every matched entry even after a failure: per-entry errors are collected and surfaced as one
            // AggregateException at the end (the uniform DeleteAll contract), so one locked file cannot abort the rest.
            try
            {
                File.Delete(file);

                var sidecar = file + BlobStorageHelpers.SidecarSuffix;

                if (File.Exists(sidecar))
                {
                    File.Delete(sidecar);
                }

                count++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                (failures ??= []).Add(e);
            }
        }

        if (failures is { Count: > 0 })
        {
            throw new AggregateException($"DeleteAllAsync failed for {failures.Count} blob(s).", failures);
        }

        _logger.LogDeletingByPrefix(count, prefix);

        return ValueTask.FromResult(count);
    }

    private static bool _DeleteBlobAndSidecar(string fullPath)
    {
        var existed = File.Exists(fullPath);

        if (existed)
        {
            File.Delete(fullPath);
        }

        // Always drop the sidecar with the blob so a later re-upload without metadata cannot resurrect stale
        // metadata (this also reaps an orphan sidecar left by a crash mid-write).
        var sidecar = fullPath + BlobStorageHelpers.SidecarSuffix;

        if (File.Exists(sidecar))
        {
            File.Delete(sidecar);
        }

        return existed;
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

        var (_, _, sourcePath) = _ResolveLocation(source);
        var (destinationContainer, _, destinationPath) = _ResolveLocation(destination);

        if (string.Equals(sourcePath, destinationPath, StringComparison.Ordinal))
        {
            // A resolved self-copy is a no-op: the blob already holds the content and metadata a copy would write.
            return true;
        }

        _logger.LogCopyingFile(sourcePath, destinationPath);

        if (!File.Exists(sourcePath))
        {
            return false;
        }

        // Same data-plane rule as UploadAsync: never auto-create the top-level container. Without this guard the
        // intermediate-directory creation below would silently provision the destination container.
        if (!Directory.Exists(_ContainerDirectory(destinationContainer)))
        {
            throw new DirectoryNotFoundException(
                $"Blob container '{destinationContainer}' does not exist. Ensure it through IBlobContainerManager before copying."
            );
        }

        var destinationDirectory = Path.GetDirectoryName(destinationPath);

        if (!string.IsNullOrEmpty(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        // The sidecar moves with the blob: copy it when present; otherwise the replace drops a stale destination
        // sidecar so an overwrite without source metadata cannot resurrect the destination's old metadata.
        var sourceSidecar = sourcePath + BlobStorageHelpers.SidecarSuffix;

        await _ReplaceBlobAsync(
                destinationPath,
                (contentTemp, sidecarTemp, _) =>
                {
                    File.Copy(sourcePath, contentTemp);

                    if (!File.Exists(sourceSidecar))
                    {
                        return ValueTask.FromResult(false);
                    }

                    File.Copy(sourceSidecar, sidecarTemp);

                    return ValueTask.FromResult(true);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return true;
    }

    public async ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (_, _, sourceFullPath) = _ResolveLocation(source);
        var (_, _, destinationFullPath) = _ResolveLocation(destination);

        if (string.Equals(sourceFullPath, destinationFullPath, StringComparison.Ordinal))
        {
            // A resolved self-move is a no-op: copy-then-delete on the same path would delete the blob.
            return true;
        }

        // Non-atomic copy-then-delete; the sidecar moves with the blob. The shared helper owns
        // reject-occupied and the rollback rule: the source delete is two-step (blob file, then sidecar), so a
        // sidecar-second fault can leave the source blob already gone — the destination copy is rolled back only
        // when the source blob is confirmed intact (see MoveViaCopyThenDeleteAsync).
        return await BlobStorageHelpers
            .MoveViaCopyThenDeleteAsync(
                destinationExistsAsync: _ => ValueTask.FromResult(File.Exists(destinationFullPath)),
                copyAsync: ct => CopyAsync(source, destination, ct),
                deleteSourceAsync: _ =>
                {
                    _logger.LogMovingFile(sourceFullPath);

                    return ValueTask.FromResult(_DeleteBlobAndSidecar(sourceFullPath));
                },
                sourceExistsAsync: _ => ValueTask.FromResult(File.Exists(sourceFullPath)),
                rollbackDestinationAsync: deleteException =>
                {
                    _logger.LogFailedToDeleteOriginal(deleteException, sourceFullPath);

                    try
                    {
                        _DeleteBlobAndSidecar(destinationFullPath);
                    }
                    catch (Exception rollbackException)
                    {
                        _logger.LogFailedToRollbackDestination(rollbackException, destinationFullPath);
                    }

                    return ValueTask.CompletedTask;
                },
                logDestinationKeptSourceGone: e =>
                    _logger.LogMoveKeptDestinationSourceGone(
                        e,
                        sourceFullPath,
                        sourceFullPath + BlobStorageHelpers.SidecarSuffix
                    ),
                logSourceCheckFailed: e => _logger.LogMoveSourceCheckFailed(e, sourceFullPath),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Exists

    public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (_, _, fullPath) = _ResolveLocation(location);

        return ValueTask.FromResult(File.Exists(fullPath));
    }

    #endregion

    #region Download / Info

    public async ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (_, _, fullPath) = _ResolveLocation(location);

        _logger.LogGettingFileStream(fullPath);

        if (!File.Exists(fullPath))
        {
            _logger.LogFileNotFound(fullPath);

            return null;
        }

        // Read the sidecar before opening the content stream so no stream is held open across an awaited read that
        // could throw — the stream is opened last and its ownership transfers to the result in the same step.
        var metadata = await _ReadSidecarMetadataAsync(fullPath, cancellationToken).ConfigureAwait(false);

        try
        {
            // Matches File.OpenRead's mode and access, but opens an async handle like the upload path: the returned
            // stream is consumed asynchronously (CopyToAsync into a response body or another provider). On Windows
            // this enables overlapped I/O instead of blocking thread-pool reads; on Unix it is a consistency no-op.
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                // Delete sharing lets an upload rename its new content over this path while the stream is open
                // (Windows refuses the replace otherwise); the stream keeps reading the content it opened.
                Share = FileShare.Read | FileShare.Delete,
                Options = FileOptions.Asynchronous,
            };

            var fileStream = new FileStream(fullPath, streamOptions);

            // FileName is the full container-relative key (location.Path), matching AWS/Azure/Redis/SSH — not just the
            // last path segment.
            return new BlobDownloadResult(
                fileStream,
                location.Path,
                BlobStorageHelpers.ToUserMetadata(metadata),
                fileStream.Length
            );
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // The file was removed between the existence check and the open (TOCTOU); honor the null contract.
            _logger.LogFileNotFound(fullPath);

            return null;
        }
    }

    public async ValueTask<BlobInfo?> GetBlobInfoAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // H2 fold: resolve through the single seam (which re-checks the resolved full path for traversal) before
        // touching disk, so a name like "../../etc/passwd" is rejected instead of leaking existence/size/timestamps.
        var (_, key, fullPath) = _ResolveLocation(location);

        _logger.LogGettingFileStream(fullPath);

        var fileInfo = new FileInfo(fullPath);

        if (!fileInfo.Exists)
        {
            _logger.LogFileNotFound(fullPath);

            return null;
        }

        var metadata = await _ReadSidecarMetadataAsync(fullPath, cancellationToken).ConfigureAwait(false);

        return _CreateBlobInfo(fileInfo, key, metadata);
    }

    #endregion

    #region List

    public async ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var (container, prefix) = BlobLocationResolver.ResolveQuery(query, _normalizer);
        var containerDirectory = _ContainerDirectory(container);

        if (!Directory.Exists(containerDirectory))
        {
            return BlobPage.Empty;
        }

        var startAfterKey = BlobStorageHelpers.DecodeContinuationToken(query.ContinuationToken);
        var enumerationRoot = _FindEnumerationRoot(containerDirectory, prefix);

        if (enumerationRoot is null)
        {
            return BlobPage.Empty;
        }

        // Hold at most PageSize+1 entries in a sliding window (mirroring the SFTP provider) so memory stays
        // O(pageSize) regardless of how many blobs the container holds — a full window signals a further page remains.
        // Compute the +1 in long space and clamp the initial capacity so PageSize == int.MaxValue ("everything in one
        // page") cannot overflow the capacity/threshold into a negative value.
        var windowLimit = (long)query.PageSize + 1;
        var pageWindow = new List<(string Key, FileInfo Info)>((int)Math.Min(windowLimit, 1024));

        // Index of the largest key in a full window. Most keys past that point are rejected against it, so the window
        // is rescanned only after a replacement changes its largest key, not once per file.
        var maxIndex = -1;

        // DirectoryInfo enumeration yields FileInfo instances pre-populated from the directory scan, so the
        // page entries below need no second stat per file (Directory.EnumerateFiles + new FileInfo did).
        var containerInfo = new DirectoryInfo(enumerationRoot);

        foreach (var info in containerInfo.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var key = _ToBlobKey(info.FullName, containerDirectory);

            if (BlobStorageHelpers.IsSidecarKey(key))
            {
                continue;
            }

            if (prefix is not null && !key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (startAfterKey is not null && string.CompareOrdinal(key, startAfterKey) <= 0)
            {
                continue;
            }

            if (!info.Exists)
            {
                continue;
            }

            if (pageWindow.Count < windowLimit)
            {
                pageWindow.Add((key, info));
                continue;
            }

            if (maxIndex < 0)
            {
                maxIndex = BlobStorageHelpers.IndexOfMaxKey(pageWindow, static item => item.Key);
            }

            if (string.CompareOrdinal(key, pageWindow[maxIndex].Key) >= 0)
            {
                continue;
            }

            pageWindow[maxIndex] = (key, info);
            maxIndex = BlobStorageHelpers.IndexOfMaxKey(pageWindow, static item => item.Key);
        }

        pageWindow.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));

        string? continuationToken = null;

        if (pageWindow.Count > query.PageSize)
        {
            pageWindow.RemoveAt(pageWindow.Count - 1);
            continuationToken = BlobStorageHelpers.EncodeContinuationToken(pageWindow[^1].Key);
        }

        // List omits per-object metadata by default (it would cost a sidecar read per file); populate it only when the
        // caller opts in via BlobQuery.IncludeMetadata. Sidecars are read only for the final page entries (not the
        // ones evicted from the window), and GetBlobInfoAsync remains the authoritative single-blob metadata source.
        var items = new List<BlobInfo>(pageWindow.Count);

        foreach (var (key, info) in pageWindow)
        {
            var metadata = query.IncludeMetadata
                ? await _ReadSidecarMetadataAsync(info.FullName, cancellationToken).ConfigureAwait(false)
                : null;

            items.Add(_CreateBlobInfo(info, key, metadata));
        }

        return new BlobPage(items, continuationToken);
    }

    #endregion

    #region Sidecar Metadata

    private async ValueTask _WriteSidecarAsync(
        string sidecarPath,
        string objectKey,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken
    )
    {
        // Copies the caller's metadata (never mutated) and layers the framework keys on top — mirroring how the
        // object-store providers store them.
        var sidecar = BlobStorageHelpers.BuildEffectiveMetadata(metadata, _timeProvider.GetUtcNow(), objectKey);

        var payload = _serializer.SerializeToBytes(sidecar)!;

        await File.WriteAllBytesAsync(sidecarPath, payload, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyDictionary<string, string>?> _ReadSidecarMetadataAsync(
        string blobFullPath,
        CancellationToken cancellationToken
    )
    {
        var sidecarPath = blobFullPath + BlobStorageHelpers.SidecarSuffix;

        byte[] payload;

        try
        {
            payload = await File.ReadAllBytesAsync(sidecarPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // A missing sidecar reads back as no metadata, not an error.
            return null;
        }

        return _serializer.Deserialize<Dictionary<string, string>>(payload);
    }

    #endregion

    #region Helpers

    private static BlobInfo _CreateBlobInfo(
        FileInfo fileInfo,
        string blobKey,
        IReadOnlyDictionary<string, string>? metadata
    )
    {
        return new BlobInfo
        {
            BlobKey = blobKey,
            // Prefer the sidecar upload-date when present (OQ6); fall back to the file creation time otherwise.
            Created = BlobStorageHelpers.ParseUploadDate(
                metadata,
                fallback: new DateTimeOffset(fileInfo.CreationTimeUtc, TimeSpan.Zero)
            ),
            Modified = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero),
            Size = fileInfo.Length,
            // Surface only the caller's metadata: the framework-internal bookkeeping keys (upload date, extension)
            // drive Created resolution above but are not user metadata, so a no-metadata upload reads back as no
            // metadata rather than resurrecting framework keys.
            Metadata = BlobStorageHelpers.ToUserMetadata(metadata),
        };
    }

    /// <summary>
    /// Derives the container-relative blob key for <paramref name="fileFullName"/> by stripping the container
    /// directory and normalizing separators to '/', so the same physical blob yields the same key through
    /// <see cref="GetBlobInfoAsync"/> and <see cref="ListAsync"/>.
    /// </summary>
    private static string _ToBlobKey(string fileFullName, string containerDirectory)
    {
        // Slice the container prefix instead of Replace: enumerated paths always start with the container
        // directory, so this skips the full-string search and cannot strip pathological later occurrences.
        var key = fileFullName.StartsWith(containerDirectory, StringComparison.Ordinal)
            ? fileFullName[containerDirectory.Length..]
            : fileFullName.Replace(containerDirectory, string.Empty, StringComparison.Ordinal);

        return key.Replace('\\', '/');
    }

    /// <summary>
    /// Returns the deepest directory the <paramref name="prefix"/> implies, so listing and delete-by-prefix walk only
    /// the subtree that can hold matching keys instead of the whole container; <see langword="null"/> when that
    /// directory does not exist, meaning no key can match.
    /// </summary>
    private static string? _FindEnumerationRoot(string containerDirectory, string? prefix)
    {
        var prefixDirectory = BlobStorageHelpers.GetPrefixDirectory(prefix);

        if (prefixDirectory.Length == 0)
        {
            return containerDirectory;
        }

        var segments = prefixDirectory[..^1].Split('/');

        // An empty segment ("a//b/") has no directory of its own; keep the full walk and let the key filter decide.
        if (Array.Exists(segments, static segment => segment.Length == 0))
        {
            return containerDirectory;
        }

        var current = containerDirectory;

        foreach (var segment in segments)
        {
            // Match each segment ordinally against the real entry names rather than opening Path.Combine(current,
            // segment): on a case-insensitive file system that would enter a differently-cased directory and report
            // its keys in the prefix's casing, while keys are compared ordinally everywhere else.
            string? next = null;

            foreach (var directory in Directory.EnumerateDirectories(current))
            {
                if (string.Equals(Path.GetFileName(directory), segment, StringComparison.Ordinal))
                {
                    next = directory;
                    break;
                }
            }

            if (next is null)
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    #endregion

    #region Path Resolution

    /// <summary>
    /// Resolves <paramref name="location"/> through the single <see cref="BlobLocationResolver"/> seam, maps the
    /// resolved key to a path under the base directory, and re-verifies the final full path stays inside it (H2).
    /// No method builds a path from a raw, unresolved key.
    /// </summary>
    private (string Container, string Key, string FullPath) _ResolveLocation(BlobLocation location)
    {
        var (container, key) = BlobLocationResolver.Resolve(location, _normalizer);

        var relative = key.Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.Combine(_basePath, container, relative);

        _ThrowIfPathTraversal(fullPath, nameof(location));

        return (container, key, fullPath);
    }

    private string _ContainerDirectory(string normalizedContainer)
    {
        var directory = Path.Combine(_basePath, normalizedContainer);

        _ThrowIfPathTraversal(directory, nameof(normalizedContainer));

        return directory.EnsureEndsWith(Path.DirectorySeparatorChar);
    }

    private void _ThrowIfPathTraversal(string path, string paramName)
    {
        // Resolve '..'/'.' segments lexically, then verify the result stays under the base directory.
        // Path.GetRelativePath honors the platform's path-casing semantics (case-insensitive on Windows,
        // case-sensitive on Linux), so the boundary check matches how the OS actually resolves the path.
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(_basePath, fullPath);

        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            // A rejected traversal attempt is a security-relevant event; surface it to logs and name the offending
            // resolved path so an operator or agent can see exactly what was blocked.
            _logger.LogPathTraversalRejected(paramName, fullPath);

            throw new ArgumentException(
                $"Path traversal detected: the resolved path escapes the base directory ('{fullPath}')",
                paramName
            );
        }
    }

    #endregion

    #region Dispose

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    #endregion
}
