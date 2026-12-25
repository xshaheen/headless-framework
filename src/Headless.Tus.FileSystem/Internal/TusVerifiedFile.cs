// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IO;
using tusdotnet.Interfaces;
using tusdotnet.Models;

namespace Headless.Tus.Internal;

/// <summary>An upload whose content ends before a chunk that still awaits its checksum.</summary>
internal sealed class TusVerifiedFile(ITusFile file, long verifiedLength) : ITusFile
{
    public string Id => file.Id;

    public async Task<Stream> GetContentAsync(CancellationToken cancellationToken)
    {
        var content = await file.GetContentAsync(cancellationToken).ConfigureAwait(false);

        // A slice does not own the stream it reads from, so the file is closed with it here.
        return new ActionableStream(content.ReadSlice(Math.Min(verifiedLength, content.Length)), content.Dispose);
    }

    public Task<Dictionary<string, Metadata>> GetMetadataAsync(CancellationToken cancellationToken)
    {
        return file.GetMetadataAsync(cancellationToken);
    }
}
