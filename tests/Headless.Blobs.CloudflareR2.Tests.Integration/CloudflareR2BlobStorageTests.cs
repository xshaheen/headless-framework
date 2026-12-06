// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Blobs;
using Headless.Blobs.Aws;
using Headless.Blobs.CloudflareR2;
using Headless.IO;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// Cross-provider conformance run against a real Cloudflare R2 account. There is no R2 emulator, so this suite is
/// credentials-gated: when the R2_* environment variables are absent (local runs, forks), every scenario that touches
/// the storage skips instead of failing. The configured token must allow bucket creation for the full suite to run.
/// </summary>
/// <remarks>
/// R2 deliberately exposes no <see cref="IBlobContainerManager"/> capability (its object-scoped tokens cannot manage
/// buckets), so <see cref="BlobStorageTestsBase.SupportsContainerManagement"/> is <see langword="false"/> and
/// <see cref="BlobStorageTestsBase.GetContainerManager"/> returns <see langword="null"/>. Conformance buckets are
/// provisioned out of band by this leaf (raw <c>PutBucket</c>), mirroring how R2 buckets are created in production.
/// </remarks>
public sealed class CloudflareR2BlobStorageTests : BlobStorageTestsBase
{
    // R2 has no bucket-lifecycle capability; the data plane never auto-creates a bucket and no manager is registered.
    protected override bool SupportsContainerManagement => false;

    // Mixed-case container that the R2 normalizer lowercases onto ContainerName's backing bucket ("storage").
    protected override string NormalizationSensitiveContainer => "STORAGE";

    protected override IBlobStorage GetStorage()
    {
        var (accountId, accessKey, secretKey) = _RequireR2Credentials();

#pragma warning disable CA2000 // Disposed by AwsBlobStorage on its own DisposeAsync.
        var client = _CreateR2Client(accountId, accessKey, secretKey);
#pragma warning restore CA2000

        return _CreateR2Storage(client);
    }

    #region Provider-specific scenarios

    [Fact]
    public async Task presigned_download_url_targets_the_r2_endpoint()
    {
        // Presigning is a local SigV4 operation needing no real credentials or network, so this always runs (even
        // without R2 creds) and keeps the module from reporting zero tests.
        var config = new AmazonS3Config
        {
            ServiceURL = "https://testacc.r2.cloudflarestorage.com",
            ForcePathStyle = true,
            AuthenticationRegion = "auto",
        };

#pragma warning disable CA2000 // Disposed via the storage.
        var client = new AmazonS3Client(new BasicAWSCredentials("ak", "sk"), config);
#pragma warning restore CA2000

        await using var storage = new AwsBlobStorage(
            client,
            new MimeTypeProvider(),
            TimeProvider.System,
            Options.Create(new AwsBlobStorageOptions()),
            new R2BlobNamingNormalizer()
        );

        var url = await storage.GetPresignedDownloadUrlAsync(
            new BlobLocation("bucket", "file.txt"),
            TimeSpan.FromMinutes(5),
            cancellationToken: AbortToken
        );

        url.Host.Should().Be("testacc.r2.cloudflarestorage.com");
        url.AbsolutePath.Should().Contain("bucket");
    }

    [Fact]
    public async Task can_round_trip_via_presigned_download_url()
    {
        var (accountId, accessKey, secretKey) = _RequireR2Credentials();

#pragma warning disable CA2000 // Disposed by the storage.
        var client = _CreateR2Client(accountId, accessKey, secretKey);
#pragma warning restore CA2000
        await using var storage = _CreateR2Storage(client);
        var presigned = (IPresignedUrlBlobStorage)storage;

        var container = $"presign-{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "file.txt");
        var content = "presigned-content"u8.ToArray();

        await _EnsureBucketAsync(client, container, AbortToken);

        await using (var stream = new MemoryStream(content))
        {
            await storage.UploadAsync(location, stream, cancellationToken: AbortToken);
        }

        var url = await presigned.GetPresignedDownloadUrlAsync(
            location,
            TimeSpan.FromMinutes(5),
            cancellationToken: AbortToken
        );

        using var http = new HttpClient();
        var downloaded = await http.GetByteArrayAsync(url, AbortToken);

        downloaded.Should().Equal(content);
    }

    [Fact]
    public async Task presigned_download_url_sends_the_signed_file_name_and_content_type()
    {
        var (accountId, accessKey, secretKey) = _RequireR2Credentials();

#pragma warning disable CA2000 // Disposed by the storage.
        var client = _CreateR2Client(accountId, accessKey, secretKey);
#pragma warning restore CA2000
        await using var storage = _CreateR2Storage(client);
        var presigned = (IPresignedUrlBlobStorage)storage;
        const string fileName = "تقرير مارس.pdf";

        var container = $"presign-{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "report.bin");
        var content = "presigned-content"u8.ToArray();

        await _EnsureBucketAsync(client, container, AbortToken);

        await using (var stream = new MemoryStream(content))
        {
            await storage.UploadAsync(location, stream, "application/octet-stream", cancellationToken: AbortToken);
        }

        var url = await presigned.GetPresignedDownloadUrlAsync(
            location,
            TimeSpan.FromMinutes(5),
            new PresignedDownloadOptions { FileName = fileName, ContentType = "application/pdf" },
            AbortToken
        );

        using var http = new HttpClient();
        using var response = await http.GetAsync(url, AbortToken);

        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.Should().Be(fileName);
        (await response.Content.ReadAsByteArrayAsync(AbortToken)).Should().Equal(content);
    }

    [Fact]
    public async Task can_round_trip_via_presigned_upload_url()
    {
        var (accountId, accessKey, secretKey) = _RequireR2Credentials();

#pragma warning disable CA2000 // Disposed by the storage.
        var client = _CreateR2Client(accountId, accessKey, secretKey);
#pragma warning restore CA2000
        await using var storage = _CreateR2Storage(client);
        var presigned = (IPresignedUrlBlobStorage)storage;

        var container = $"presign-{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "file.txt");
        var content = "presigned-upload"u8.ToArray();

        // The presigned PUT goes straight to R2 and does not create the bucket; provision it first (the conformance
        // token must allow bucket creation).
        await _EnsureBucketAsync(client, container, AbortToken);

        var uploadUrl = await presigned.GetPresignedUploadUrlAsync(
            location,
            TimeSpan.FromMinutes(5),
            cancellationToken: AbortToken
        );

        using (var http = new HttpClient())
        using (var body = new ByteArrayContent(content))
        {
            var response = await http.PutAsync(uploadUrl, body, AbortToken);
            response.EnsureSuccessStatusCode();
        }

        await using var readBack = await storage.OpenReadStreamAsync(location, AbortToken);
        readBack.Should().NotBeNull();

        await using var buffer = new MemoryStream();
        await readBack!.Stream.CopyToAsync(buffer, AbortToken);
        buffer.ToArray().Should().Equal(content);
    }

    [Fact]
    public async Task presigned_download_url_is_denied_after_expiry()
    {
        var (accountId, accessKey, secretKey) = _RequireR2Credentials();

#pragma warning disable CA2000 // Disposed by the storage.
        var client = _CreateR2Client(accountId, accessKey, secretKey);
#pragma warning restore CA2000
        await using var storage = _CreateR2Storage(client);
        var presigned = (IPresignedUrlBlobStorage)storage;

        var container = $"presign-{Guid.NewGuid():N}";
        var location = new BlobLocation(container, "file.txt");

        await _EnsureBucketAsync(client, container, AbortToken);

        await using (var stream = new MemoryStream("expiring"u8.ToArray()))
        {
            await storage.UploadAsync(location, stream, cancellationToken: AbortToken);
        }

        var url = await presigned.GetPresignedDownloadUrlAsync(
            location,
            TimeSpan.FromSeconds(2),
            cancellationToken: AbortToken
        );

        // R2 checks expiry on its own clock against a signing time taken from this runner's clock, so a runner that
        // is a few seconds ahead sees the URL live past its nominal expiry. Poll until it is denied, within a bound
        // far above any sane skew and far below "never expires".
        using var http = new HttpClient();
        var started = TimeProvider.System.GetTimestamp();
        bool denied;

        do
        {
            await Task.Delay(TimeSpan.FromSeconds(1), AbortToken);
            using var response = await http.GetAsync(url, AbortToken);
            denied = !response.IsSuccessStatusCode;
        } while (!denied && TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(30));

        denied.Should().BeTrue("a presigned URL must stop working shortly after it expires");
    }

    #endregion

    #region Token paging

    [Fact]
    public override Task token_paging_returns_every_key_once_in_ordinal_order_when_uploads_are_unsorted()
    {
        return base.token_paging_returns_every_key_once_in_ordinal_order_when_uploads_are_unsorted();
    }

    #endregion

    #region Bulk operations

    [Fact]
    public override Task bulk_delete_reports_per_entry_results()
    {
        return base.bulk_delete_reports_per_entry_results();
    }

    [Fact]
    public override Task bulk_delete_reports_each_blob_by_identity()
    {
        return base.bulk_delete_reports_each_blob_by_identity();
    }

    #endregion

    #region Helpers

    private static (string accountId, string accessKey, string secretKey) _RequireR2Credentials()
    {
        var accountId = Environment.GetEnvironmentVariable("R2_ACCOUNT_ID");
        var accessKey = Environment.GetEnvironmentVariable("R2_ACCESS_KEY_ID");
        var secretKey = Environment.GetEnvironmentVariable("R2_SECRET_ACCESS_KEY");

        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(accountId)
                || string.IsNullOrWhiteSpace(accessKey)
                || string.IsNullOrWhiteSpace(secretKey),
            "R2 credentials are not configured (R2_ACCOUNT_ID, R2_ACCESS_KEY_ID, R2_SECRET_ACCESS_KEY)."
        );

        return (accountId!, accessKey!, secretKey!);
    }

    // Build the client through the same factory the production setup uses, so the conformance suite can never drift
    // from the real R2 client configuration.
    private static IAmazonS3 _CreateR2Client(string accountId, string accessKey, string secretKey)
    {
        return R2ClientFactory.Create(
            new R2BlobStorageOptions
            {
                AccountId = accountId,
                AccessKeyId = accessKey,
                SecretAccessKey = secretKey,
            }
        );
    }

    private static AwsBlobStorage _CreateR2Storage(IAmazonS3 client)
    {
        return new(
            client,
            new MimeTypeProvider(),
            TimeProvider.System,
            // R2-forced behavior: no ACLs, no chunked encoding, payload signing disabled.
            Options.Create(
                new AwsBlobStorageOptions
                {
                    CannedAcl = null,
                    UseChunkEncoding = false,
                    DisablePayloadSigning = true,
                }
            ),
            new R2BlobNamingNormalizer()
        )
        {
            SupportsSourcePreconditions = false,
        };
    }

    // R2 exposes no IBlobContainerManager; conformance buckets are provisioned out of band by the leaf. The bucket
    // name must match the resolver's normalization so a later upload/presign targets the same bucket.
    private static async Task _EnsureBucketAsync(
        IAmazonS3 client,
        string container,
        CancellationToken cancellationToken
    )
    {
        var bucket = new R2BlobNamingNormalizer().NormalizeContainerName(container);

        try
        {
            await client.PutBucketAsync(new PutBucketRequest { BucketName = bucket }, cancellationToken);
        }
        catch (AmazonS3Exception e)
            when (string.Equals(e.ErrorCode, "BucketAlreadyOwnedByYou", StringComparison.Ordinal))
        {
            // Already provisioned.
        }
    }

    #endregion
}
