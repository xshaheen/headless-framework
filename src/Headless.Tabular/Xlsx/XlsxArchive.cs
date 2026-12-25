// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;

namespace Headless.Tabular.Xlsx;

/// <summary>Creates the zip entries of an <c>.xlsx</c> package for every writer.</summary>
internal static class XlsxArchive
{
    // The zip format's earliest time, which Excel itself stamps on every part. The default is the current time, which
    // would make two writes of the same content differ. Zip stores the clock reading without its offset, so the bytes
    // do not depend on the machine's time zone either.
    private static readonly DateTimeOffset _EntryTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static ZipArchiveEntry CreateEntry(ZipArchive archive, string path)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        entry.LastWriteTime = _EntryTime;
        return entry;
    }
}
