// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Headless.Hosting;

namespace Headless.Blobs.S3;

internal sealed class S3BucketProvisioner(
    S3BlobClient store,
    string container,
    string? storeName,
    bool createOnLoopback,
    Func<IAmazonS3, string, CancellationToken, Task>? configureOnLoopback
) : IResourceProvisioner
{
    private readonly string _bucket = BlobLocationResolver.ResolveContainer(container, store.Normalizer);

    public string Kind => SetupS3Blob.BucketResourceKind;
    public string Name => storeName is null ? _bucket : $"{storeName}/{_bucket}";

    // A blob store does not own every object in the bucket.
    public bool CanPurge => false;
    public bool CanDelete => false;

    public async Task ProvisionAsync(CancellationToken cancellationToken)
    {
        // Inspect the actual client, not reloadable options that may have changed since the store was built.
        var local =
            Uri.TryCreate(store.Client.Config.ServiceURL, UriKind.Absolute, out var endpoint) && endpoint.IsLoopback;
        await _EnsureAsync(local && createOnLoopback, cancellationToken).ConfigureAwait(false);

        // Re-apply on a retry if the first deploy created the bucket but failed to configure it.
        if (local && configureOnLoopback is not null)
        {
            await configureOnLoopback(store.Client, _bucket, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task VerifyAsync(CancellationToken cancellationToken) =>
        _EnsureAsync(createIfMissing: false, cancellationToken);

    private async Task _EnsureAsync(bool createIfMissing, CancellationToken cancellationToken)
    {
        try
        {
            await store.ProbeBucketAsync(_bucket, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            if (!createIfMissing)
            {
                throw new ResourceProvisioningException(
                    $"Blob bucket '{Name}' is missing. Provision it before starting the host.",
                    e
                );
            }

            await S3BlobContainerManager
                .CreateBucketAsync(store.Client, _bucket, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.Forbidden)
        {
            throw new ResourceProvisioningException(
                $"Access denied to blob bucket '{Name}'. Check the bucket name and list permission.",
                e
            );
        }
    }

    public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            await store.ProbeBucketAsync(_bucket, cancellationToken).ConfigureAwait(false);
            return [new("bucket", "exists")];
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return [new("bucket", "missing")];
        }
    }

    public Task PurgeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task DeleteAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
}
