// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using Amazon.S3;
using Headless.Blobs;
using Headless.Blobs.Aws;
using Headless.Blobs.CloudflareR2;
using Headless.IO;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class CloudflareR2PublicUrlConformanceTests : PublicUrlBlobStorageConformanceTests
{
    protected override IBlobStorage CreateStorageWithoutPublicUrls()
    {
        return _Create(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    protected override IBlobStorage CreateStorageWithPublicUrls(IReadOnlyDictionary<string, string> containerBaseUrls)
    {
        return _Create(containerBaseUrls);
    }

    private static IBlobStorage _Create(IReadOnlyDictionary<string, string> containerBaseUrls)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = "https://testacc.r2.cloudflarestorage.com",
            ForcePathStyle = true,
            AuthenticationRegion = R2ClientFactory.Region,
        };

#pragma warning disable CA2000 // Ownership transfers to AwsBlobStorage.
        var client = new AmazonS3Client(new BasicAWSCredentials("ak", "sk"), config);
#pragma warning restore CA2000

        var awsOptions = new AwsBlobStorageOptions
        {
            CannedAcl = null,
            UseChunkEncoding = false,
            DisablePayloadSigning = true,
            PublicContainerBaseUrls = new Dictionary<string, string>(
                containerBaseUrls,
                StringComparer.OrdinalIgnoreCase
            ),
        };
        var wrapped = Options.Create(awsOptions);
        var normalizer = new R2BlobNamingNormalizer();
        var mimeTypeProvider = new MimeTypeProvider();

        return awsOptions.PublicContainerBaseUrls.Count > 0
            ? new AwsPublicUrlBlobStorage(client, mimeTypeProvider, TimeProvider.System, wrapped, normalizer)
            {
                SupportsSourcePreconditions = false,
            }
            : new AwsBlobStorage(client, mimeTypeProvider, TimeProvider.System, wrapped, normalizer)
            {
                SupportsSourcePreconditions = false,
            };
    }
}
