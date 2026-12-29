// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;

namespace Headless.Tus;

public sealed partial class TusFileSystemStore : ITusCapacityStore, IDisposable
{
    private static readonly object _ReservationKey = new();
    private static readonly TimeSpan _RefusalReconcileCooldown = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _capacityGate = new(1, 1);
    private readonly Lock _owedLock = new();
    private readonly Dictionary<string, (long Declared, long Offset)> _trackedUploads = [with(StringComparer.Ordinal)];
    private HashSet<string>? _mutatedDuringSeed;
    private long _pendingBytes;
    private long _trackedOwedBytes;
    private int _seedState; // 0 = unseeded, 1 = seeding, 2 = seeded
    private int _owedScanCount;
    private long _lastScanTimestamp;
    private int _hasScanTimestamp;

    /// <summary>Number of full directory/sidecar scans performed to seed owed bytes (test hook).</summary>
    internal int OwedScanCount => Volatile.Read(ref _owedScanCount);

    /// <summary>Releases the gate that serializes this store's free-space checks.</summary>
    public void Dispose()
    {
        _capacityGate.Dispose();
    }

    /// <summary>
    /// Reserves room for a creating request when the volume keeps <see cref="TusFileSystemStoreOptions.MinimumFreeBytes"/>
    /// free after it, counting what every unfinished upload still owes and what other creating requests reserved.
    /// </summary>
    ValueTask<string?> ITusCapacityStore.ReserveCapacityAsync(
        HttpContext context,
        long bytes,
        CancellationToken cancellationToken
    )
    {
        if (_options.MinimumFreeBytes is not { } floor)
        {
            return ValueTask.FromResult<string?>(null);
        }

        if (Volatile.Read(ref _seedState) == 2)
        {
            var refusal = _TryReserveFromTracked(context, bytes, floor, out var shouldReconcile);

            if (!shouldReconcile)
            {
                return ValueTask.FromResult(refusal);
            }

            return _ReconcileAndReserveAsync(context, bytes, floor, cancellationToken);
        }

        return _SeedAndReserveAsync(context, bytes, floor, cancellationToken);
    }

    private async ValueTask<string?> _SeedAndReserveAsync(
        HttpContext context,
        long bytes,
        long floor,
        CancellationToken cancellationToken
    )
    {
        // Serialize only the one-time cold-start scan so concurrent creates do not duplicate it.
        await _capacityGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (Volatile.Read(ref _seedState) != 2)
            {
                await _SeedOwedBytesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _capacityGate.Release();
        }

        return _TryReserveFromTracked(context, bytes, floor, out _);
    }

    private async ValueTask<string?> _ReconcileAndReserveAsync(
        HttpContext context,
        long bytes,
        long floor,
        CancellationToken cancellationToken
    )
    {
        // On a refusal when tracked owed bytes may be stale (e.g. another host on a shared volume finished or deleted
        // uploads), re-seed once after the cooldown so stale entries never cause permanent 507s.
        await _capacityGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_IsReconcileCooldownElapsed())
            {
                await _SeedOwedBytesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _capacityGate.Release();
        }

        return _TryReserveFromTracked(context, bytes, floor, out _);
    }

    private string? _TryReserveFromTracked(HttpContext context, long bytes, long floor, out bool shouldReconcile)
    {
        // Serialize the free-space check and reservation in memory (no disk scan), so two creates that fit only
        // alone cannot both pass.
        lock (_owedLock)
        {
            var free = _availableFreeSpace(_root);

            if (!_HasCapacity(free, _trackedOwedBytes, _pendingBytes, bytes, floor))
            {
                shouldReconcile = _trackedOwedBytes > 0 && _IsReconcileCooldownElapsed();

                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"The upload store has no room for {bytes} more bytes: it keeps {floor} bytes free on its volume."
                );
            }

            shouldReconcile = false;
            var reservation = new Reservation(this, bytes);
            _pendingBytes += bytes;
            context.Items[_ReservationKey] = reservation;
            // Released when the request ends, whether or not it created the upload.
            context.Response.RegisterForDispose(reservation);

            return null;
        }
    }

    private static bool _HasCapacity(long free, long owed, long pending, long bytes, long floor)
    {
        return (Int128)free - owed - pending - bytes >= floor;
    }

    private bool _IsReconcileCooldownElapsed()
    {
        if (Volatile.Read(ref _hasScanTimestamp) == 0)
        {
            return true;
        }

        return _timeProvider.GetElapsedTime(Volatile.Read(ref _lastScanTimestamp)) >= _RefusalReconcileCooldown;
    }

    /// <summary>
    /// Removes tracked entries whose data files no longer exist on disk (e.g. deleted by another host sharing the
    /// volume), called from periodic cleanup so multi-host setups cannot accumulate stale entries.
    /// </summary>
    private void _PruneMissingTrackedUploads()
    {
        if (_options.MinimumFreeBytes is null || Volatile.Read(ref _seedState) != 2)
        {
            return;
        }

        List<string> keys;

        lock (_owedLock)
        {
            if (_trackedUploads.Count == 0)
            {
                return;
            }

            keys = [.. _trackedUploads.Keys];
        }

        List<string>? missing = null;

        foreach (var key in keys)
        {
            if (!File.Exists(key))
            {
                (missing ??= []).Add(key);
            }
        }

        if (missing is null)
        {
            return;
        }

        lock (_owedLock)
        {
            if (Volatile.Read(ref _seedState) != 2)
            {
                return;
            }

            foreach (var key in missing)
            {
                if (!File.Exists(key))
                {
                    _RemoveTrackedUploadLocked(key);
                }
            }
        }
    }

    /// <summary>
    /// Hands the creating request's reservation over to the upload it created: a deferred length keeps the reserved
    /// size in a sidecar, and a declared length is now counted from the upload's own files.
    /// </summary>
    private async Task _SettleReservationAsync(
        string folder,
        string fileId,
        long uploadLength,
        CancellationToken cancellationToken
    )
    {
        var reservation = _httpContextAccessor?.HttpContext?.Items[_ReservationKey] as Reservation;
        var declared = uploadLength >= 0 ? uploadLength : reservation?.Bytes ?? 0;

        if (reservation is not null && uploadLength < 0)
        {
            await TusFileSystemPaths
                .TryWriteSidecarAsync(
                    folder,
                    fileId,
                    TusFileSystemPaths.ReservedExtension,
                    reservation.Bytes.ToString(CultureInfo.InvariantCulture),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (_options.MinimumFreeBytes is null)
        {
            reservation?.Dispose();
            return;
        }

        var key = _UploadTrackingKey(folder, fileId);

        // Transition owed and pending atomically under _owedLock so concurrent creates never observe a double-count
        // window or a dropped reservation between settlement and disposal.
        lock (_owedLock)
        {
            var state = Volatile.Read(ref _seedState);

            if (state == 2)
            {
                _SetTrackedUploadLocked(key, declared, offset: 0);
            }
            else if (state == 1)
            {
                _mutatedDuringSeed?.Add(key);
            }

            reservation?.ReleaseLocked();
        }
    }

    /// <summary>Captures the current scan generation when seeded, or -1 while unseeded/seeding.</summary>
    private int _CaptureSeededScanGeneration()
    {
        var scan = Volatile.Read(ref _owedScanCount);

        return Volatile.Read(ref _seedState) == 2 ? scan : -1;
    }

    /// <summary>
    /// Updates tracked owed bytes after bytes are appended to an upload. Returns <see langword="false"/> when a
    /// concurrent scan ran since <paramref name="expectedScanGeneration"/> so the caller can resync idempotently from
    /// disk instead of double-subtracting.
    /// </summary>
    private bool _TryRecordAppendedBytes(string folder, string fileId, long bytesAppended, int expectedScanGeneration)
    {
        if (bytesAppended <= 0 || _options.MinimumFreeBytes is null)
        {
            return true;
        }

        if (expectedScanGeneration < 0)
        {
            return false;
        }

        var key = _UploadTrackingKey(folder, fileId);

        lock (_owedLock)
        {
            var state = Volatile.Read(ref _seedState);

            if (state == 1)
            {
                _mutatedDuringSeed?.Add(key);
                return true;
            }

            if (state != 2 || _owedScanCount != expectedScanGeneration)
            {
                return false;
            }

            if (!_trackedUploads.TryGetValue(key, out var entry))
            {
                return true;
            }

            _SetTrackedUploadLocked(key, entry.Declared, entry.Offset + bytesAppended);

            return true;
        }
    }

    /// <summary>Reconciles an upload's tracked offset from disk when an append throws after a partial write.</summary>
    private void _SyncOffsetFromDisk(string folder, string fileId)
    {
        if (_options.MinimumFreeBytes is null || Volatile.Read(ref _seedState) == 0)
        {
            return;
        }

        var key = _UploadTrackingKey(folder, fileId);
        var data = new FileInfo(key);

        lock (_owedLock)
        {
            var state = Volatile.Read(ref _seedState);

            if (state == 1)
            {
                _mutatedDuringSeed?.Add(key);
                return;
            }

            if (state != 2 || !_trackedUploads.TryGetValue(key, out var entry))
            {
                return;
            }

            if (!data.Exists)
            {
                _RemoveTrackedUploadLocked(key);
                return;
            }

            _SetTrackedUploadLocked(key, entry.Declared, data.Length);
        }
    }

    /// <summary>Updates tracked owed bytes when a deferred upload declares its final length.</summary>
    private void _RecordUploadLengthSet(string folder, string fileId, long uploadLength, long currentOffset)
    {
        if (_options.MinimumFreeBytes is null || Volatile.Read(ref _seedState) == 0)
        {
            return;
        }

        var key = _UploadTrackingKey(folder, fileId);

        lock (_owedLock)
        {
            var state = Volatile.Read(ref _seedState);

            if (state == 1)
            {
                _mutatedDuringSeed?.Add(key);
                return;
            }

            if (state == 2)
            {
                _SetTrackedUploadLocked(key, uploadLength, currentOffset);
            }
        }
    }

    /// <summary>
    /// Counts the bytes a truncation gave back as owed again. A full upload is no longer tracked, so its length is read
    /// from disk.
    /// </summary>
    private async Task _RecordTruncationAsync(string folder, string fileId, CancellationToken cancellationToken)
    {
        if (
            _options.MinimumFreeBytes is not null
            && await _ReadUploadOwedAsync(folder, fileId, cancellationToken).ConfigureAwait(false) is { } entry
        )
        {
            _RecordUploadLengthSet(folder, fileId, entry.Declared, entry.Offset);
        }
    }

    /// <summary>Removes an upload's owed bytes when the upload is deleted or expired.</summary>
    private void _RecordUploadRemoved(string folder, string fileId)
    {
        if (_options.MinimumFreeBytes is null || Volatile.Read(ref _seedState) == 0)
        {
            return;
        }

        var key = _UploadTrackingKey(folder, fileId);

        lock (_owedLock)
        {
            var state = Volatile.Read(ref _seedState);

            if (state == 1)
            {
                _mutatedDuringSeed?.Add(key);
                return;
            }

            if (state == 2)
            {
                _RemoveTrackedUploadLocked(key);
            }
        }
    }

    private void _SetTrackedUploadLocked(string key, long declared, long offset)
    {
        if (_trackedUploads.TryGetValue(key, out var existing))
        {
            _trackedOwedBytes -= Math.Max(0L, existing.Declared - existing.Offset);
        }

        var owed = Math.Max(0L, declared - offset);

        if (owed > 0)
        {
            _trackedUploads[key] = (declared, offset);
            _trackedOwedBytes += owed;
        }
        else
        {
            _trackedUploads.Remove(key);
        }
    }

    private void _RemoveTrackedUploadLocked(string key)
    {
        if (_trackedUploads.Remove(key, out var existing))
        {
            _trackedOwedBytes -= Math.Max(0L, existing.Declared - existing.Offset);
        }
    }

    private static string _UploadTrackingKey(string folder, string fileId)
    {
        return Path.Combine(folder, fileId);
    }

    /// <summary>
    /// Scans existing unfinished uploads once to seed the incremental owed-bytes counter, re-reading any individual
    /// upload that was mutated while the initial scan was in flight.
    /// </summary>
    private async Task _SeedOwedBytesAsync(CancellationToken cancellationToken)
    {
        lock (_owedLock)
        {
            _owedScanCount++;
            _mutatedDuringSeed = [with(StringComparer.Ordinal)];
            Volatile.Write(ref _seedState, 1);
        }

        Dictionary<string, (long Declared, long Offset)> scanned;

        try
        {
            scanned = await _ScanOwedUploadsAsync(cancellationToken).ConfigureAwait(false);

            while (true)
            {
                List<string> dirty;

                lock (_owedLock)
                {
                    if (_mutatedDuringSeed is not { Count: > 0 })
                    {
                        _trackedUploads.Clear();
                        long totalOwed = 0;

                        foreach (var (key, entry) in scanned)
                        {
                            var owed = entry.Declared - entry.Offset;

                            if (owed > 0)
                            {
                                _trackedUploads[key] = entry;
                                totalOwed += owed;
                            }
                        }

                        _trackedOwedBytes = totalOwed;
                        _mutatedDuringSeed = null;
                        Volatile.Write(ref _lastScanTimestamp, _timeProvider.GetTimestamp());
                        Volatile.Write(ref _hasScanTimestamp, 1);
                        Volatile.Write(ref _seedState, 2);

                        return;
                    }

                    dirty = [.. _mutatedDuringSeed];
                    _mutatedDuringSeed.Clear();
                }

                foreach (var key in dirty)
                {
                    var folder = Path.GetDirectoryName(key);
                    var fileId = Path.GetFileName(key);

                    if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(fileId))
                    {
                        continue;
                    }

                    var entry = await _ReadUploadOwedAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

                    if (entry is { } value)
                    {
                        scanned[key] = value;
                    }
                    else
                    {
                        scanned.Remove(key);
                    }
                }
            }
        }
        catch
        {
            lock (_owedLock)
            {
                _mutatedDuringSeed = null;
                _trackedUploads.Clear();
                _trackedOwedBytes = 0;
                Volatile.Write(ref _seedState, 0);
            }

            throw;
        }
    }

    private async Task<Dictionary<string, (long Declared, long Offset)>> _ScanOwedUploadsAsync(
        CancellationToken cancellationToken
    )
    {
        var scanned = new Dictionary<string, (long Declared, long Offset)>(StringComparer.Ordinal);

        foreach (var (folder, _) in TusFileSystemPaths.EnumerateFolders(_root))
        {
            foreach (var fileId in TusFileSystemPaths.EnumerateFileIds(folder))
            {
                var entry = await _ReadUploadOwedAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

                if (entry is { } value)
                {
                    scanned[_UploadTrackingKey(folder, fileId)] = value;
                }
            }
        }

        return scanned;
    }

    private static async Task<(long Declared, long Offset)?> _ReadUploadOwedAsync(
        string folder,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        var data = new FileInfo(Path.Combine(folder, fileId));

        if (!data.Exists)
        {
            return null;
        }

        var declared = await _ReadLongAsync(folder, fileId, TusFileSystemPaths.UploadLengthExtension, cancellationToken)
            .ConfigureAwait(false)
            ?? await _ReadLongAsync(folder, fileId, TusFileSystemPaths.ReservedExtension, cancellationToken)
                .ConfigureAwait(false);

        return declared is { } length && length > data.Length ? (length, data.Length) : null;
    }

    private static async Task<long?> _ReadLongAsync(
        string folder,
        string fileId,
        string extension,
        CancellationToken cancellationToken
    )
    {
        var text = await TusFileSystemPaths
            .ReadOptionalAsync(TusFileSystemPaths.Sidecar(folder, fileId, extension), cancellationToken)
            .ConfigureAwait(false);

        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static long _VolumeFreeSpace(string root)
    {
        try
        {
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (DriveNotFoundException)
        {
            // The root is gone, so nothing can be stored; the startup check reports why.
            return 0;
        }
    }

    /// <summary>Room one creating request reserved, released once.</summary>
    private sealed class Reservation(TusFileSystemStore store, long bytes) : IDisposable
    {
        private int _released;

        public long Bytes => bytes;

        public void ReleaseLocked()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                store._pendingBytes -= bytes;
            }
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _released) != 0)
            {
                return;
            }

            lock (store._owedLock)
            {
                ReleaseLocked();
            }
        }
    }
}
