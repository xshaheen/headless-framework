// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.IO.Compression;
using Headless.IO;

namespace Headless.Tabular.Guards;

/// <summary>
/// Pre-scans an <c>.xlsx</c> stream before Sylvan opens it: enforces maximum archive byte size, rejects legacy OLE2
/// <c>.xls</c> files, validates zip structure, enforces entry count, declared uncompressed size, and compression ratio
/// limits, and streams every entry through an actual inflated-byte budget so forged zip headers cannot bypass
/// decompression caps.
/// </summary>
internal static class TabularZipGuard
{
    private static ReadOnlySpan<byte> Ole2Magic => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    private static ReadOnlySpan<byte> ZipMagic => [0x50, 0x4B, 0x03, 0x04];

    public static async ValueTask<(Stream SeekableStream, bool OwnsStream)> ValidateAndPrepareAsync(
        Stream source,
        TabularLimitsOptions limits,
        CancellationToken cancellationToken
    )
    {
        Stream seekable;
        bool ownsStream;

        if (source.CanSeek)
        {
            if (source.Length > limits.MaxBytes)
            {
                throw new TabularException(TabularErrors.TabularByteLimitExceeded(limits.MaxBytes));
            }

            source.Position = 0;
            seekable = source;
            ownsStream = false;
        }
        else
        {
            // ZipArchive requires a seekable stream; copy through SizeLimitedReadStream so oversized uploads fail fast.
            var memory = new MemoryStream();
            try
            {
                await using var limited = new SizeLimitedReadStream(source, limits.MaxBytes, leaveOpen: true);
                await limited.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
                memory.Position = 0;
                seekable = memory;
                ownsStream = true;
            }
            catch (StreamSizeLimitExceededException ex)
            {
                await memory.DisposeAsync().ConfigureAwait(false);
                throw new TabularException(TabularErrors.TabularByteLimitExceeded(limits.MaxBytes), ex);
            }
            catch
            {
                await memory.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        try
        {
            await _ValidateHeaderAndArchiveAsync(seekable, limits, cancellationToken).ConfigureAwait(false);
            seekable.Position = 0;
            return (seekable, ownsStream);
        }
        catch
        {
            if (ownsStream)
            {
                await seekable.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    private static async ValueTask _ValidateHeaderAndArchiveAsync(
        Stream seekable,
        TabularLimitsOptions limits,
        CancellationToken cancellationToken
    )
    {
        var magic = new byte[8];
        var read = await seekable.ReadAsync(magic, cancellationToken).ConfigureAwait(false);

        if (read >= Ole2Magic.Length && magic.AsSpan(0, Ole2Magic.Length).SequenceEqual(Ole2Magic))
        {
            throw new TabularException(TabularErrors.TabularUnsupportedFormat("xls"));
        }

        if (read < ZipMagic.Length || !magic.AsSpan(0, ZipMagic.Length).SequenceEqual(ZipMagic))
        {
            throw new TabularException(TabularErrors.TabularInvalidArchive());
        }

        seekable.Position = 0;

        ZipArchive archive;
        try
        {
            archive = new ZipArchive(seekable, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
        }

        using (archive)
        {
            var zipLimits = limits.Zip;

            if (archive.Entries.Count > zipLimits.MaxEntries)
            {
                throw new TabularException(TabularErrors.TabularZipEntryLimitExceeded(zipLimits.MaxEntries));
            }

            long totalDeclaredUncompressed = 0;
            long totalCompressed = 0;
            var hasContentTypes = false;
            var hasWorkbook = false;

            foreach (var entry in archive.Entries)
            {
                if (string.Equals(entry.FullName, "[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
                {
                    hasContentTypes = true;
                }
                else if (
                    entry.FullName.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)
                    && entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                )
                {
                    hasWorkbook = true;
                }

                var uncompressed = entry.Length;
                var compressed = entry.CompressedLength;

                if (uncompressed < 0 || compressed < 0)
                {
                    throw new TabularException(TabularErrors.TabularInvalidArchive());
                }

                if (
                    uncompressed > zipLimits.MaxUncompressedBytes
                    || totalDeclaredUncompressed > zipLimits.MaxUncompressedBytes - uncompressed
                )
                {
                    throw new TabularException(
                        TabularErrors.TabularZipUncompressedLimitExceeded(zipLimits.MaxUncompressedBytes)
                    );
                }

                totalDeclaredUncompressed += uncompressed;
                totalCompressed += compressed;

                if (uncompressed > zipLimits.RatioThresholdBytes)
                {
                    var entryRatio = compressed == 0 ? double.PositiveInfinity : (double)uncompressed / compressed;
                    if (entryRatio > zipLimits.MaxCompressionRatio)
                    {
                        throw new TabularException(
                            TabularErrors.TabularZipRatioExceeded(
                                zipLimits.MaxCompressionRatio.ToString("0.##", CultureInfo.InvariantCulture)
                            )
                        );
                    }
                }
            }

            if (totalDeclaredUncompressed > zipLimits.RatioThresholdBytes)
            {
                var totalRatio =
                    totalCompressed == 0
                        ? double.PositiveInfinity
                        : (double)totalDeclaredUncompressed / totalCompressed;
                if (totalRatio > zipLimits.MaxCompressionRatio)
                {
                    throw new TabularException(
                        TabularErrors.TabularZipRatioExceeded(
                            zipLimits.MaxCompressionRatio.ToString("0.##", CultureInfo.InvariantCulture)
                        )
                    );
                }
            }

            if (!hasContentTypes || !hasWorkbook)
            {
                throw new TabularException(TabularErrors.TabularInvalidArchive());
            }

            // Stream-inflate every entry through an actual byte-budget wrapper so forged zip headers (where the
            // declared entry.Length underreports the true deflate stream size) cannot bypass decompression limits.
            await _VerifyActualInflatedBudgetAsync(archive, zipLimits, totalCompressed, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask _VerifyActualInflatedBudgetAsync(
        ZipArchive archive,
        TabularZipLimitsOptions zipLimits,
        long totalCompressed,
        CancellationToken cancellationToken
    )
    {
        var sharedBudget = new InflatedByteBudget(zipLimits.MaxUncompressedBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(16_384);

        try
        {
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Stream entryStream;
                try
                {
                    entryStream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
                }

                await using var budgeted = new InflatedBudgetReadStream(entryStream, sharedBudget);

                long entryActualBytes = 0;
                try
                {
                    int n;
                    while ((n = await budgeted.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        entryActualBytes += n;

                        if (entryActualBytes > zipLimits.RatioThresholdBytes)
                        {
                            var actualRatio =
                                entry.CompressedLength == 0
                                    ? double.PositiveInfinity
                                    : (double)entryActualBytes / entry.CompressedLength;

                            if (actualRatio > zipLimits.MaxCompressionRatio)
                            {
                                throw new TabularException(
                                    TabularErrors.TabularZipRatioExceeded(
                                        zipLimits.MaxCompressionRatio.ToString("0.##", CultureInfo.InvariantCulture)
                                    )
                                );
                            }
                        }
                    }
                }
                catch (InvalidDataException ex)
                {
                    throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
                }
            }

            if (sharedBudget.TotalBytesRead > zipLimits.RatioThresholdBytes)
            {
                var totalActualRatio =
                    totalCompressed == 0
                        ? double.PositiveInfinity
                        : (double)sharedBudget.TotalBytesRead / totalCompressed;

                if (totalActualRatio > zipLimits.MaxCompressionRatio)
                {
                    throw new TabularException(
                        TabularErrors.TabularZipRatioExceeded(
                            zipLimits.MaxCompressionRatio.ToString("0.##", CultureInfo.InvariantCulture)
                        )
                    );
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>Shared running inflated-byte budget across all entries of a single <c>.xlsx</c> archive.</summary>
internal sealed class InflatedByteBudget(long maxBytes)
{
    public long MaxBytes { get; } = maxBytes;

    public long TotalBytesRead { get; private set; }

    public void AddAndCheck(int bytesRead)
    {
        if (bytesRead <= 0)
        {
            return;
        }

        if (TotalBytesRead > MaxBytes - bytesRead)
        {
            throw new TabularException(TabularErrors.TabularZipUncompressedLimitExceeded(MaxBytes));
        }

        TotalBytesRead += bytesRead;
    }
}

/// <summary>Read-only stream wrapper that enforces a shared <see cref="InflatedByteBudget" /> on every read.</summary>
internal sealed class InflatedBudgetReadStream(Stream inner, InflatedByteBudget budget) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        budget.AddAndCheck(read);
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        budget.AddAndCheck(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        budget.AddAndCheck(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
