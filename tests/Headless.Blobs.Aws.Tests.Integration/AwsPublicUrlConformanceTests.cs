// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using Amazon.S3;
using Headless.Blobs;
using Headless.Blobs.Aws;
using Headless.IO;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class AwsPublicUrlConformanceTests : PublicUrlBlobStorageConformanceTests
{
    protected override IBlobStorage CreateStorageWithoutPublicUrls()
    {
        return _Create(new AwsBlobStorageOptions());
    }

    protected override IBlobStorage CreateStorageWithPublicUrls(IReadOnlyDictionary<string, string> containerBaseUrls)
    {
        var options = new AwsBlobStorageOptions
        {
            PublicContainerBaseUrls = new Dictionary<string, string>(
                containerBaseUrls,
                StringComparer.OrdinalIgnoreCase
            ),
        };

        return _Create(options);
    }

    private static IBlobStorage _Create(AwsBlobStorageOptions options)
    {
#pragma warning disable CA2000 // Ownership transfers to AwsBlobStorage.
        var client = new AmazonS3Client(
            new BasicAWSCredentials("ak", "sk"),
            new AmazonS3Config { ServiceURL = "https://s3.example.com", ForcePathStyle = true }
        );
#pragma warning restore CA2000

        var wrapped = Options.Create(options);
        var normalizer = new AwsBlobNamingNormalizer();
        var mimeTypeProvider = new MimeTypeProvider();

        return options.PublicContainerBaseUrls.Count > 0
            ? new AwsPublicUrlBlobStorage(client, mimeTypeProvider, TimeProvider.System, wrapped, normalizer)
            : new AwsBlobStorage(client, mimeTypeProvider, TimeProvider.System, wrapped, normalizer);
    }
}

public sealed class S3CompatiblePublicUrlConformanceTests : PublicUrlBlobStorageConformanceTests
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
        var s3Options = new S3CompatibleBlobStorageOptions
        {
            ServiceUrl = "https://minio.example.com",
            AccessKeyId = "ak",
            SecretAccessKey = "sk",
            PublicContainerBaseUrls = new Dictionary<string, string>(
                containerBaseUrls,
                StringComparer.OrdinalIgnoreCase
            ),
        };
        var awsOptions = new AwsBlobStorageOptions();
        S3ClientFactory.ApplyS3CompatibleDefaults(awsOptions, s3Options);

#pragma warning disable CA2000 // Ownership transfers to AwsBlobStorage.
        var client = S3ClientFactory.CreateS3Compatible(s3Options);
#pragma warning restore CA2000

        var wrapped = Options.Create(awsOptions);
        var normalizer = new AwsBlobNamingNormalizer();
        var mimeTypeProvider = new MimeTypeProvider();

        return awsOptions.PublicContainerBaseUrls.Count > 0
            ? new AwsPublicUrlBlobStorage(client, mimeTypeProvider, TimeProvider.System, wrapped, normalizer)
            : new AwsBlobStorage(client, mimeTypeProvider, TimeProvider.System, wrapped, normalizer);
    }
}
