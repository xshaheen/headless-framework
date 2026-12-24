// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Informational client/device metadata recorded on a session.</summary>
[PublicAPI]
public sealed record SessionDeviceMetadata
{
    public string? IpAddress { get; init; }
    public string? UserAgent { get; init; }
    public string? DeviceName { get; init; }

    /// <summary>Optional extensible device/client attributes (e.g., fingerprint, geo region) preserved across refreshes.</summary>
    public IReadOnlyDictionary<string, string>? Properties { get; init; }
}
