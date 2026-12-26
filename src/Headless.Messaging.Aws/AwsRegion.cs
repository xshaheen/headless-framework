// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon;
using Amazon.Runtime;

namespace Headless.Messaging.Aws;

internal static class AwsRegion
{
    /// <summary>The SDK's own chain: environment variables, the shared config profile, then instance metadata.</summary>
    public static string? ResolveFromSdk() => FallbackRegionFactory.GetRegionEndpoint()?.SystemName;

    /// <summary>The endpoint of a region that <see cref="AmazonSqsMessagingOptionsValidator"/> accepted.</summary>
    public static RegionEndpoint GetEndpoint(AmazonSqsMessagingOptions options)
    {
        return RegionEndpoint.GetBySystemName(options.Region);
    }

    /// <summary>
    /// The region that signs requests to <paramref name="serviceUrl"/>, or <see langword="null"/> when the URL's host
    /// names an AWS region and the SDK signs for that one.
    /// </summary>
    public static string? GetSigningRegion(string serviceUrl, AmazonSqsMessagingOptions options)
    {
        // For a host that names no region, the SDK signs for AWS_REGION, the shared config profile, or us-east-1, and
        // never sees the configured region. It also takes any region-shaped text for a region, such as us-proxy-1 in
        // bus-proxy-1.internal or us-east-1 inside bus-east-1.example.com, so only a known region on a label boundary
        // counts as named.
        var hostNamesRegion =
            Uri.TryCreate(serviceUrl, UriKind.Absolute, out var uri) && _HostNamesKnownRegion(uri.Host);

        return hostNamesRegion ? null : options.Region;
    }

    private static bool _HostNamesKnownRegion(string host)
    {
        foreach (var label in host.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var region in RegionEndpoint.EnumerableAllRegions)
            {
                if (_LabelNamesRegion(label, region.SystemName) && IsKnown(region.SystemName))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool _LabelNamesRegion(string label, string regionName)
    {
        if (label.Length == regionName.Length)
        {
            return label.Equals(regionName, StringComparison.OrdinalIgnoreCase);
        }

        return label.Length > regionName.Length
            && label[label.Length - regionName.Length - 1] == '-'
            && label.EndsWith(regionName, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsKnown(string systemName)
    {
        try
        {
            // The SDK builds an endpoint for any host-safe name, so a typo would otherwise surface only as a DNS
            // failure on the first call. The display name is the one mark it leaves on a name that is not a region:
            // "Unknown", "China (Unknown)", or "Global" for a partition pseudo-region such as aws-global.
            var displayName = RegionEndpoint.GetBySystemName(systemName).DisplayName;

            return !displayName.Contains("Unknown", StringComparison.Ordinal)
                && !string.Equals(displayName, "Global", StringComparison.Ordinal);
        }
        catch (AmazonClientException)
        {
            // The name cannot be part of a host name.
            return false;
        }
    }
}
