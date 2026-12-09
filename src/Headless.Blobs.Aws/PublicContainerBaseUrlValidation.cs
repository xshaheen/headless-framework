// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Blobs.Aws;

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

        normalizedBaseUrl = uri.AbsoluteUri.EnsureEndsWith('/');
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
