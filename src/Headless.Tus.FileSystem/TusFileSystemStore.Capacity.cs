// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;

namespace Headless.Tus;

public sealed partial class TusFileSystemStore : ITusCapacityStore, IDisposable
{
    private static readonly object _ReservationKey = new();

    private readonly SemaphoreSlim _capacityGate = new(1, 1);
    private long _pendingBytes;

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
        return _options.MinimumFreeBytes is { } floor
            ? _ReserveAsync(context, bytes, floor, cancellationToken)
            : ValueTask.FromResult<string?>(null);
    }

    private async ValueTask<string?> _ReserveAsync(
        HttpContext context,
        long bytes,
        long floor,
        CancellationToken cancellationToken
    )
    {
        // One check at a time in this process, so two creates that fit only alone cannot both pass.
        await _capacityGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var owed = await _OwedBytesAsync(cancellationToken).ConfigureAwait(false);
            var pending = Interlocked.Read(ref _pendingBytes);
            var free = _availableFreeSpace(_root);

            if (free - owed - pending - bytes < floor)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"The upload store has no room for {bytes} more bytes: it keeps {floor} bytes free on its volume."
                );
            }

            var reservation = new Reservation(this, bytes);
            Interlocked.Add(ref _pendingBytes, bytes);
            context.Items[_ReservationKey] = reservation;
            // Released when the request ends, whether or not it created the upload.
            context.Response.RegisterForDispose(reservation);

            return null;
        }
        finally
        {
            _capacityGate.Release();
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
        if (_httpContextAccessor?.HttpContext?.Items[_ReservationKey] is not Reservation reservation)
        {
            return;
        }

        if (uploadLength < 0)
        {
            await TusFileSystemPaths
                .WriteAtomicallyAsync(
                    TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.ReservedExtension),
                    reservation.Bytes.ToString(CultureInfo.InvariantCulture),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        reservation.Dispose();
    }

    /// <summary>The bytes every unfinished upload in the root and every tenant folder still owes.</summary>
    private async Task<long> _OwedBytesAsync(CancellationToken cancellationToken)
    {
        long owed = 0;

        foreach (var (folder, _) in TusFileSystemPaths.EnumerateFolders(_root))
        {
            foreach (var fileId in TusFileSystemPaths.EnumerateFileIds(folder))
            {
                var data = new FileInfo(Path.Combine(folder, fileId));

                if (!data.Exists)
                {
                    continue;
                }

                var declared = await _ReadLongAsync(
                        folder,
                        fileId,
                        TusFileSystemPaths.UploadLengthExtension,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                    ?? await _ReadLongAsync(folder, fileId, TusFileSystemPaths.ReservedExtension, cancellationToken)
                        .ConfigureAwait(false);

                if (declared is { } length && length > data.Length)
                {
                    owed += length - data.Length;
                }
            }
        }

        return owed;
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

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Interlocked.Add(ref store._pendingBytes, -bytes);
            }
        }
    }
}
