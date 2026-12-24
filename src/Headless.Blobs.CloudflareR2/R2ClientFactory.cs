// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Amazon.S3;
using Headless.Blobs.S3;

[assembly: InternalsVisibleTo("Headless.Blobs.CloudflareR2.Tests.Integration")]

namespace Headless.Blobs.CloudflareR2;

/// <summary>
/// Builds the R2-tuned <see cref="IAmazonS3"/>. Centralized so the DI setup and the conformance test fixture
/// share one source of truth for the R2 client configuration and cannot drift apart.
/// </summary>
internal static class R2ClientFactory
{
    public static bool IsLoopbackHttp(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var endpoint)
            && string.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
            && endpoint.IsLoopback;
    }

    public static IAmazonS3 Create(R2BlobStorageOptions options)
    {
        var endpoint = options.GetEffectiveEndpointUrl();
        return S3ClientFactory.CreateS3Compatible(
            endpoint,
            options.AccessKeyId,
            options.SecretAccessKey,
            IsLoopbackHttp(endpoint) ? "us-east-1" : "auto"
        );
    }
}
