// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Headless.Tus.Benchmarks;

/// <summary>One RustFS container both stores upload to, each into its own bucket.</summary>
internal sealed class RustFsServer : IAsyncDisposable
{
    // The image the RustFS integration fixtures pin: the multi-arch digest keeps a fresh pull from changing server
    // behavior between runs.
    private const string _Image =
        "rustfs/rustfs:1.0.7@sha256:69bd3c4d8d79b74723bfd68c9fbd9085155d4d4b44a5a136d87502f3075cc68c";

    private const ushort _Port = 9000;
    private const string _AccessKey = "rustfs-benchmark";
    private const string _SecretKey = "rustfs-benchmark-secret";

    private readonly IContainer _container;

    private RustFsServer(IContainer container)
    {
        _container = container;
    }

    public static async Task<RustFsServer> StartAsync()
    {
        var container = new ContainerBuilder(_Image)
            .WithPortBinding(_Port, assignRandomHostPort: true)
            .WithEnvironment("RUSTFS_ACCESS_KEY", _AccessKey)
            .WithEnvironment("RUSTFS_SECRET_KEY", _SecretKey)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(request => request.ForPath("/health/ready").ForPort(_Port))
            )
            .Build();
        await container.StartAsync();

        return new RustFsServer(container);
    }

    /// <summary>
    /// Creates an S3 client configured the way the docs tell an application to reach a non-AWS endpoint: path style,
    /// an explicit authentication region, and checksums only where an operation requires them.
    /// </summary>
    public AmazonS3Client CreateClient(HttpClientFactory? httpClientFactory = null)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = new UriBuilder(
                Uri.UriSchemeHttp,
                _container.Hostname,
                _container.GetMappedPublicPort(_Port)
            ).ToString(),
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };

        if (httpClientFactory is not null)
        {
            config.HttpClientFactory = httpClientFactory;
        }

        return new AmazonS3Client(new BasicAWSCredentials(_AccessKey, _SecretKey), config);
    }

    public async Task CreateBucketAsync(string bucket)
    {
        using var client = CreateClient();
        await client.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
    }

    public ValueTask DisposeAsync()
    {
        return _container.DisposeAsync();
    }
}
