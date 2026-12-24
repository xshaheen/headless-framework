// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Collections.Frozen;
using Amazon.S3;
using Headless.Checks;
using Headless.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Blobs.S3;

/// <summary>
/// <see cref="S3BlobStorage"/> specialization for stores with at least one mapped container in
/// <see cref="S3BlobStorageOptions.PublicContainerBaseUrls"/>, exposing <see cref="IPublicUrlBlobStorage"/> honestly
/// only when public base URLs are configured.
/// </summary>
internal sealed class S3PublicUrlBlobStorage(
    IAmazonS3 s3,
    IMimeTypeProvider mimeTypeProvider,
    TimeProvider timeProvider,
    IOptions<S3BlobStorageOptions> optionsAccessor,
    IBlobNamingNormalizer normalizer,
    ILogger<S3BlobStorage>? logger = null
) : S3BlobStorage(s3, mimeTypeProvider, timeProvider, optionsAccessor, normalizer, logger), IPublicUrlBlobStorage
{
    private static readonly SearchValues<char> _UnreservedOrSlash = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.~/"
    );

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

            Argument.IsTrue(
                PublicContainerBaseUrlValidation.TryNormalizeBaseUrl(rawBaseUrl, out var baseUrl),
                $"Public base URL '{rawBaseUrl}' for container '{container}' must be an absolute https URL with no query, fragment, or userinfo.",
                nameof(configuredUrls)
            );

            Argument.IsTrue(
                normalized.TryAdd(normalizedContainer, baseUrl),
                $"Multiple PublicContainerBaseUrls entries normalize to the same container '{normalizedContainer}'.",
                nameof(configuredUrls)
            );
        }

        return normalized.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string _EncodeKeySegments(string objectKey)
    {
        if (objectKey.AsSpan().IndexOfAnyExcept(_UnreservedOrSlash) < 0)
        {
            return objectKey;
        }

        if (!objectKey.Contains('/', StringComparison.Ordinal))
        {
            return Uri.EscapeDataString(objectKey);
        }

        var sb = new StringBuilder(objectKey.Length + 16);
        var start = 0;

        while (true)
        {
            var slash = objectKey.IndexOf('/', start, StringComparison.Ordinal);

            if (slash < 0)
            {
                sb.Append(Uri.EscapeDataString(objectKey[start..]));
                break;
            }

            sb.Append(Uri.EscapeDataString(objectKey[start..slash])).Append('/');
            start = slash + 1;
        }

        return sb.ToString();
    }
}
