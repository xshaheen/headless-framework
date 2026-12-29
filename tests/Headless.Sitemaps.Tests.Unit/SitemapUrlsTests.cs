// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sitemaps;

namespace Tests;

public sealed class SitemapUrlsTests : SitemapTestBase
{
    // Serializable case labels (xUnit1045) instead of a TheoryData carrying non-serializable
    // List<SitemapUrl>; each label maps to its urls + expected XML via _GetCase.
    public static readonly TheoryData<string> TestData =
    [
        "empty",
        "basic",
        "with-priority-last-modified-change-frequency",
        "rfc-3986",
        "xml-entity-escape",
        "alternates",
        "images",
        "filtered-alternates",
    ];

    private static (List<SitemapUrl> Urls, string Expected) _GetCase(string name)
    {
        return name switch
        {
            "empty" => ([], "<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\" />"),
            "basic" => (
                [
                    new(location: new Uri("https://www.example.com")),
                    new(location: new Uri("https://www.example.com/contact-us")),
                ],
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                    + "<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
                    + "  <url><loc>https://www.example.com/</loc></url>"
                    + "  <url><loc>https://www.example.com/contact-us</loc></url>"
                    + "</urlset>"
            ),
            "with-priority-last-modified-change-frequency" => (
                [
                    new(
                        new Uri("https://www.example.com"),
                        new()
                        {
                            LastModified = new DateTime(year: 2021, month: 3, day: 15),
                            ChangeFrequency = ChangeFrequency.Daily,
                            Priority = 0.8f,
                        }
                    ),
                ],
                "<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
                    + "  <url>"
                    + "   <loc>https://www.example.com/</loc>"
                    + "   <priority>0.8</priority>"
                    + "   <changefreq>daily</changefreq>"
                    + "   <lastmod>2021-03-15</lastmod>"
                    + "  </url>"
                    + "</urlset>"
            ),
            "rfc-3986" => (
                [
                    new(location: new Uri("https://www.Example.com/ümlaT.html")),
                    new(location: new Uri("https://www.example.com/اداره-اعلانات")),
                ],
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                    + "<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
                    + "  <url><loc>https://www.example.com/%C3%BCmlaT.html</loc></url>"
                    + "  <url><loc>https://www.example.com/%D8%A7%D8%AF%D8%A7%D8%B1%D9%87-%D8%A7%D8%B9%D9%84%D8%A7%D9%86%D8%A7%D8%AA</loc></url>"
                    + "</urlset>"
            ),
            "xml-entity-escape" => (
                [new(location: new Uri("https://www.example.com/ümlat.html&q=name"))],
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                    + "<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
                    + "  <url><loc>https://www.example.com/%C3%BCmlat.html&amp;q=name</loc></url>"
                    + "</urlset>"
            ),
            "alternates" => (
                [
                    new(
                        alternateLocations:
                        [
                            _Alt("https://www.example.com/english/page.html", "en"),
                            _Alt("https://www.example.com/deutsch/page.html", "de"),
                            _Alt("https://www.example.com/schweiz-deutsch/page.html", "de-ch"),
                        ]
                    ),
                ],
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
                    + "<urlset xmlns:xhtml=\"http://www.w3.org/1999/xhtml\" xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
                    + "  <url>"
                    + "    <loc>https://www.example.com/english/page.html</loc>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"en\" href=\"https://www.example.com/english/page.html\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"de\" href=\"https://www.example.com/deutsch/page.html\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"de-ch\" href=\"https://www.example.com/schweiz-deutsch/page.html\"/>"
                    + "  </url>"
                    + "  <url>"
                    + "    <loc>https://www.example.com/deutsch/page.html</loc>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"en\" href=\"https://www.example.com/english/page.html\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"de\" href=\"https://www.example.com/deutsch/page.html\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"de-ch\" href=\"https://www.example.com/schweiz-deutsch/page.html\"/>"
                    + "  </url>"
                    + "  <url>"
                    + "    <loc>https://www.example.com/schweiz-deutsch/page.html</loc>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"en\" href=\"https://www.example.com/english/page.html\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"de\" href=\"https://www.example.com/deutsch/page.html\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"de-ch\" href=\"https://www.example.com/schweiz-deutsch/page.html\"/>"
                    + "  </url>"
                    + "</urlset>"
            ),
            "images" => (
                [
                    new(
                        new Uri("https://www.example.com/page"),
                        new()
                        {
                            Images =
                            [
                                new SitemapImage(new Uri("https://www.example.com/image1.jpg")),
                                new SitemapImage(new Uri("https://www.example.com/image2.png")),
                            ],
                        }
                    ),
                ],
                "<urlset xmlns:image=\"http://www.google.com/schemas/sitemap-image/1.1\" xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
                    + "  <url>"
                    + "    <loc>https://www.example.com/page</loc>"
                    + "    <image:image><image:loc>https://www.example.com/image1.jpg</image:loc></image:image>"
                    + "    <image:image><image:loc>https://www.example.com/image2.png</image:loc></image:image>"
                    + "  </url>"
                    + "</urlset>"
            ),
            "filtered-alternates" => (
                [
                    new(
                        alternateLocations:
                        [
                            _Alt("https://www.example.com/en/page", "en"),
                            _Alt("https://www.example.com/de/page", "de"),
                            _Alt("https://www.example.com/fr/page", "fr"),
                        ],
                        options: new() { WriteAlternateLanguageCodes = ["en", "de"] }
                    ),
                ],
                "<urlset xmlns:xhtml=\"http://www.w3.org/1999/xhtml\" xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
                    + "  <url>"
                    + "    <loc>https://www.example.com/en/page</loc>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"en\" href=\"https://www.example.com/en/page\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"de\" href=\"https://www.example.com/de/page\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"fr\" href=\"https://www.example.com/fr/page\"/>"
                    + "  </url>"
                    + "  <url>"
                    + "    <loc>https://www.example.com/de/page</loc>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"en\" href=\"https://www.example.com/en/page\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"de\" href=\"https://www.example.com/de/page\"/>"
                    + "    <xhtml:link rel=\"alternate\" hreflang=\"fr\" href=\"https://www.example.com/fr/page\"/>"
                    + "  </url>"
                    + "</urlset>"
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };
    }

    [Theory]
    [MemberData(memberName: nameof(TestData))]
    public async Task write_to_stream_test(string caseName)
    {
        var (urls, expected) = _GetCase(caseName);

        var result = await _WriteToXmlAsync(urls);

        AssertEquivalentXml(result, expected);
    }

    [Fact]
    public async Task should_write_images_in_alternate_url_entries()
    {
        List<SitemapUrl> urls =
        [
            new(
                alternateLocations:
                [
                    _Alt("https://www.example.com/en/page", "en"),
                    _Alt("https://www.example.com/de/page", "de"),
                ],
                options: new() { Images = [new SitemapImage(new Uri("https://www.example.com/shared-image.jpg"))] }
            ),
        ];

        var result = await _WriteToXmlAsync(urls);

        // Both alternate URLs should contain the image
        result.Should().Contain("xmlns:image=\"http://www.google.com/schemas/sitemap-image/1.1\"");
        _CountOccurrences(result, "<image:loc>").Should().Be(2);
    }

    #region Sharded WriteAsync (P1)

    [Theory]
    [InlineData(100)]
    [InlineData(SitemapConstants.MaxSitemapUrls)]
    public async Task should_write_one_shard_when_url_count_does_not_exceed_max(int urlCount)
    {
        var urls = _CreateUrls(urlCount);

        var (count, shards) = await _CollectShardsAsync(urls);

        count.Should().Be(1);
        shards.Should().ContainSingle();
        shards[0].Index.Should().Be(0);
        shards[0].Count.Should().Be(urlCount);
        Encoding.UTF8.GetString(shards[0].Bytes).Should().Contain("<loc>https://example.com/page0</loc>");
    }

    [Fact]
    public async Task should_split_into_two_shards_when_url_count_exceeds_max_by_one()
    {
        var urls = _CreateUrls(SitemapConstants.MaxSitemapUrls + 1);

        var (count, shards) = await _CollectShardsAsync(urls);

        count.Should().Be(2);
        shards.Select(static s => s.Index).Should().Equal(0, 1);
        shards.Select(static s => s.Count).Should().Equal(SitemapConstants.MaxSitemapUrls, 1);

        var last = Encoding.UTF8.GetString(shards[1].Bytes);
        last.Should().Contain($"<loc>https://example.com/page{SitemapConstants.MaxSitemapUrls}</loc>");
        last.Should().NotContain("<loc>https://example.com/page0</loc>");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task should_count_emitted_alternate_urls_toward_shard_limit_without_splitting_entries(
        int alternatesPerEntry
    )
    {
        // 2 alternates/entry: 25,000 fit (50,000 <url>) and the 25,001st opens shard 2 (2 <url>).
        // 3 alternates/entry: 16,666 fit (49,998 <url>) and the 16,667th would overflow 50,000, so it opens shard 2 (3 <url>).
        var perShard = SitemapConstants.MaxSitemapUrls / alternatesPerEntry;
        string[] languages = ["en", "ar", "fr"];
        var urls = Enumerable
            .Range(0, perShard + 1)
            .Select(i =>
                alternatesPerEntry == 2
                    ? _CreateRichUrl(i)
                    : new SitemapUrl(
                        languages.Select(language => _Alt($"https://example.com/{language}/page{i}", language))
                    )
            )
            .ToList();

        var (count, shards) = await _CollectShardsAsync(urls);

        count.Should().Be(2);
        shards.Select(static s => s.Count).Should().Equal(perShard, 1);
        _CountUrlElements(shards[0].Bytes).Should().Be(perShard * alternatesPerEntry);
        _CountUrlElements(shards[1].Bytes).Should().Be(alternatesPerEntry);
    }

    [Fact]
    public async Task should_count_only_alternates_selected_by_write_alternate_language_codes()
    {
        // Only the "en" alternate gets its own <url>, so 50,000 entries fill one file exactly.
        var urls = Enumerable
            .Range(0, SitemapConstants.MaxSitemapUrls)
            .Select(i => new SitemapUrl(
                alternateLocations:
                [
                    _Alt($"https://example.com/en/page{i}", "en"),
                    _Alt($"https://example.com/ar/page{i}", "ar"),
                ],
                options: new SitemapUrlOptions { WriteAlternateLanguageCodes = ["EN"] }
            ))
            .ToList();

        var (count, shards) = await _CollectShardsAsync(urls);

        count.Should().Be(1);
        _CountUrlElements(shards[0].Bytes).Should().Be(SitemapConstants.MaxSitemapUrls);
    }

    [Fact]
    public async Task should_write_shard_bytes_identical_to_write_to_async_on_the_same_slice()
    {
        var urls = _CreateMixedUrls();

        var (_, shards) = await _CollectShardsAsync(urls);

        shards.Should().HaveCount(2);
        // Five two-alternate entries sit in the first 50,000, so the first file closes five entries early.
        shards[0].Count.Should().Be(SitemapConstants.MaxSitemapUrls - 5);
        shards[0].Bytes.Should().Equal(await _WriteToBytesAsync([.. urls.Take(shards[0].Count)]));
        shards[1].Bytes.Should().Equal(await _WriteToBytesAsync([.. urls.Skip(shards[0].Count)]));
    }

    [Fact]
    public async Task should_declare_xhtml_and_image_namespaces_only_in_shards_that_need_them()
    {
        // The first shard holds plain URLs only; the second holds one URL with images and alternates.
        var urls = _CreateUrls(SitemapConstants.MaxSitemapUrls);
        urls.Add(_CreateRichUrl(SitemapConstants.MaxSitemapUrls));

        var (_, shards) = await _CollectShardsAsync(urls);

        var first = _ReadHeader(shards[0].Bytes);
        first.Should().NotContain("xmlns:xhtml");
        first.Should().NotContain("xmlns:image");

        var second = _ReadHeader(shards[1].Bytes);
        second.Should().Contain("xmlns:xhtml=\"http://www.w3.org/1999/xhtml\"");
        second.Should().Contain("xmlns:image=\"http://www.google.com/schemas/sitemap-image/1.1\"");
    }

    [Fact]
    public async Task should_write_the_same_shards_from_an_async_enumerable_as_from_an_enumerable()
    {
        var urls = _CreateMixedUrls();
        var (expectedCount, expected) = await _CollectShardsAsync(urls);

        var shards = new List<(int Index, int Count, byte[] Bytes)>();
        var count = await _ToAsyncEnumerable(urls)
            .WriteAsync(
                async (shard, ct) => shards.Add((shard.Index, shard.Count, await _WriteShardAsync(shard, ct))),
                AbortToken
            );

        count.Should().Be(expectedCount);
        shards.Should().HaveCount(expected.Count);

        for (var i = 0; i < shards.Count; i++)
        {
            shards[i].Index.Should().Be(expected[i].Index);
            shards[i].Count.Should().Be(expected[i].Count);
            shards[i].Bytes.Should().Equal(expected[i].Bytes);
        }
    }

    [Fact]
    public async Task should_not_call_on_shard_when_input_is_empty()
    {
        var calls = 0;
        Func<SitemapShard, CancellationToken, ValueTask> onShard = (_, _) =>
        {
            calls++;
            return ValueTask.CompletedTask;
        };

        var count = await new List<SitemapUrl>().WriteAsync(onShard, AbortToken);
        var asyncCount = await _ToAsyncEnumerable([]).WriteAsync(onShard, AbortToken);

        count.Should().Be(0);
        asyncCount.Should().Be(0);
        calls.Should().Be(0);
    }

    [Fact]
    public async Task should_skip_zero_emitted_entries_without_emitting_empty_shards()
    {
        var filteredOut = new SitemapUrl(
            [new() { Location = new Uri("https://example.com/en/page"), LanguageCode = "en" }],
            new SitemapUrlOptions { WriteAlternateLanguageCodes = ["fr"] }
        );
        var emptyAlternates = new SitemapUrl([]);

        var calls = 0;
        var count = await new[] { filteredOut, emptyAlternates }.WriteAsync(
            (_, _) =>
            {
                calls++;
                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        count.Should().Be(0);
        calls.Should().Be(0);

        // Trailing zero-emitted entries after a full shard must not produce an extra empty shard.
        var fullPlusTrailing = _CreateUrls(SitemapConstants.MaxSitemapUrls);
        fullPlusTrailing.Add(filteredOut);
        fullPlusTrailing.Add(emptyAlternates);

        var (shardCount, shards) = await _CollectShardsAsync(fullPlusTrailing);

        shardCount.Should().Be(1);
        shards.Should().ContainSingle();
    }

    [Fact]
    public async Task should_omit_xhtml_and_image_namespaces_when_collections_are_empty_or_filtered_out()
    {
        var urlWithEmptyImages = new SitemapUrl(
            new Uri("https://example.com/page"),
            new SitemapUrlOptions { Images = [] }
        );
        var urlWithFilteredAlternates = new SitemapUrl(
            [new() { Location = new Uri("https://example.com/en/page"), LanguageCode = "en" }],
            new SitemapUrlOptions
            {
                WriteAlternateLanguageCodes = ["fr"],
                Images = [new(new Uri("https://example.com/i.jpg"))],
            }
        );
        var urlWithEmptyAlternates = new SitemapUrl([]);

        await using var direct = new MemoryStream();
        await new[] { urlWithEmptyImages, urlWithFilteredAlternates, urlWithEmptyAlternates }.WriteToAsync(
            direct,
            AbortToken
        );
        var directHeader = _ReadHeader(direct.ToArray());

        directHeader.Should().NotContain("xmlns:xhtml");
        directHeader.Should().NotContain("xmlns:image");

        var (_, shards) = await _CollectShardsAsync([
            urlWithEmptyImages,
            urlWithFilteredAlternates,
            urlWithEmptyAlternates,
        ]);
        var shardHeader = _ReadHeader(shards[0].Bytes);

        shardHeader.Should().NotContain("xmlns:xhtml");
        shardHeader.Should().NotContain("xmlns:image");
    }

    [Fact]
    public async Task should_throw_when_shard_is_written_after_its_callback_returns()
    {
        SitemapShard? captured = null;

        await _CreateUrls(10)
            .WriteAsync(
                (shard, _) =>
                {
                    captured = shard;
                    return ValueTask.CompletedTask;
                },
                AbortToken
            );

        await using var stream = new MemoryStream();
        var act = async () => await captured!.WriteToAsync(stream, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*shard 0 is no longer valid*");
        stream.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_propagate_on_shard_exception_and_stop_enumeration()
    {
        var enumerated = 0;
        var calls = 0;

        var urls = _CreateUrls((SitemapConstants.MaxSitemapUrls * 2) + 1)
            .Select(url =>
            {
                enumerated++;
                return url;
            });

        Func<Task> act = async () =>
            _ = await urls.WriteAsync(
                (_, _) =>
                {
                    calls++;
                    throw new InvalidDataException("upload failed");
                },
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("upload failed");
        calls.Should().Be(1);
        enumerated.Should().Be(SitemapConstants.MaxSitemapUrls);
    }

    [Fact]
    public async Task should_stop_between_urls_when_cancelled_by_a_shard_callback()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;

        Func<Task> act = async () =>
            _ = await _CreateUrls(SitemapConstants.MaxSitemapUrls + 1)
                .WriteAsync(
                    async (_, _) =>
                    {
                        calls++;
                        await cts.CancelAsync();
                    },
                    cts.Token
                );

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Be(1);
    }

    [Fact]
    public async Task should_not_call_on_shard_when_cancelled_before_start()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var calls = 0;

        Func<Task> act = async () =>
            _ = await _ToAsyncEnumerable(_CreateUrls(10))
                .WriteAsync(
                    (_, _) =>
                    {
                        calls++;
                        return ValueTask.CompletedTask;
                    },
                    cts.Token
                );

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Be(0);
    }

    [Fact]
    public async Task should_throw_when_on_shard_is_null()
    {
        Func<Task> act = async () => _ = await _CreateUrls(1).WriteAsync(onShard: null!, AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_respect_cancellation_token()
    {
        var urls = _CreateUrls(1000);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await using var stream = new MemoryStream();
        var act = async () => await urls.WriteToAsync(stream, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    #endregion

    private static SitemapAlternateUrl _Alt(string uri, string languageCode)
    {
        return new SitemapAlternateUrl { Location = new Uri(uri), LanguageCode = languageCode };
    }

    private static List<SitemapUrl> _CreateUrls(int count)
    {
        return
        [
            .. Enumerable.Range(0, count).Select(static i => new SitemapUrl(new Uri($"https://example.com/page{i}"))),
        ];
    }

    private static SitemapUrl _CreateRichUrl(int i)
    {
        return new SitemapUrl(
            alternateLocations:
            [
                _Alt($"https://example.com/en/page{i}", "en"),
                _Alt($"https://example.com/ar/page{i}", "ar"),
            ],
            options: new SitemapUrlOptions
            {
                Images = [new SitemapImage(new Uri($"https://example.com/image{i}.jpg"))],
                Priority = 0.5f,
                ChangeFrequency = ChangeFrequency.Weekly,
                LastModified = new DateTime(2024, 1, 2),
            }
        );
    }

    // Two shards whose namespace needs differ: rich URLs are scattered through the first shard and the
    // second shard is plain, so a per-shard declaration that leaked across shards would change the bytes.
    private static List<SitemapUrl> _CreateMixedUrls()
    {
        return
        [
            .. Enumerable
                .Range(0, SitemapConstants.MaxSitemapUrls + 3)
                .Select(static i =>
                    i < SitemapConstants.MaxSitemapUrls && i % 10_000 == 0
                        ? _CreateRichUrl(i)
                        : new SitemapUrl(new Uri($"https://example.com/page{i}"))
                ),
        ];
    }

    private static async Task<(int Count, List<(int Index, int Count, byte[] Bytes)> Shards)> _CollectShardsAsync(
        IEnumerable<SitemapUrl> urls
    )
    {
        var shards = new List<(int Index, int Count, byte[] Bytes)>();

        var count = await urls.WriteAsync(
            async (shard, ct) => shards.Add((shard.Index, shard.Count, await _WriteShardAsync(shard, ct))),
            AbortToken
        );

        return (count, shards);
    }

    private static async Task<byte[]> _WriteShardAsync(SitemapShard shard, CancellationToken cancellationToken)
    {
        await using var stream = new MemoryStream();
        await shard.WriteToAsync(stream, cancellationToken);

        return stream.ToArray();
    }

    private static async Task<byte[]> _WriteToBytesAsync(List<SitemapUrl> urls)
    {
        await using var stream = new MemoryStream();
        await urls.WriteToAsync(stream, AbortToken);

        return stream.ToArray();
    }

    private static async Task<string> _WriteToXmlAsync(List<SitemapUrl> urls)
    {
        return Encoding.UTF8.GetString(await _WriteToBytesAsync(urls));
    }

    private static int _CountUrlElements(byte[] bytes)
    {
        return _CountOccurrences(Encoding.UTF8.GetString(bytes), "<url>");
    }

    private static int _CountOccurrences(string text, string token)
    {
        var count = 0;

        for (var index = text.IndexOf(token, StringComparison.Ordinal); index >= 0; count++)
        {
            index = text.IndexOf(token, index + 1, StringComparison.Ordinal);
        }

        return count;
    }

    private static string _ReadHeader(byte[] bytes)
    {
        var xml = Encoding.UTF8.GetString(bytes);

        return xml[..xml.IndexOf("<url>", StringComparison.Ordinal)];
    }

    private static async IAsyncEnumerable<SitemapUrl> _ToAsyncEnumerable(IEnumerable<SitemapUrl> urls)
    {
        foreach (var url in urls)
        {
            await Task.Yield();
            yield return url;
        }
    }
}
