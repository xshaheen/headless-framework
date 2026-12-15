// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Tus;

/// <summary>
/// Configuration for the Cloudflare R2 TUS upload store registered via <c>UseCloudflareR2</c>.
/// </summary>
/// <remarks>
/// Cloudflare R2 is accessed via the S3-compatible API using <see cref="AccountId"/>, <see cref="AccessKeyId"/>,
/// and <see cref="SecretAccessKey"/>. The endpoint is derived from <see cref="Jurisdiction"/> unless
/// <see cref="EndpointUrl"/> is explicitly set. <c>UseCloudflareR2</c> constructs an internal R2-tuned
/// <c>IAmazonS3</c> client (without registering an ambient <c>IAmazonS3</c> in DI) and forces
/// <see cref="TusS3Provider.R2"/>.
/// </remarks>
[PublicAPI]
public sealed class TusCloudflareR2StoreOptions
{
    /// <summary>Cloudflare account id used to build the R2 S3 endpoint. Required.</summary>
    public string AccountId { get; set; } = "";

    /// <summary>R2 access key id. Required.</summary>
    public string AccessKeyId { get; set; } = "";

    /// <summary>R2 secret access key. Required.</summary>
    public string SecretAccessKey { get; set; } = "";

    /// <summary>
    /// Jurisdiction selecting the R2 endpoint when <see cref="EndpointUrl"/> is not set.
    /// Defaults to <see cref="TusCloudflareR2Jurisdiction.Default"/> (the global endpoint).
    /// </summary>
    public TusCloudflareR2Jurisdiction Jurisdiction { get; set; } = TusCloudflareR2Jurisdiction.Default;

    /// <summary>
    /// Optional explicit endpoint override. When set, it takes precedence over <see cref="Jurisdiction"/>.
    /// A <c>{0}</c> placeholder is replaced with <see cref="AccountId"/>. Requires HTTPS except on loopback.
    /// </summary>
    public string? EndpointUrl { get; set; }

    /// <inheritdoc cref="TusS3StoreOptions.Bucket"/>
    public string Bucket { get; set; } = "";

    /// <inheritdoc cref="TusS3StoreOptions.Prefix"/>
    public string Prefix { get; set; } = "uploads/";

    /// <inheritdoc cref="TusS3StoreOptions.PartSize"/>
    public int PartSize { get; set; } = 8 * 1024 * 1024;

    /// <inheritdoc cref="TusS3StoreOptions.MaxPartSize"/>
    public int MaxPartSize { get; set; } = 64 * 1024 * 1024;

    /// <inheritdoc cref="TusS3StoreOptions.MaxConcurrentPartUploads"/>
    public int MaxConcurrentPartUploads { get; set; } = 2;

    /// <inheritdoc cref="TusS3StoreOptions.PartClaimWindow"/>
    public int PartClaimWindow { get; set; } = 64;

    /// <inheritdoc cref="TusS3StoreOptions.MaxTailSegments"/>
    public int MaxTailSegments { get; set; } = 16;

    /// <inheritdoc cref="TusS3StoreOptions.PersistTimeout"/>
    public TimeSpan PersistTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <inheritdoc cref="TusS3StoreOptions.MultipartUploadLifetime"/>
    public TimeSpan? MultipartUploadLifetime { get; set; }

    /// <summary>
    /// Resolves the S3 endpoint URL for this configuration. Returns <see cref="EndpointUrl"/> (with
    /// <see cref="AccountId"/> substituted for <c>{0}</c>) when set; otherwise derives the URL from
    /// <see cref="AccountId"/> and <see cref="Jurisdiction"/>.
    /// </summary>
    /// <returns>The fully qualified endpoint URL to use for S3 API calls against R2.</returns>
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
            TusCloudflareR2Jurisdiction.EuropeanUnion => ".eu",
            TusCloudflareR2Jurisdiction.FedRamp => ".fedramp",
            _ => string.Empty,
        };

        return $"https://{AccountId}{infix}.r2.cloudflarestorage.com";
    }

    internal void CopyTo(TusS3StoreOptions target)
    {
        target.Bucket = Bucket;
        target.Prefix = Prefix;
        target.Provider = TusS3Provider.R2;
        target.PartSize = PartSize;
        target.MaxPartSize = MaxPartSize;
        target.MaxConcurrentPartUploads = MaxConcurrentPartUploads;
        target.PartClaimWindow = PartClaimWindow;
        target.MaxTailSegments = MaxTailSegments;
        target.PersistTimeout = PersistTimeout;
        target.MultipartUploadLifetime = MultipartUploadLifetime;
    }
}

/// <summary>Cloudflare R2 jurisdiction, selecting the geographic S3 endpoint for TUS uploads.</summary>
[PublicAPI]
public enum TusCloudflareR2Jurisdiction
{
    /// <summary>Global endpoint: <c>https://{account}.r2.cloudflarestorage.com</c>.</summary>
    Default = 0,

    /// <summary>European Union endpoint: <c>https://{account}.eu.r2.cloudflarestorage.com</c>.</summary>
    EuropeanUnion = 1,

    /// <summary>FedRAMP endpoint: <c>https://{account}.fedramp.r2.cloudflarestorage.com</c>.</summary>
    FedRamp = 2,
}

internal sealed class TusCloudflareR2StoreOptionsValidator : AbstractValidator<TusCloudflareR2StoreOptions>
{
    public TusCloudflareR2StoreOptionsValidator()
    {
        RuleFor(x => x.AccountId).NotEmpty();
        RuleFor(x => x.AccountId)
            .Must(_IsValidAccountId)
            .WithMessage("AccountId must be a valid Cloudflare account identifier (letters, digits, and hyphens only).")
            .When(static x => !string.IsNullOrWhiteSpace(x.AccountId));
        RuleFor(x => x.AccessKeyId).NotEmpty();
        RuleFor(x => x.SecretAccessKey).NotEmpty();
        RuleFor(x => x.Jurisdiction).IsInEnum();
        RuleFor(x => x.EndpointUrl)
            .Must(static (options, _) => _IsValidEndpointUrl(options.GetEffectiveEndpointUrl()))
            .WithMessage("EndpointUrl must resolve to an absolute HTTPS or loopback HTTP URL.")
            .When(static x =>
                !string.IsNullOrWhiteSpace(x.EndpointUrl)
                && (
                    !x.EndpointUrl.Contains("{0}", StringComparison.Ordinal)
                    || (!string.IsNullOrWhiteSpace(x.AccountId) && _IsValidAccountId(x.AccountId))
                )
            );

        RuleFor(x => x.Bucket).NotEmpty();
        RuleFor(x => x.Prefix).NotEmpty();

        RuleFor(x => x.PartSize)
            .GreaterThanOrEqualTo(TusS3StoreOptions.MinPartSize)
            .WithMessage("PartSize must be at least 5 MiB, the provider's minimum part size");

        RuleFor(x => x.MaxPartSize)
            .GreaterThanOrEqualTo(x => x.PartSize)
            .WithMessage("MaxPartSize must not be below PartSize")
            .LessThanOrEqualTo(TusS3StoreOptions.MaxPartSizeLimit)
            .WithMessage("MaxPartSize must not exceed 1 GiB, because each part is buffered in one array");

        RuleFor(x => x.MaxConcurrentPartUploads).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PartClaimWindow)
            .GreaterThanOrEqualTo(1)
            .LessThanOrEqualTo(TusS3StoreOptions.MaxPartClaimWindow)
            .WithMessage(
                "PartClaimWindow must be between 1 and 250, because four windows are reserved from 10,000 parts"
            );
        RuleFor(x => x.MaxTailSegments).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PersistTimeout).GreaterThan(TimeSpan.Zero);

        RuleFor(x => x.MultipartUploadLifetime)
            .GreaterThan(TimeSpan.Zero)
            .When(x => x.MultipartUploadLifetime.HasValue);
    }

    private static bool _IsValidAccountId(string accountId)
    {
        if (accountId.Length is 0 or > 63)
        {
            return false;
        }

        if (!char.IsAsciiLetterOrDigit(accountId[0]) || !char.IsAsciiLetterOrDigit(accountId[^1]))
        {
            return false;
        }

        foreach (var ch in accountId)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool _IsValidEndpointUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                || TusS3RequestPresets.IsLoopbackHttp(uri)
            )
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment);
    }
}
