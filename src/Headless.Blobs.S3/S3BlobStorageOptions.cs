// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Blobs.S3;

/// <summary>Configuration for the AWS S3 blob storage provider.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath, AllowNamedSections = true, ExclusionPaths = [nameof(CannedAcl)])]
public sealed class S3BlobStorageOptions
{
    /// <summary>
    /// The canonical configuration section path for AWS S3 blob storage options (<c>Headless:Blobs:S3</c>).
    /// Default registrations bind this section; named registrations bind <c>Headless:Blobs:S3:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Blobs:S3";

    /// <summary>
    /// When <see langword="true"/> (the default), uploads use chunked Transfer-Encoding, which allows streaming
    /// without a known <c>Content-Length</c>. Set to <see langword="false"/> when the S3-compatible endpoint
    /// rejects chunked encoding (for example Cloudflare R2).
    /// </summary>
    public bool UseChunkEncoding { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/>, AWS Signature Version 4 payload signing is disabled for uploads. Required for
    /// endpoints that reject signed payloads (for example Cloudflare R2). Default is <see langword="false"/>.
    /// </summary>
    public bool DisablePayloadSigning { get; set; }

    /// <summary>
    /// Canned ACL applied to every uploaded object. Defaults to <see cref="S3CannedACL.Private"/>. Set to
    /// <see langword="null"/> for backends without ACL support (for example Cloudflare R2).
    /// </summary>
    /// <remarks>
    /// This is a deliberate full-fidelity pass-through of the AWS SDK type <see cref="S3CannedACL"/>: the whole
    /// canned-ACL vocabulary is exposed verbatim so no S3 option is lost behind a lossy Headless wrapper. It
    /// intentionally couples this option to <c>AWSSDK.S3</c>.
    /// </remarks>
    public S3CannedACL? CannedAcl { get; set; } = S3CannedACL.Private;

    /// <summary>Maximum degree of parallelism for bulk operations. Default is 10.</summary>
    public int MaxBulkParallelism { get; set; } = 10;

    /// <summary>
    /// <c>Cache-Control</c> header applied to uploaded objects. Defaults to
    /// <c>must-revalidate, max-age=7776000</c> (90 days). Set to <see langword="null"/> or empty to omit the header
    /// so an edge CDN or origin cache rule governs caching instead.
    /// </summary>
    public string? CacheControl { get; set; } = "must-revalidate, max-age=7776000";

    /// <summary>
    /// Maps container names to absolute HTTPS public base URLs (for example a CloudFront or custom-domain origin).
    /// When non-empty, the resolved <see cref="IBlobStorage"/> also implements <see cref="IPublicUrlBlobStorage"/>;
    /// unmapped containers return <see langword="null"/> from <see cref="IPublicUrlBlobStorage.GetPublicUrl"/>.
    /// </summary>
    public Dictionary<string, string> PublicContainerBaseUrls { get; set; } = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// A bucket the readiness check lists one key of (<c>ListObjectsV2</c>, needs <c>s3:ListBucket</c> on it), instead
    /// of listing the account's buckets (<c>ListBuckets</c>, needs <c>s3:ListAllMyBuckets</c>). Set it when the
    /// credentials are scoped to one bucket, or to prove that bucket exists. Default: <see langword="null"/>, list one
    /// page of buckets.
    /// </summary>
    public string? HealthCheckContainerName { get; set; }
}

internal sealed class S3BlobStorageOptionsValidator : AbstractValidator<S3BlobStorageOptions>
{
    public S3BlobStorageOptionsValidator()
    {
        RuleFor(x => x.MaxBulkParallelism).GreaterThan(0);
        RuleFor(x => x.PublicContainerBaseUrls).MustBeValidPublicContainerBaseUrls(new S3BlobNamingNormalizer());
        RuleFor(x => x.HealthCheckContainerName).MustBeValidOptionalContainerName(new S3BlobNamingNormalizer());
    }
}
