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

    /// <summary>
    /// How long the upload stays reserved after its consumer dies. A running consumer renews its claim every third of
    /// this time, so the callback itself may take any time. From 1 second to 1 day. Defaults to 5 minutes.
    /// </summary>
    /// <remarks>
    /// Each host judges a claim on its own clock. A host whose clock runs more than two thirds of this time ahead of
    /// the consumer's can see a live claim as expired, so do not set it near the clock difference between hosts.
    /// </remarks>
    public TimeSpan ClaimDuration { get; init; } = TimeSpan.FromMinutes(5);
}
