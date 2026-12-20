// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Informational client/device metadata recorded on a session.</summary>
[PublicAPI]
public sealed record SessionDeviceMetadata
{
    public string? IpAddress { get; init; }
    public string? UserAgent { get; init; }
    public string? DeviceName { get; init; }
}
