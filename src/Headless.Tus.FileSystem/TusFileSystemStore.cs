// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.IO.Pipelines;
using FluentValidation;
using Headless.Checks;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using tusdotnet.Extensions.Store;
using tusdotnet.FileLocks;
using tusdotnet.Interfaces;
using tusdotnet.Models;
using tusdotnet.Models.Concatenation;
using tusdotnet.Stores;
using tusdotnet.Stores.FileIdProviders;

namespace Headless.Tus;

/// <summary>
/// A tus store that keeps uploads in a local folder. It runs tusdotnet's <see cref="TusDiskStore"/> for the
/// protocol, one instance per folder, and adds what an application needs on top: finished-upload retention, a
/// folder per tenant, a free-space floor, and an expired-uploads pass that never deletes an upload a request is
/// writing.
/// </summary>
/// <remarks>
/// <para>
/// Select it with <c>UseFileSystem</c> inside <c>AddHeadlessTus</c>. Only that registration keeps each tenant's
/// uploads in a folder of their own; a store constructed here keeps every upload directly under the root.
/// </para>
/// <para>
/// One host, or several hosts on one shared volume with <c>UseDistributedLocks</c>, may use the same root. A shared
/// volume needs a file system whose exclusive create is atomic.
/// </para>
/// </remarks>
public sealed partial class TusFileSystemStore
    : ITusStore,
        ITusPipelineStore,
        ITusCreationStore,
        ITusReadableStore,
        ITusTerminationStore,
        ITusChecksumStore,
        ITusConcatenationStore,
        ITusExpirationStore,
        ITusCreationDeferLengthStore
{
    private static readonly GuidFileIdProvider _DefaultFileIdProvider = new();

    private readonly TusFileSystemStoreOptions _options;
    private readonly string _root;
    private readonly TusTenantScope? _tenantScope;
    private readonly TusUploadLifetimeScope? _lifetimeScope;
    private readonly ITusFileIdProvider _fileIdProvider;
    private readonly ITusFileLockProvider _fileLockProvider;
    private readonly TimeProvider _timeProvider;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly Func<string, long> _availableFreeSpace;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, TusDiskStore> _stores = new(StringComparer.Ordinal);

    /// <summary>Creates a store over <see cref="TusFileSystemStoreOptions.BaseDirectoryPath"/>.</summary>
    /// <param name="options">The store options. They are validated here.</param>
    /// <param name="fileIdProvider">Creates and validates file ids; tusdotnet's GUID provider by default.</param>
    /// <param name="fileLockProvider">
    /// The upload lock the host's upload endpoints use, so the expired-uploads pass never deletes an upload a
    /// request is writing. tusdotnet's in-process lock by default.
    /// </param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="timeProvider">The clock deadlines and expiry are judged on.</param>
    /// <param name="httpContextAccessor">
    /// Lets a creating request's free-space reservation reach the store's create call, and lets the store see that a
    /// request announced its <c>Upload-Checksum</c> as a trailer. Without it, a chunk whose trailer was not verified when
    /// the process stopped counts as received.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ValidationException">Thrown when <paramref name="options"/> is invalid.</exception>
    public TusFileSystemStore(
        TusFileSystemStoreOptions options,
        ITusFileIdProvider? fileIdProvider = null,
        ITusFileLockProvider? fileLockProvider = null,
        ILoggerFactory? loggerFactory = null,
        TimeProvider? timeProvider = null,
        IHttpContextAccessor? httpContextAccessor = null
    )
        : this(
            options,
            tenantScope: null,
            lifetimeScope: null,
            fileIdProvider,
            fileLockProvider,
            loggerFactory,
            timeProvider,
            httpContextAccessor,
            availableFreeSpace: null
        ) { }

    internal TusFileSystemStore(
        TusFileSystemStoreOptions options,
        TusTenantScope? tenantScope,
        TusUploadLifetimeScope? lifetimeScope,
        ITusFileIdProvider? fileIdProvider,
        ITusFileLockProvider? fileLockProvider,
        ILoggerFactory? loggerFactory,
        TimeProvider? timeProvider,
        IHttpContextAccessor? httpContextAccessor,
        Func<string, long>? availableFreeSpace
    )
    {
        Argument.IsNotNull(options);
        // A store built by hand skips the options pipeline, so it validates here.
        new TusFileSystemStoreOptionsValidator().ValidateAndThrow(options);

        _options = options;
        _root = Path.GetFullPath(options.BaseDirectoryPath);
        _tenantScope = tenantScope;
        _lifetimeScope = lifetimeScope;
        _fileIdProvider = fileIdProvider ?? _DefaultFileIdProvider;
        _fileLockProvider = fileLockProvider ?? InMemoryFileLockProvider.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _httpContextAccessor = httpContextAccessor;
        _availableFreeSpace = availableFreeSpace ?? _VolumeFreeSpace;
        _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<TusFileSystemStore>();
    }

    #region ITusStore

    /// <inheritdoc />
    /// <exception cref="TusStoreException">Thrown when the upload does not exist.</exception>
    public Task<long> AppendDataAsync(string fileId, Stream stream, CancellationToken cancellationToken)
    {
        return _AppendAsync(
            fileId,
            stream.GetUploadChecksumInfo() is not null,
            store => store.AppendDataAsync(fileId, stream, cancellationToken),
            cancellationToken
        );
    }

    /// <inheritdoc />
    /// <exception cref="TusStoreException">Thrown when the upload does not exist.</exception>
    public Task<long> AppendDataAsync(string fileId, PipeReader pipeReader, CancellationToken cancellationToken)
    {
        return _AppendAsync(
            fileId,
            pipeReader.GetUploadChecksumInfo() is not null,
            store => store.AppendDataAsync(fileId, pipeReader, cancellationToken),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public Task<bool> FileExistAsync(string fileId, CancellationToken cancellationToken)
    {
        return _Current().FileExistAsync(fileId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<long?> GetUploadLengthAsync(string fileId, CancellationToken cancellationToken)
    {
        return _GetUploadLengthAsync(_CurrentFolder(create: false), fileId, cancellationToken);
    }

    private async Task<long?> _GetUploadLengthAsync(string folder, string fileId, CancellationToken cancellationToken)
    {
        var store = _StoreFor(folder);

        if (!await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            return await store.GetUploadLengthAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException) when (_IsUncreatedTenantFolder(folder))
        {
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>A chunk whose declared checksum was not verified yet does not count.</remarks>
    public async Task<long> GetUploadOffsetAsync(string fileId, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var store = _StoreFor(folder);

        if (!await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        long stored;

        try
        {
            stored = await store.GetUploadOffsetAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
        catch (DirectoryNotFoundException) when (_IsUncreatedTenantFolder(folder))
        {
            return 0;
        }

        return await _ReadOffsetAsync(folder, fileId, stored, cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region Creation

    /// <inheritdoc />
    public async Task<string> CreateFileAsync(long uploadLength, string metadata, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: true);
        var store = _StoreFor(folder);

        // An upload of no bytes is finished as soon as its length is stored, so the length goes last: whenever the
        // upload counts as finished, the mark that removes it is there.
        var declareLengthLast = uploadLength == 0 && _lifetimeScope?.Current?.FinishedUploadRetention is not null;

        var fileId = await store
            .CreateFileAsync(declareLengthLast ? -1 : uploadLength, metadata, cancellationToken)
            .ConfigureAwait(false);

        await _MarkRetentionPendingAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

        if (declareLengthLast)
        {
            await store.SetUploadLengthAsync(fileId, uploadLength, cancellationToken).ConfigureAwait(false);
        }

        await _SettleReservationAsync(folder, fileId, uploadLength, cancellationToken).ConfigureAwait(false);

        return fileId;
    }

    /// <inheritdoc />
    public async Task<string?> GetUploadMetadataAsync(string fileId, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var store = _StoreFor(folder);

        if (!await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            return await store.GetUploadMetadataAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException) when (_IsUncreatedTenantFolder(folder))
        {
            // Tenant folders appear on the first write. A lookup before then has no metadata to return.
            return null;
        }
    }

    /// <inheritdoc />
    /// <exception cref="TusStoreException">
    /// Thrown when the upload does not exist, already has another length, or holds more bytes than
    /// <paramref name="uploadLength"/>. The length stays as it was.
    /// </exception>
    public async Task SetUploadLengthAsync(string fileId, long uploadLength, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var store = _StoreFor(folder);

        await _ThrowIfMissingAsync(store, fileId, cancellationToken).ConfigureAwait(false);

        // tusdotnet's HTTP checks cover a client; these cover a direct caller, and keep a deferred length declarable.
        if (await store.GetUploadLengthAsync(fileId, cancellationToken).ConfigureAwait(false) is { } current)
        {
            if (current != uploadLength)
            {
                throw new TusStoreException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Upload length of file {fileId} is already {current} and cannot change to {uploadLength}"
                    )
                );
            }

            return;
        }

        var offset = await GetUploadOffsetAsync(fileId, cancellationToken).ConfigureAwait(false);

        if (uploadLength < offset)
        {
            throw new TusStoreException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Upload length {uploadLength} is below the {offset} bytes file {fileId} already holds"
                )
            );
        }

        // Bytes nobody verified must neither finish the upload nor count against the length it declares.
        await _DropUnverifiedBytesAsync(folder, fileId, cancellationToken).ConfigureAwait(false);
        await _MarkRetentionPendingAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

        if (uploadLength == offset)
        {
            // This length finishes the upload, maybe long after its last byte. A pending retention counts from the
            // data file's last write, so that write moves to now before the upload counts as finished.
            File.SetLastWriteTimeUtc(Path.Combine(folder, fileId), _timeProvider.GetUtcNow().UtcDateTime);
        }

        await store.SetUploadLengthAsync(fileId, uploadLength, cancellationToken).ConfigureAwait(false);
        _RecordUploadLengthSet(folder, fileId, uploadLength, offset);
    }

    #endregion

    #region Readable, termination, checksum

    /// <inheritdoc />
    /// <remarks>
    /// The content ends at the upload offset, before a chunk whose declared checksum was not verified when the content
    /// is opened.
    /// </remarks>
    public async Task<ITusFile> GetFileAsync(string fileId, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var file = await _StoreFor(folder).GetFileAsync(fileId, cancellationToken).ConfigureAwait(false);

        // tusdotnet answers null for a missing upload.
        return file is null
            ? null!
            : new TusVerifiedFile(file, token => _ReadUnverifiedStartAsync(folder, fileId, token));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Removes the bytes first, and from then on the upload does not exist, then every other file stored for it. When
    /// that stops part-way, the next cleanup pass removes the rest and tells no <see cref="ITusUploadObserver"/>.
    /// </remarks>
    public async Task DeleteFileAsync(string fileId, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);

        await _DeleteAsync(folder, fileId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IEnumerable<string>> GetSupportedAlgorithmsAsync(CancellationToken cancellationToken)
    {
        return _StoreFor(_root).GetSupportedAlgorithmsAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> VerifyChecksumAsync(
        string fileId,
        string algorithm,
        byte[] checksum,
        CancellationToken cancellationToken
    )
    {
        var folder = _CurrentFolder(create: false);
        var matches = await _StoreFor(folder)
            .VerifyChecksumAsync(fileId, algorithm, checksum, cancellationToken)
            .ConfigureAwait(false);

        // Only an answer settles the chunk: its bytes now count, or tusdotnet already cut them off.
        File.Delete(TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.UnverifiedExtension));

        if (!matches)
        {
            await _RecordTruncationAsync(folder, fileId, CancellationToken.None).ConfigureAwait(false);
        }

        return matches;
    }

    #endregion

    #region Concatenation

    /// <inheritdoc />
    public async Task<FileConcat> GetUploadConcatAsync(string fileId, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var store = _StoreFor(folder);

        if (!await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false))
        {
            return null!;
        }

        try
        {
            return await store.GetUploadConcatAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null!;
        }
        catch (DirectoryNotFoundException) when (_IsUncreatedTenantFolder(folder))
        {
            return null!;
        }
    }

    /// <inheritdoc />
    public async Task<string> CreatePartialFileAsync(
        long uploadLength,
        string metadata,
        CancellationToken cancellationToken
    )
    {
        var folder = _CurrentFolder(create: true);
        var fileId = await _StoreFor(folder)
            .CreatePartialFileAsync(uploadLength, metadata, cancellationToken)
            .ConfigureAwait(false);

        await _SettleReservationAsync(folder, fileId, uploadLength, cancellationToken).ConfigureAwait(false);

        return fileId;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">Thrown when <paramref name="partialFiles"/> is empty.</exception>
    /// <exception cref="TusStoreException">
    /// Thrown when a partial does not exist, is not a partial upload, or is not finished.
    /// </exception>
    public async Task<string> CreateFinalFileAsync(
        string[] partialFiles,
        string metadata,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(partialFiles);

        var folder = _CurrentFolder(create: true);
        var store = _StoreFor(folder);

        // tusdotnet checks the partials of a client's request; these hold for a direct caller too.
        foreach (var partial in partialFiles)
        {
            if (!await store.FileExistAsync(partial, cancellationToken).ConfigureAwait(false))
            {
                throw new TusStoreException($"Partial file {partial} does not exist");
            }

            if (
                await store.GetUploadConcatAsync(partial, cancellationToken).ConfigureAwait(false)
                is not FileConcatPartial
            )
            {
                throw new TusStoreException($"File {partial} is not a partial file");
            }

            if (!await _IsFinishedAsync(folder, partial, cancellationToken).ConfigureAwait(false))
            {
                throw new TusStoreException($"Partial file {partial} is incomplete");
            }
        }

        return await store.CreateFinalFileAsync(partialFiles, metadata, cancellationToken).ConfigureAwait(false);
    }

    #endregion

    private static async Task _ThrowIfMissingAsync(
        TusDiskStore store,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        if (!await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false))
        {
            throw _Missing(fileId);
        }
    }

    private static TusStoreException _Missing(string fileId)
    {
        return new TusStoreException($"File {fileId} does not exist");
    }

    /// <summary>
    /// Writes a sidecar of an unfinished upload for a call that holds the upload lock. A delete by somebody who does not
    /// hold it leaves the call where any call for a missing upload ends.
    /// </summary>
    private static async Task _WriteSidecarAsync(
        string folder,
        string fileId,
        string extension,
        string content,
        CancellationToken cancellationToken
    )
    {
        if (
            !await TusFileSystemPaths
                .TryWriteSidecarAsync(folder, fileId, extension, content, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            throw _Missing(fileId);
        }
    }

    private TusDiskStore _Current()
    {
        return _StoreFor(_CurrentFolder(create: false));
    }

    /// <summary>
    /// The folder of the current call's uploads: the root, or the tenant's own folder under it. A tenant folder is
    /// created by the first call that writes to it.
    /// </summary>
    private string _CurrentFolder(bool create)
    {
        if (_tenantScope?.GetSegment() is not { } segment)
        {
            return _root;
        }

        var folder = Path.Combine(_root, TusFileSystemPaths.TenantsFolder, segment);

        if (create && !Directory.Exists(folder))
        {
            TusFileSystemPaths.CreateDirectory(
                Path.Combine(_root, TusFileSystemPaths.TenantsFolder),
                _options.RestrictDirectoryAccess
            );
            TusFileSystemPaths.CreateDirectory(folder, _options.RestrictDirectoryAccess);
        }

        return folder;
    }

    private TusDiskStore _StoreFor(string folder)
    {
        return _stores.GetOrAdd(
            folder,
            static (path, fileIdProvider) =>
                new TusDiskStore(path, deletePartialFilesOnConcat: false, TusDiskBufferSize.Default, fileIdProvider),
            _fileIdProvider
        );
    }

    private bool _IsUncreatedTenantFolder(string folder)
    {
        return !string.Equals(folder, _root, StringComparison.Ordinal) && Directory.Exists(_root);
    }

    /// <summary>
    /// Removes an upload: the data file first, without which it does not exist, then tusdotnet's sidecars and this
    /// store's. What a delete that stops part-way leaves is found by the next cleanup pass.
    /// </summary>
    private async Task _DeleteAsync(string folder, string fileId, CancellationToken cancellationToken)
    {
        try
        {
            await _StoreFor(folder).DeleteFileAsync(fileId, cancellationToken).ConfigureAwait(false);

            foreach (var extension in TusFileSystemPaths.OwnSidecars)
            {
                File.Delete(TusFileSystemPaths.Sidecar(folder, fileId, extension));
            }
        }
        catch (DirectoryNotFoundException) when (_IsUncreatedTenantFolder(folder))
        {
            // Tenant folders appear on the first write. Deleting from an uncreated tenant folder is a no-op.
        }
        finally
        {
            if (!File.Exists(Path.Combine(folder, fileId)))
            {
                _RecordUploadRemoved(folder, fileId);
            }
        }
    }
}
