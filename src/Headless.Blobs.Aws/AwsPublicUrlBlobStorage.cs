// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using Amazon.S3;
using FluentValidation;
using Headless.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Blobs.Aws;

/// <summary>
/// <see cref="AwsBlobStorage"/> specialization for stores with at least one mapped container in
/// <see cref="AwsBlobStorageOptions.PublicContainerBaseUrls"/>, exposing <see cref="IPublicUrlBlobStorage"/> honestly
/// only when public base URLs are configured.
/// </summary>
internal sealed class AwsPublicUrlBlobStorage(
    IAmazonS3 s3,
    IMimeTypeProvider mimeTypeProvider,
    TimeProvider timeProvider,
    IOptions<AwsBlobStorageOptions> optionsAccessor,
    IBlobNamingNormalizer normalizer,
    ILogger<AwsBlobStorage>? logger = null
) : AwsBlobStorage(s3, mimeTypeProvider, timeProvider, optionsAccessor, normalizer, logger), IPublicUrlBlobStorage
{
    private readonly FrozenDictionary<string, string> _containerBaseUrls = _BuildBaseUrlMap(
        optionsAccessor.Value.PublicContainerBaseUrls,
        normalizer
    );

    public Uri? GetPublicUrl(BlobLocation location)
    {
        var (bucket, objectKey) = BlobLocationResolver.Resolve(location, Normalizer);

        if (!_containerBaseUrls.TryGetValue(bucket, out var baseUrl))
        {
            return null;
        }

        var encodedKey = _EncodeKeySegments(objectKey);

        return new Uri(baseUrl + encodedKey, UriKind.Absolute);
    }

    private static FrozenDictionary<string, string> _BuildBaseUrlMap(
        Dictionary<string, string> configuredUrls,
        IBlobNamingNormalizer normalizer
    )
    {
        var normalized = new Dictionary<string, string>(configuredUrls.Count, StringComparer.Ordinal);

        foreach (var (container, rawBaseUrl) in configuredUrls)
        {
            var normalizedContainer = BlobLocationResolver.ResolveContainer(container, normalizer);

            if (!PublicContainerBaseUrlValidation.TryNormalizeBaseUrl(rawBaseUrl, out var baseUrl))
            {
                throw new ArgumentException(
                    $"Public base URL '{rawBaseUrl}' for container '{container}' must be an absolute https URL with no query, fragment, or userinfo.",
                    nameof(configuredUrls)
                );
            }

            if (!normalized.TryAdd(normalizedContainer, baseUrl))
            {
                throw new ArgumentException(
                    $"Multiple PublicContainerBaseUrls entries normalize to the same container '{normalizedContainer}'.",
                    nameof(configuredUrls)
                );
            }
        }

        return normalized.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string _EncodeKeySegments(string objectKey)
    {
        if (!objectKey.Contains('/', StringComparison.Ordinal))
        {
            return Uri.EscapeDataString(objectKey);
        }

        var segments = objectKey.Split('/');

        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = Uri.EscapeDataString(segments[i]);
        }

        return string.Join('/', segments);
    }
}

internal static class PublicContainerBaseUrlValidation
{
    public static IRuleBuilderOptions<T, Dictionary<string, string>> MustBeValidPublicContainerBaseUrls<T>(
        this IRuleBuilder<T, Dictionary<string, string>> ruleBuilder,
        IBlobNamingNormalizer normalizer
    )
    {
        return ruleBuilder
            .NotNull()
            .Must(urls => _Validate(urls, normalizer))
            .WithMessage(
                "'{PropertyName}' entries must have unique non-empty container names and absolute https URLs with no query, fragment, or userinfo."
            );
    }

    public static bool TryNormalizeBaseUrl(string? rawBaseUrl, out string normalizedBaseUrl)
    {
        if (
            string.IsNullOrWhiteSpace(rawBaseUrl)
            || !Uri.TryCreate(rawBaseUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo)
        )
        {
            normalizedBaseUrl = string.Empty;
            return false;
        }

        var absolute = uri.AbsoluteUri;
        normalizedBaseUrl = absolute.EndsWith('/') ? absolute : absolute + "/";
        return true;
    }

    private static bool _Validate(Dictionary<string, string>? urls, IBlobNamingNormalizer normalizer)
    {
        if (urls is null)
        {
            return false;
        }

        if (urls.Count == 0)
        {
            return true;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (container, rawBaseUrl) in urls)
        {
            if (string.IsNullOrWhiteSpace(container) || !TryNormalizeBaseUrl(rawBaseUrl, out _))
            {
                return false;
            }

            string normalizedContainer;

            try
            {
                normalizedContainer = BlobLocationResolver.ResolveContainer(container, normalizer);
            }
            catch (ArgumentException)
            {
                return false;
            }

            if (!seen.Add(normalizedContainer))
            {
                return false;
            }
        }

        return true;
    }
}
