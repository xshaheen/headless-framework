// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using Amazon.S3.Model;

namespace Headless.Blobs.S3;

/// <summary>
/// The SDK client shared by one S3, S3-compatible, or Cloudflare R2 blob store. Resolve it unkeyed for the
/// default store or keyed by the named store. The service provider owns its lifetime.
/// </summary>
[PublicAPI]
public sealed class S3BlobClient : IDisposable
{
    internal S3BlobClient(IAmazonS3 client, IBlobNamingNormalizer normalizer)
    {
        Client = client;
        Normalizer = normalizer;
    }

    /// <summary>The store's configured client. Do not dispose it or change its configuration.</summary>
    public IAmazonS3 Client { get; }

    internal IBlobNamingNormalizer Normalizer { get; }

    internal Task ProbeBucketAsync(string bucket, CancellationToken cancellationToken)
    {
        // Bucket-scoped credentials can list keys but cannot enumerate the account's buckets.
        return Client.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = bucket, MaxKeys = 1 },
            cancellationToken
        );
    }

    /// <summary>Releases the shared client when the service provider shuts down.</summary>
    public void Dispose() => Client.Dispose();
}
