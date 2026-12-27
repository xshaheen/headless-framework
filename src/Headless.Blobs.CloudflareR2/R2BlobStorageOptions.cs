// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Blobs.S3;
using Headless.ConfigurationSchema;

namespace Headless.Blobs.CloudflareR2;

/// <summary>
/// Configuration for the Cloudflare R2 blob storage provider.
/// </summary>
/// <remarks>
/// R2 is accessed via the S3-compatible API using <see cref="AccountId"/>, <see cref="AccessKeyId"/>, and
/// <see cref="SecretAccessKey"/>. The S3 endpoint is derived from <see cref="Jurisdiction"/> unless
/// <see cref="EndpointUrl"/> is explicitly set. Uploads omit ACLs and chunked encoding. Only a loopback
/// HTTP endpoint uses signed payloads, as required by the AWS SDK.
/// </remarks>
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class R2BlobStorageOptions
{
    /// <summary>
    /// The canonical configuration section path for Cloudflare R2 blob storage options
    /// (<c>Headless:Blobs:CloudflareR2</c>). Default registrations bind this section; named registrations bind
    /// <c>Headless:Blobs:CloudflareR2:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Blobs:CloudflareR2";

    /// <summary>Cloudflare account id used to build the R2 S3 endpoint. Required.</summary>
    public string AccountId { get; set; } = string.Empty;

    /// <summary>R2 access key id. Required.</summary>
    public string AccessKeyId { get; set; } = string.Empty;

    /// <summary>R2 secret access key. Required.</summary>
    public string SecretAccessKey { get; set; } = string.Empty;

    /// <summary>
    /// Jurisdiction selecting the R2 endpoint when <see cref="EndpointUrl"/> is not set.
    /// Defaults to <see cref="R2Jurisdiction.Default"/> (the global endpoint).
    /// </summary>
    public R2Jurisdiction Jurisdiction { get; set; } = R2Jurisdiction.Default;

    /// <summary>
    /// Optional explicit endpoint override. When set, it takes precedence over <see cref="Jurisdiction"/>.
    /// A <c>{0}</c> placeholder is replaced with <see cref="AccountId"/>. Use HTTPS, or HTTP on loopback
    /// for a local S3-compatible server with development credentials.
    /// </summary>
    public string? EndpointUrl { get; set; }

    /// <summary>
    /// Optional bucket name probed by the readiness health check (<c>blobs-cloudflare-r2</c> for the default store,
    /// <c>blobs-cloudflare-r2-{name}</c> for named stores) via <c>ListObjectsV2</c> with <c>MaxKeys = 1</c>.
    /// Defaults to <see langword="null"/> (no health check registered).
    /// </summary>
    public string? HealthCheckContainerName { get; set; }

    /// <summary>
    /// <c>Cache-Control</c> header applied to uploaded objects. Defaults to
    /// <c>must-revalidate, max-age=7776000</c> (90 days). Set to <see langword="null"/> or empty to omit the header
    /// so Cloudflare Cache Rules govern edge caching instead.
    /// </summary>
    public string? CacheControl { get; set; } = "must-revalidate, max-age=7776000";

    /// <summary>
    /// Maps R2 bucket names to absolute HTTPS public base URLs (for example a Cloudflare R2 custom domain).
    /// When non-empty, the resolved <see cref="IBlobStorage"/> also implements <see cref="IPublicUrlBlobStorage"/>;
    /// unmapped buckets return <see langword="null"/> from <see cref="IPublicUrlBlobStorage.GetPublicUrl"/>.
    /// </summary>
    public Dictionary<string, string> PublicContainerBaseUrls { get; set; } = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Resolves the S3 endpoint URL for this configuration. Returns <see cref="EndpointUrl"/> (with
    /// <see cref="AccountId"/> substituted for <c>{0}</c>) when set; otherwise derives the URL from
    /// <see cref="AccountId"/> and <see cref="Jurisdiction"/>.
    /// </summary>
    /// <returns>The fully qualified endpoint URL for S3 API calls.</returns>
    public string GetEffectiveEndpointUrl()
    {
        if (!string.IsNullOrWhiteSpace(EndpointUrl))
        {
            // Plain token replacement, not string.Format: a custom URL may contain literal braces that are not
            // a format placeholder, which would otherwise throw FormatException at client construction.
            return EndpointUrl.Replace("{0}", AccountId, StringComparison.Ordinal);
        }

        var infix = Jurisdiction switch
        {
            R2Jurisdiction.EuropeanUnion => ".eu",
            R2Jurisdiction.FedRamp => ".fedramp",
            _ => string.Empty,
        };

        return $"https://{AccountId}{infix}.r2.cloudflarestorage.com";
    }
}

/// <summary>Cloudflare R2 jurisdiction, selecting the geographic S3 endpoint.</summary>
public enum R2Jurisdiction
{
    /// <summary>Global endpoint: <c>https://{account}.r2.cloudflarestorage.com</c>.</summary>
    Default = 0,

    /// <summary>European Union endpoint: <c>https://{account}.eu.r2.cloudflarestorage.com</c>.</summary>
    EuropeanUnion = 1,

    /// <summary>FedRAMP endpoint: <c>https://{account}.fedramp.r2.cloudflarestorage.com</c>.</summary>
    FedRamp = 2,
}

internal sealed class R2BlobStorageOptionsValidator : AbstractValidator<R2BlobStorageOptions>
{
    private static readonly R2BlobNamingNormalizer _Normalizer = new();

    public R2BlobStorageOptionsValidator()
    {
        RuleFor(x => x.AccountId).NotEmpty();
        RuleFor(x => x.AccessKeyId).NotEmpty();
        RuleFor(x => x.SecretAccessKey).NotEmpty();
        RuleFor(x => x.Jurisdiction).IsInEnum();
        RuleFor(x => x.GetEffectiveEndpointUrl())
            .HttpsOrLoopbackHttpUrl()
            .OverridePropertyName(nameof(R2BlobStorageOptions.EndpointUrl));
        RuleFor(x => x.HealthCheckContainerName).MustBeValidOptionalContainerName(_Normalizer);
        RuleFor(x => x.PublicContainerBaseUrls).MustBeValidPublicContainerBaseUrls(_Normalizer);
    }
}
