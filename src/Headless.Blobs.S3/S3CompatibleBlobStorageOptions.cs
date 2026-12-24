// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Blobs.S3;

/// <summary>
/// Configuration for an S3-compatible endpoint (MinIO, Ceph RGW, Garage, SeaweedFS, and similar) reached through
/// the AWS S3 engine.
/// </summary>
/// <remarks>
/// The registration always uses path-style addressing, sends checksums only when an operation requires them,
/// sends no canned ACL, and uploads a signed, non-chunked body. S3-compatible servers commonly reject the AWS SDK
/// v4 defaults for these, so they are not configurable here; use <c>UseS3</c> with an explicit
/// <c>AWSOptions</c> when an endpoint needs a different combination.
/// </remarks>
[PublicAPI]
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class S3CompatibleBlobStorageOptions
{
    /// <summary>
    /// The canonical configuration section path for S3-compatible blob storage options
    /// (<c>Headless:Blobs:S3Compatible</c>). Default registrations bind this section; named registrations bind
    /// <c>Headless:Blobs:S3Compatible:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Blobs:S3Compatible";

    /// <summary>Absolute endpoint URL, for example <c>https://minio.internal:9000</c>. Required.</summary>
    public string ServiceUrl { get; set; } = string.Empty;

    /// <summary>Access key id. Required.</summary>
    public string AccessKeyId { get; set; } = string.Empty;

    /// <summary>Secret access key. Required.</summary>
    public string SecretAccessKey { get; set; } = string.Empty;

    /// <summary>
    /// Region used to sign requests. Defaults to <c>us-east-1</c>, the region MinIO and most S3-compatible
    /// servers assume when none is configured on the server.
    /// </summary>
    public string AuthenticationRegion { get; set; } = "us-east-1";

    /// <summary>
    /// Allows a plaintext <c>http://</c> <see cref="ServiceUrl"/>. Defaults to <see langword="false"/>, so a
    /// local-development endpoint cannot silently ship credentials and data unencrypted to production.
    /// </summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>Maximum degree of parallelism for bulk operations. Default is 10.</summary>
    public int MaxBulkParallelism { get; set; } = 10;

    /// <summary>
    /// <c>Cache-Control</c> header applied to uploaded objects. Defaults to
    /// <c>must-revalidate, max-age=7776000</c> (90 days). Set to <see langword="null"/> or empty to omit the header.
    /// </summary>
    public string? CacheControl { get; set; } = "must-revalidate, max-age=7776000";

    /// <summary>
    /// Maps container names to absolute HTTPS public base URLs. When non-empty, the resolved
    /// <see cref="IBlobStorage"/> also implements <see cref="IPublicUrlBlobStorage"/>; unmapped containers return
    /// <see langword="null"/> from <see cref="IPublicUrlBlobStorage.GetPublicUrl"/>.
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

internal sealed class S3CompatibleBlobStorageOptionsValidator : AbstractValidator<S3CompatibleBlobStorageOptions>
{
    public S3CompatibleBlobStorageOptionsValidator()
    {
        RuleFor(x => x.ServiceUrl)
            .NotEmpty()
            .Must(url => _TryGetScheme(url) is not null)
            .WithMessage("'{PropertyName}' must be an absolute http or https URL.");

        RuleFor(x => x.ServiceUrl)
            .Must(url => !string.Equals(_TryGetScheme(url), Uri.UriSchemeHttp, StringComparison.Ordinal))
            .When(x => !x.AllowInsecureHttp)
            .WithMessage(
                "'{PropertyName}' uses plaintext http. Set AllowInsecureHttp to true to allow it (local development only)."
            );

        RuleFor(x => x.AccessKeyId).NotEmpty();
        RuleFor(x => x.SecretAccessKey).NotEmpty();
        RuleFor(x => x.AuthenticationRegion).NotEmpty();
        RuleFor(x => x.MaxBulkParallelism).GreaterThan(0);
        RuleFor(x => x.PublicContainerBaseUrls).MustBeValidPublicContainerBaseUrls(new S3BlobNamingNormalizer());
        RuleFor(x => x.HealthCheckContainerName).MustBeValidOptionalContainerName(new S3BlobNamingNormalizer());
    }

    private static string? _TryGetScheme(string? url)
    {
        return
            Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (
                string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            )
            ? uri.Scheme
            : null;
    }
}
