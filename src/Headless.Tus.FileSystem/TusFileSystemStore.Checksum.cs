// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus.Internal;
using tusdotnet.Stores;

namespace Headless.Tus;

/*
 * tusdotnet's disk store writes a chunk to the data file first and verifies its checksum afterwards, so a process that
 * stops in between leaves bytes nobody verified. Before the first byte of a chunk with a declared checksum, header or
 * trailer, {id}.unverified records where the chunk starts. While that file is there the upload ends at that offset for
 * every reader, and the next append or length declaration cuts the chunk off. The verification's answer deletes it.
 */
public sealed partial class TusFileSystemStore
{
    private async Task<long> _AppendAsync(
        string fileId,
        bool hasHeaderChecksum,
        Func<TusDiskStore, Task<long>> append,
        CancellationToken cancellationToken
    )
    {
        var folder = _CurrentFolder(create: false);
        var store = _StoreFor(folder);
        await _ThrowIfMissingAsync(store, fileId, cancellationToken).ConfigureAwait(false);
        await _DropUnverifiedBytesAsync(folder, fileId, cancellationToken).ConfigureAwait(false);
        await _MarkRetentionPendingAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

        var request = _httpContextAccessor?.HttpContext?.Request;
        var declaresTrailer = !hasHeaderChecksum && TusChecksumTrailer.IsDeclared(request);

        if (hasHeaderChecksum || declaresTrailer)
        {
            var start = await store.GetUploadOffsetAsync(fileId, cancellationToken).ConfigureAwait(false);

            await _WriteSidecarAsync(
                    folder,
                    fileId,
                    TusFileSystemPaths.UnverifiedExtension,
                    start.ToString(CultureInfo.InvariantCulture),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var scanGeneration = _CaptureSeededScanGeneration();
        long written;

        try
        {
            written = await append(store).ConfigureAwait(false);

            if (!_TryRecordAppendedBytes(folder, fileId, written, scanGeneration))
            {
                // A cold-start or refusal-triggered scan may have already observed these bytes on disk; sync
                // idempotently from FileInfo.Length rather than subtracting written a second time.
                _SyncOffsetFromDisk(folder, fileId);
            }
        }
        catch
        {
            _SyncOffsetFromDisk(folder, fileId);
            throw;
        }

        if (declaresTrailer && !TusChecksumTrailer.AwaitsVerification(request, cancellationToken))
        {
            // The client announced a trailer and sent none: tusdotnet accepts the chunk and never asks to verify it.
            File.Delete(TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.UnverifiedExtension));
        }

        return written;
    }

    /// <summary>
    /// The upload's offset: how many of its <paramref name="stored"/> bytes are received, leaving out a chunk whose
    /// declared checksum was not verified. Every question about how long an upload is goes through here.
    /// </summary>
    /// <param name="folder">The folder that holds the upload.</param>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="stored">The length of the data file, read before this call.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    private static async Task<long> _ReadOffsetAsync(
        string folder,
        string fileId,
        long stored,
        CancellationToken cancellationToken
    )
    {
        if (await _ReadUnverifiedStartAsync(folder, fileId, cancellationToken).ConfigureAwait(false) is { } start)
        {
            return Math.Min(start, stored);
        }

        // A reader holds no lock, and a failed verification cuts the chunk off before it deletes the file asked for
        // above. So bytes that were stored earlier and are gone by now were never verified.
        var data = new FileInfo(Path.Combine(folder, fileId));

        return data.Exists ? Math.Min(data.Length, stored) : stored;
    }

    /// <summary>Where the upload's unverified chunk starts, or <see langword="null"/> when it has none.</summary>
    private static async Task<long?> _ReadUnverifiedStartAsync(
        string folder,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        var text = await TusFileSystemPaths
            .ReadOptionalAsync(
                TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.UnverifiedExtension),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (text is null)
        {
            return null;
        }

        // A file that names no offset still says that some bytes were not verified, and none can be told apart.
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ? start : 0;
    }

    /// <summary>
    /// Cuts off a chunk whose verification never answered, so that what is stored ends at the offset the client was
    /// told. The caller holds the upload lock.
    /// </summary>
    private async Task _DropUnverifiedBytesAsync(string folder, string fileId, CancellationToken cancellationToken)
    {
        if (await _ReadUnverifiedStartAsync(folder, fileId, cancellationToken).ConfigureAwait(false) is not { } start)
        {
            return;
        }

        var data = new FileStream(Path.Combine(folder, fileId), FileMode.Open, FileAccess.Write, FileShare.Read);

        await using (data.ConfigureAwait(false))
        {
            if (data.Length > start)
            {
                data.SetLength(start);
            }
        }

        // Last: until the bytes are gone, this file is all that says they do not count.
        File.Delete(TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.UnverifiedExtension));
        // The bytes are gone already, so a client that leaves now must not keep them from being counted as owed.
        await _RecordTruncationAsync(folder, fileId, CancellationToken.None).ConfigureAwait(false);
    }
}
