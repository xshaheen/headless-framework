// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IO;
using tusdotnet.Interfaces;
using tusdotnet.Models;

namespace Headless.Tus.Internal;

/// <summary>An upload whose content ends before a chunk that still awaits its checksum.</summary>
/// <param name="file">tusdotnet's file, whose content is every stored byte.</param>
/// <param name="readUnverifiedStart">
/// Reads where the unverified chunk starts, or <see langword="null"/> when every byte is verified.
/// </param>
internal sealed class TusVerifiedFile(ITusFile file, Func<CancellationToken, Task<long?>> readUnverifiedStart)
    : ITusFile
{
    public string Id => file.Id;

    public async Task<Stream> GetContentAsync(CancellationToken cancellationToken)
    {
        var content = await file.GetContentAsync(cancellationToken).ConfigureAwait(false);
        long? unverifiedStart;

        try
        {
            // Read once the content is open: a chunk can arrive between the request for this file and this call.
            unverifiedStart = await readUnverifiedStart(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await content.DisposeAsync().ConfigureAwait(false);

            throw;
        }

        if (unverifiedStart is not { } start)
        {
            return content;
        }

        // A slice does not own the stream it reads from, so the file is closed with it here.
        return new ActionableStream(content.ReadSlice(Math.Min(start, content.Length)), content.Dispose);
    }

    public Task<Dictionary<string, Metadata>> GetMetadataAsync(CancellationToken cancellationToken)
    {
        return file.GetMetadataAsync(cancellationToken);
    }
}
