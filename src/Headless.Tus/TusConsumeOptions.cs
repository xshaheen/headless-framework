// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>How to open a finished upload for a single consumer.</summary>
[PublicAPI]
public sealed class TusConsumeOptions
{
    /// <summary>The endpoint that created the upload. Empty selects the default endpoint.</summary>
    public string EndpointName { get; init; } = string.Empty;

    /// <summary>
    /// Give the callback a seekable stream at position zero. A forward-only stream is buffered up to the
    /// upload's declared length, spilling to a temporary file above 64 KiB. Defaults to streaming directly.
    /// </summary>
    public bool RequireSeekable { get; init; }
}
