// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.Extensions.NETCore.Setup;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Blobs;
using Headless.Blobs.Aws;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class AwsBlobStorageOptionsTests : TestBase
{
    private const int _MultipartPartSize = 5 * 1024 * 1024;

    private readonly IAmazonS3 _s3 = Substitute.For<IAmazonS3>();

    private AwsBlobStorage _CreateSut(AwsBlobStorageOptions options, bool ownsClient = true)
    {
        var wrapped = Options.Create(options);
        var normalizer = new AwsBlobNamingNormalizer();
        var mimeTypeProvider = new MimeTypeProvider();

        return options.PublicContainerBaseUrls.Count > 0
            ? new AwsPublicUrlBlobStorage(_s3, mimeTypeProvider, TimeProvider.System, wrapped, normalizer)
            {
                OwnsClient = ownsClient,
            }
            : new AwsBlobStorage(_s3, mimeTypeProvider, TimeProvider.System, wrapped, normalizer)
            {
                OwnsClient = ownsClient,
            };
    }

    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return inner.Read(buffer, offset, count);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }

    #region CacheControl across all three upload paths

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("must-revalidate, max-age=7776000", "must-revalidate, max-age=7776000")]
    [InlineData("public, max-age=31536000, immutable", "public, max-age=31536000, immutable")]
    public async Task seekable_upload_applies_configured_cache_control(string? configured, string? expected)
    {
        PutObjectRequest? captured = null;
        _s3.PutObjectAsync(Arg.Do<PutObjectRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        await using var sut = _CreateSut(new AwsBlobStorageOptions { CacheControl = configured });
        await using var content = new MemoryStream("payload"u8.ToArray());

        await sut.UploadAsync(new BlobLocation("assets", "logo.png"), content, cancellationToken: AbortToken);

        captured.Should().NotBeNull();
        captured!.Headers.CacheControl.Should().Be(expected);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("must-revalidate, max-age=7776000", "must-revalidate, max-age=7776000")]
    [InlineData("public, max-age=31536000, immutable", "public, max-age=31536000, immutable")]
    public async Task small_non_seekable_upload_applies_configured_cache_control(string? configured, string? expected)
    {
        PutObjectRequest? captured = null;
        _s3.PutObjectAsync(Arg.Do<PutObjectRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        await using var sut = _CreateSut(new AwsBlobStorageOptions { CacheControl = configured });
        await using var backing = new MemoryStream("small-non-seekable"u8.ToArray());
        await using var content = new NonSeekableStream(backing);

        await sut.UploadAsync(new BlobLocation("assets", "small.bin"), content, cancellationToken: AbortToken);

        captured.Should().NotBeNull();
        captured!.Headers.CacheControl.Should().Be(expected);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("must-revalidate, max-age=7776000", "must-revalidate, max-age=7776000")]
    [InlineData("public, max-age=31536000, immutable", "public, max-age=31536000, immutable")]
    public async Task multipart_non_seekable_upload_applies_configured_cache_control(
        string? configured,
        string? expected
    )
    {
        InitiateMultipartUploadRequest? captured = null;
        _s3.InitiateMultipartUploadAsync(
                Arg.Do<InitiateMultipartUploadRequest>(r => captured = r),
                Arg.Any<CancellationToken>()
            )
            .Returns(new InitiateMultipartUploadResponse { HttpStatusCode = HttpStatusCode.OK, UploadId = "u-1" });
        _s3.UploadPartAsync(Arg.Any<UploadPartRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => new UploadPartResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                ETag = $"\"e{ci.Arg<UploadPartRequest>().PartNumber}\"",
            });
        _s3.CompleteMultipartUploadAsync(Arg.Any<CompleteMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CompleteMultipartUploadResponse { HttpStatusCode = HttpStatusCode.OK });

        await using var sut = _CreateSut(new AwsBlobStorageOptions { CacheControl = configured });
        await using var backing = new MemoryStream(new byte[_MultipartPartSize + 1024]);
        await using var content = new NonSeekableStream(backing);

        await sut.UploadAsync(new BlobLocation("assets", "large.bin"), content, cancellationToken: AbortToken);

        captured.Should().NotBeNull();
        captured!.Headers.CacheControl.Should().Be(expected);
    }

    [Fact]
    public void default_cache_control_preserves_existing_ninety_day_header()
    {
        new AwsBlobStorageOptions().CacheControl.Should().Be("must-revalidate, max-age=7776000");
        new S3CompatibleBlobStorageOptions().CacheControl.Should().Be("must-revalidate, max-age=7776000");
    }

    #endregion

    #region Client ownership

    [Fact]
    public async Task dispose_skips_s3_client_when_not_owned()
    {
        var sut = _CreateSut(new AwsBlobStorageOptions(), ownsClient: false);

        await sut.DisposeAsync();

        _s3.DidNotReceive().Dispose();
    }

    [Fact]
    public async Task dispose_releases_s3_client_once_when_owned()
    {
        var sut = _CreateSut(new AwsBlobStorageOptions(), ownsClient: true);

        await sut.DisposeAsync();
        await sut.DisposeAsync();

        _s3.Received(1).Dispose();
    }

    #endregion

    #region Public URLs and validation

    [Fact]
    public async Task aws_public_url_storage_encodes_segments_preserves_base_path_and_returns_null_for_unmapped()
    {
        var options = new AwsBlobStorageOptions
        {
            PublicContainerBaseUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["assets"] = "https://cdn.example.com/media",
            },
        };

        await using var sut = _CreateSut(options);

        sut.Should().BeAssignableTo<IPublicUrlBlobStorage>();
        var publicStorage = (IPublicUrlBlobStorage)sut;

        publicStorage
            .GetPublicUrl(new BlobLocation("assets", "acme", "hero image#1.png"))!
            .AbsoluteUri.Should()
            .Be("https://cdn.example.com/media/acme/hero%20image%231.png");

        publicStorage
            .GetPublicUrl(new BlobLocation("ASSETS", "100% done?v=1", "تقرير.pdf"))!
            .AbsoluteUri.Should()
            .Be("https://cdn.example.com/media/100%25%20done%3Fv%3D1/%D8%AA%D9%82%D8%B1%D9%8A%D8%B1.pdf");

        publicStorage.GetPublicUrl(new BlobLocation("private", "secret.pdf")).Should().BeNull();
    }

    [Theory]
    [InlineData("", "https://cdn.example.com")]
    [InlineData("   ", "https://cdn.example.com")]
    [InlineData("assets", "http://cdn.example.com")]
    [InlineData("assets", "/relative/path")]
    [InlineData("assets", "https://cdn.example.com?foo=bar")]
    [InlineData("assets", "https://cdn.example.com#frag")]
    [InlineData("assets", "https://user:pass@cdn.example.com")]
    public void options_validators_reject_invalid_public_container_base_urls(string container, string baseUrl)
    {
        var awsOptions = new AwsBlobStorageOptions
        {
            PublicContainerBaseUrls = new Dictionary<string, string>(StringComparer.Ordinal) { [container] = baseUrl },
        };
        var s3Options = new S3CompatibleBlobStorageOptions
        {
            ServiceUrl = "https://minio.example.com",
            AccessKeyId = "ak",
            SecretAccessKey = "sk",
            PublicContainerBaseUrls = new Dictionary<string, string>(StringComparer.Ordinal) { [container] = baseUrl },
        };

        new AwsBlobStorageOptionsValidator().Validate(awsOptions).IsValid.Should().BeFalse();
        new S3CompatibleBlobStorageOptionsValidator().Validate(s3Options).IsValid.Should().BeFalse();
    }

    [Fact]
    public void options_validator_rejects_colliding_normalized_container_keys()
    {
        var awsOptions = new AwsBlobStorageOptions
        {
            PublicContainerBaseUrls = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["my_assets"] = "https://cdn-a.example.com",
                ["myassets"] = "https://cdn-b.example.com",
            },
        };

        new AwsBlobStorageOptionsValidator().Validate(awsOptions).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task setup_registers_public_url_capability_honestly_for_aws_and_s3_compatible()
    {
        var awsSdkOptions = new AWSOptions
        {
            Credentials = new BasicAWSCredentials("ak", "sk"),
            DefaultClientConfig = { ServiceURL = "https://s3.example.com" },
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMimeTypeProvider, MimeTypeProvider>();
        services.AddHeadlessBlobs(blobs =>
        {
            blobs.UseAws(
                options => options.PublicContainerBaseUrls["assets"] = "https://cdn.example.com/aws",
                awsSdkOptions
            );
            blobs.AddNamed("aws-private", instance => instance.UseAws(_ => { }, awsSdkOptions));
            blobs.AddNamed(
                "s3-public",
                instance =>
                    instance.UseS3Compatible(
                        "https://minio.example.com",
                        "ak",
                        "sk",
                        options =>
                        {
                            options.CacheControl = "public, max-age=60";
                            options.PublicContainerBaseUrls["media"] = "https://cdn.example.com/minio";
                        }
                    )
            );
            blobs.AddNamed("s3-private", instance => instance.UseS3Compatible("https://minio.example.com", "ak", "sk"));
        });

        await using var sp = services.BuildServiceProvider();
        var provider = sp.GetRequiredService<IBlobStorageProvider>();

        var awsPublic = sp.GetRequiredService<IBlobStorage>();
        awsPublic.Should().BeAssignableTo<IPublicUrlBlobStorage>();
        ((IPublicUrlBlobStorage)awsPublic)
            .GetPublicUrl(new BlobLocation("assets", "a.png"))!
            .AbsoluteUri.Should()
            .Be("https://cdn.example.com/aws/a.png");

        provider.GetStorage("aws-private").Should().NotBeAssignableTo<IPublicUrlBlobStorage>();

        var s3Public = provider.GetStorage("s3-public");
        s3Public.Should().BeAssignableTo<IPublicUrlBlobStorage>();
        ((IPublicUrlBlobStorage)s3Public)
            .GetPublicUrl(new BlobLocation("media", "b.png"))!
            .AbsoluteUri.Should()
            .Be("https://cdn.example.com/minio/b.png");

        provider.GetStorage("s3-private").Should().NotBeAssignableTo<IPublicUrlBlobStorage>();
    }

    [Fact]
    public void public_url_storage_constructor_rejects_invalid_url_and_colliding_containers()
    {
        var invalidUrlOptions = Options.Create(
            new AwsBlobStorageOptions
            {
                PublicContainerBaseUrls = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["assets"] = "http://cdn.example.com",
                },
            }
        );

        var invalidUrlAct = () =>
            new AwsPublicUrlBlobStorage(
                _s3,
                new MimeTypeProvider(),
                TimeProvider.System,
                invalidUrlOptions,
                new AwsBlobNamingNormalizer()
            );

        invalidUrlAct.Should().Throw<ArgumentException>().WithParameterName("configuredUrls");

        var collidingOptions = Options.Create(
            new AwsBlobStorageOptions
            {
                PublicContainerBaseUrls = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["my_assets"] = "https://cdn-a.example.com",
                    ["myassets"] = "https://cdn-b.example.com",
                },
            }
        );

        var collidingAct = () =>
            new AwsPublicUrlBlobStorage(
                _s3,
                new MimeTypeProvider(),
                TimeProvider.System,
                collidingOptions,
                new AwsBlobNamingNormalizer()
            );

        collidingAct.Should().Throw<ArgumentException>().WithParameterName("configuredUrls");
    }

    #endregion
}
