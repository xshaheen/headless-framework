// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Cross-provider conformance suite for <see cref="IPublicUrlBlobStorage"/>. Providers that support mapping containers
/// to public base URLs (AWS S3, S3-compatible endpoints, Cloudflare R2) subclass this harness to verify honest
/// capability advertisement, container normalization, base-URL path preservation, per-segment percent-encoding, and
/// <see langword="null"/> returns for unmapped containers.
/// </summary>
public abstract class PublicUrlBlobStorageConformanceTests : TestBase
{
    /// <summary>Creates a fresh store with no public container base URLs configured.</summary>
    protected abstract IBlobStorage CreateStorageWithoutPublicUrls();

    /// <summary>Creates a fresh store configured with the supplied container-to-base-URL mappings.</summary>
    protected abstract IBlobStorage CreateStorageWithPublicUrls(IReadOnlyDictionary<string, string> containerBaseUrls);

    [Fact]
    public virtual async Task storage_without_public_base_urls_does_not_advertise_public_url_capability()
    {
        await using var storage = CreateStorageWithoutPublicUrls();

        storage.Should().NotBeAssignableTo<IPublicUrlBlobStorage>();
    }

    [Fact]
    public virtual async Task storage_with_public_base_urls_resolves_mapped_container_and_percent_encodes_segments()
    {
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["assets"] = "https://cdn.example.com/media",
        };

        await using var storage = CreateStorageWithPublicUrls(mappings);

        storage.Should().BeAssignableTo<IPublicUrlBlobStorage>();

        var publicStorage = (IPublicUrlBlobStorage)storage;
        var url = publicStorage.GetPublicUrl(new BlobLocation("assets", "acme", "hero image#1.png"));

        url.Should().NotBeNull();
        url!.AbsoluteUri.Should().Be("https://cdn.example.com/media/acme/hero%20image%231.png");
    }

    [Fact]
    public virtual async Task get_public_url_preserves_trailing_slash_and_encodes_query_percent_and_unicode()
    {
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["public-files"] = "https://cdn.example.com/",
        };

        await using var storage = CreateStorageWithPublicUrls(mappings);
        var publicStorage = (IPublicUrlBlobStorage)storage;

        var url = publicStorage.GetPublicUrl(new BlobLocation("public-files", "100% done?v=1", "تقرير.pdf"));

        url.Should().NotBeNull();
        url!
            .AbsoluteUri.Should()
            .Be("https://cdn.example.com/100%25%20done%3Fv%3D1/%D8%AA%D9%82%D8%B1%D9%8A%D8%B1.pdf");
    }

    [Fact]
    public virtual async Task get_public_url_normalizes_container_name_before_lookup()
    {
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ASSETS"] = "https://cdn.example.com/assets",
        };

        await using var storage = CreateStorageWithPublicUrls(mappings);
        var publicStorage = (IPublicUrlBlobStorage)storage;

        var url = publicStorage.GetPublicUrl(new BlobLocation("assets", "logo.svg"));

        url.Should().NotBeNull();
        url!.AbsoluteUri.Should().Be("https://cdn.example.com/assets/logo.svg");
    }

    [Fact]
    public virtual async Task get_public_url_returns_null_for_unmapped_container()
    {
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["assets"] = "https://cdn.example.com/assets",
        };

        await using var storage = CreateStorageWithPublicUrls(mappings);
        var publicStorage = (IPublicUrlBlobStorage)storage;

        publicStorage.GetPublicUrl(new BlobLocation("private", "secret.pdf")).Should().BeNull();
    }
}
