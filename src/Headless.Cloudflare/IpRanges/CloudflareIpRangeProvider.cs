// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;

namespace Headless.Cloudflare;

/// <summary>
/// Holds the current <see cref="CloudflareIpRanges"/> snapshot: the compiled-in ranges until a refresh swaps in a
/// validated one. Reads and the swap are a single reference read or write, so a reader never sees a mix of two
/// snapshots.
/// </summary>
internal sealed class CloudflareIpRangeProvider : ICloudflareIpRangeProvider
{
    private volatile CloudflareIpRanges _current = CloudflareBuiltInIpRanges.Snapshot;

    public CloudflareIpRanges Current => _current;

    public bool IsCloudflareIp(IPAddress address) => _current.Contains(address);

    internal void Update(CloudflareIpRanges ranges) => _current = ranges;
}
