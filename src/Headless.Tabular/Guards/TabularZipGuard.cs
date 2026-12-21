// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;
using Headless.IO;

namespace Headless.Tabular.Guards;

/// <summary>
/// Pre-scans an <c>.xlsx</c> stream before Sylvan opens it: enforces maximum archive byte size, rejects legacy OLE2
/// <c>.xls</c> files, validates zip structure, and enforces entry count, total declared uncompressed size, and
/// compression ratio limits.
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
            _ValidateHeaderAndArchive(seekable, limits);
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

    private static void _ValidateHeaderAndArchive(Stream seekable, TabularLimitsOptions limits)
    {
        Span<byte> magic = stackalloc byte[8];
        var read = seekable.Read(magic);

        if (read >= Ole2Magic.Length && magic[..Ole2Magic.Length].SequenceEqual(Ole2Magic))
        {
            throw new TabularException(TabularErrors.TabularUnsupportedFormat("xls"));
        }

        if (read < ZipMagic.Length || !magic[..ZipMagic.Length].SequenceEqual(ZipMagic))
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

            long totalUncompressed = 0;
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
                    || totalUncompressed > zipLimits.MaxUncompressedBytes - uncompressed
                )
                {
                    throw new TabularException(
                        TabularErrors.TabularZipUncompressedLimitExceeded(zipLimits.MaxUncompressedBytes)
                    );
                }

                totalUncompressed += uncompressed;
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

            if (totalUncompressed > zipLimits.RatioThresholdBytes)
            {
                var totalRatio =
                    totalCompressed == 0 ? double.PositiveInfinity : (double)totalUncompressed / totalCompressed;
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
        }
    }
}
