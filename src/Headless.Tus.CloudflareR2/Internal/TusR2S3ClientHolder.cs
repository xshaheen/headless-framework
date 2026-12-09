// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using Amazon.S3;

namespace Headless.Tus.Internal;

/// <summary>
/// Owns the R2-tuned <see cref="IAmazonS3"/> client created by <c>UseCloudflareR2</c> so <see cref="TusS3Store"/>
/// and <see cref="TusS3BucketProvisioner"/> share one client with container-managed disposal without registering an
/// ambient <see cref="IAmazonS3"/> service in DI.
/// </summary>
internal sealed class TusR2S3ClientHolder(IAmazonS3 client) : IDisposable
{
    /// <summary>Cloudflare R2 signs every request against the <c>auto</c> region.</summary>
    internal const string Region = "auto";

    private int _disposed;

    public IAmazonS3 Client { get; } = client;

    public static TusR2S3ClientHolder Create(TusCloudflareR2StoreOptions options)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = options.GetEffectiveEndpointUrl(),
            ForcePathStyle = true,
            AuthenticationRegion = Region,
            // SDK v4 defaults add CRC checksums that R2 rejects; only send them when an operation requires it.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };

#pragma warning disable CA2000 // Ownership transfers to TusR2S3ClientHolder.
        var client = new AmazonS3Client(new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey), config);
#pragma warning restore CA2000

        return new TusR2S3ClientHolder(client);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Client.Dispose();
        }
    }
}
