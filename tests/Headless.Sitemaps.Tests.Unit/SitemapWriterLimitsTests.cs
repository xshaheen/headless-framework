// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sitemaps;

namespace Tests;

// SitemapUrls.WriteToAsync writes one file, so it refuses input past the sitemaps.org limits (50,000 <url>
// elements, 52,428,800 bytes uncompressed) instead of writing a file crawlers reject. A shard from WriteAsync is
// already cut to the limits and always writes. The limits are literals here, so these tests state the protocol
// rather than echo the package's own constants.
public sealed class SitemapWriterLimitsTests : SitemapTestBase
{
    private const int _ProtocolMaxUrls = 50_000;

    // About 1,150 characters, each "&" written as the five bytes "&amp;": 49,000 of them pass 50 MB.
    private static readonly Uri _LongUri = new(
        "https://example.com/catalog/item?" + string.Join('&', Enumerable.Range(0, 230).Select(i => $"k{i % 10}=v"))
    );

    [Fact]
    public async Task should_refuse_more_than_50000_urls_without_writing()
    {
        var urls = _CreateUrls(_ProtocolMaxUrls + 1);
        await using var output = new MemoryStream();

        var act = async () => await urls.WriteToAsync(output, AbortToken);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("sitemapUrls");
        output.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_refuse_alternates_that_write_more_than_50000_url_elements()
    {
        // 25,001 two-language entries write 50,002 <url> elements.
        var urls = Enumerable
            .Range(0, (_ProtocolMaxUrls / 2) + 1)
            .Select(i => new SitemapUrl(
                alternateLocations:
                [
                    new() { Location = new Uri($"https://example.com/en/page{i}"), LanguageCode = "en" },
                    new() { Location = new Uri($"https://example.com/ar/page{i}"), LanguageCode = "ar" },
                ]
            ))
            .ToList();
        await using var output = new MemoryStream();

        var act = async () => await urls.WriteToAsync(output, AbortToken);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("sitemapUrls");
        output.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_refuse_urls_whose_xml_passes_50_mb_without_writing()
    {
        // One shared Uri keeps the input small; the writer sizes each entry as written either way.
        var urls = Enumerable.Range(0, 49_000).Select(_ => new SitemapUrl(_LongUri)).ToList();
        await using var output = new MemoryStream();

        var act = async () => await urls.WriteToAsync(output, AbortToken);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("sitemapUrls");
        output.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_write_exactly_50000_urls()
    {
        var urls = _CreateUrls(_ProtocolMaxUrls);
        await using var output = new MemoryStream();

        await urls.WriteToAsync(output, AbortToken);

        Encoding.UTF8.GetString(output.ToArray()).Should().Contain("<loc>https://example.com/page49999</loc>");
    }

    [Fact]
    public async Task should_write_a_shard_whose_single_entry_alone_passes_50_mb()
    {
        // One entry with 49,000 images at a long address passes 50 MB. Its images cannot be split across files, so
        // WriteAsync gives it a shard of its own, and writing that shard must not throw. The direct writer refuses it.
        var image = new SitemapImage(_LongUri);
        var url = new SitemapUrl(
            new Uri("https://example.com/gallery"),
            new SitemapUrlOptions { Images = Enumerable.Repeat(image, 49_000) }
        );
        var counts = new List<int>();

        var shardCount = await new[] { url }.WriteAsync(
            async (shard, ct) =>
            {
                counts.Add(shard.Count);
                await shard.WriteToAsync(Stream.Null, ct);
            },
            AbortToken
        );

        shardCount.Should().Be(1);
        counts.Should().Equal(1);

        var direct = async () => await new[] { url }.WriteToAsync(Stream.Null, AbortToken);

        (await direct.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("sitemapUrls");
    }

    [Fact]
    public async Task should_not_undercount_overhead_when_first_entry_emits_no_url_elements()
    {
        // Build a file that is exactly 4 bytes over the 50 MB limit, preceded by a zero-emitted SitemapUrl.
        // Using alternate-bearing entries keeps xmlns:xhtml present in both the baseline measurement and the
        // actual payload, isolating the 7-8 byte overhead undercount when the sample emits zero <url> elements.
        var emptyFirst = new SitemapUrl([]);
        var chunk = new SitemapUrl([new() { Location = _LongUri, LanguageCode = "en" }]);
        var baseOverhead = await _MeasureWrittenBytesAsync([chunk]);
        var twoChunks = await _MeasureWrittenBytesAsync([chunk, chunk]);
        var oneChunkBytes = twoChunks - baseOverhead;
        var overheadOnly = baseOverhead - oneChunkBytes;

        var fillerCount = (int)((SitemapConstants.MaxSitemapBytes - overheadOnly) / oneChunkBytes) - 1;
        var remainingToTarget = SitemapConstants.MaxSitemapBytes + 4 - (overheadOnly + (fillerCount * oneChunkBytes));
        var emptyUrl = new SitemapUrl(new Uri("https://example.com/"));
        var emptyUrlBytes = await _MeasureWrittenBytesAsync([chunk, emptyUrl]) - baseOverhead;
        var padLength = (int)(remainingToTarget - emptyUrlBytes);
        var paddedUrl = new SitemapUrl(new Uri("https://example.com/" + new string('a', padLength)));

        var urls = new List<SitemapUrl>(fillerCount + 2) { emptyFirst };
        urls.AddRange(Enumerable.Repeat(chunk, fillerCount));
        urls.Add(paddedUrl);

        // Compute exact written bytes without emptyFirst to verify our target length.
        var withoutEmpty = urls.Skip(1).ToList();
        var exWithoutEmpty = await FluentActions
            .Awaiting(() => withoutEmpty.WriteToAsync(Stream.Null, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();

        await using var output = new MemoryStream();
        var act = async () => await urls.WriteToAsync(output, AbortToken);

        var ex = await act.Should().ThrowAsync<ArgumentException>();
        ex.Which.ParamName.Should().Be("sitemapUrls");
        ex.Which.Message.Should().Be(exWithoutEmpty.Which.Message);
        output.Length.Should().Be(0);
    }

    private static async Task<long> _MeasureWrittenBytesAsync(IReadOnlyCollection<SitemapUrl> urls)
    {
        await using var ms = new MemoryStream();
        await urls.WriteToAsync(ms, AbortToken);

        return ms.Length;
    }

    private static List<SitemapUrl> _CreateUrls(int count)
    {
        return [.. Enumerable.Range(0, count).Select(i => new SitemapUrl(new Uri($"https://example.com/page{i}")))];
    }
}
