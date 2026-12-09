// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;

namespace Headless.Blobs.CloudflareR2.Internal;

/// <summary>
/// Owns the per-store <see cref="IAmazonS3"/> client so both <c>AwsBlobStorage</c> and the store's readiness health
/// check share one client instance and the DI container disposes it exactly once.
/// </summary>
internal sealed class R2ClientHolder(IAmazonS3 client) : IDisposable
{
    public IAmazonS3 Client { get; } = client;

    public void Dispose()
    {
        Client.Dispose();
    }
}
