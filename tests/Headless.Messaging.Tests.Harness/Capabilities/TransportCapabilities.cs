// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests.Capabilities;

/// <summary>Flags indicating transport-specific capabilities for conditional test execution.</summary>
/// <remarks>
/// <see cref="CapabilityProofs"/> names the test each flag stands on. Broker behavior such as ordering and
/// dead-lettering has no flag: <see cref="TransportConformanceManifest"/> declares it per provider with its evidence.
/// </remarks>
[PublicAPI]
public sealed class TransportCapabilities
{
    public static TransportCapabilities Default { get; } = new();

    public bool SupportsBusTransport { get; init; }

    public bool SupportsQueueTransport { get; init; }

    public bool SupportsHeaders { get; init; }
}
