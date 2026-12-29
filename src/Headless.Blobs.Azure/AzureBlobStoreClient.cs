// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Storage.Blobs;

namespace Headless.Blobs.Azure;

/// <summary>
/// Per-store singleton holder for the <see cref="BlobServiceClient"/> shared by an Azure blob store, its
/// <see cref="IBlobContainerManager"/>, and its readiness health check.
/// </summary>
internal sealed class AzureBlobStoreClient(BlobServiceClient client)
{
    public BlobServiceClient Client { get; } = client;
}
