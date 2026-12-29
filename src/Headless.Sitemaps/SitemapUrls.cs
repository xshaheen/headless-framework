// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Xml;
using Headless.Checks;

namespace Headless.Sitemaps;

/// <summary>
/// Sitemap file builder.
/// </summary>
/// <remarks>https://developers.google.com/search/docs/advanced/sitemaps/build-sitemap</remarks>
public static class SitemapUrls
{
    /// <summary>
    /// Generates sitemap files of at most <see cref="SitemapConstants.MaxSitemapUrls"/> URLs and
    /// <see cref="SitemapConstants.MaxSitemapBytes"/> bytes each and hands every one to <paramref name="onShard"/>
    /// as soon as it fills, so memory holds at most one shard's URL references and no shard XML unless the
    /// callback buffers it.
    /// </summary>
    /// <param name="sitemapUrls">The sitemap URLs to write, enumerated once.</param>
    /// <param name="onShard">
    /// Called once per shard, in order. Write the shard with <see cref="SitemapShard.WriteToAsync"/> before the
    /// returned task completes: the shard's URL buffer is reused for the next shard after that.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation; it is also passed to <paramref name="onShard"/>.</param>
    /// <returns>The number of shards written, for building the sitemap index. <c>0</c> for an empty input.</returns>
    /// <remarks>
    /// An exception thrown by <paramref name="onShard"/> stops enumeration and propagates. The byte size is the
    /// UTF-8 XML as <see cref="SitemapShard.WriteToAsync"/> writes it. One <see cref="SitemapUrl"/> whose own XML
    /// passes a limit, such as one with more alternates than <see cref="SitemapConstants.MaxSitemapUrls"/>, gets a
    /// shard of its own that exceeds it, because its entries cannot be split across files.
    /// </remarks>
    public static async Task<int> WriteAsync(
        this IEnumerable<SitemapUrl> sitemapUrls,
        Func<SitemapShard, CancellationToken, ValueTask> onShard,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sitemapUrls);
        Argument.IsNotNull(onShard);

        var capacity = sitemapUrls.TryGetNonEnumeratedCount(out var count)
            ? Math.Min(count, SitemapConstants.MaxSitemapUrls)
            : 0;

        await using var sharder = new Sharder(onShard, capacity);

        foreach (var url in sitemapUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (url is null)
            {
                throw new ArgumentException("Sitemap URLs cannot contain null elements.", nameof(sitemapUrls));
            }

            await sharder.AddAsync(url, cancellationToken).ConfigureAwait(false);
        }

        return await sharder.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Generates sitemap files of at most <see cref="SitemapConstants.MaxSitemapUrls"/> URLs and
    /// <see cref="SitemapConstants.MaxSitemapBytes"/> bytes each from an asynchronous source, such as a streamed
    /// database query, and hands every one to <paramref name="onShard"/> as soon as it fills, so memory holds at
    /// most one shard's URL references.
    /// </summary>
    /// <param name="sitemapUrls">The sitemap URLs to write, enumerated once.</param>
    /// <param name="onShard">
    /// Called once per shard, in order. Write the shard with <see cref="SitemapShard.WriteToAsync"/> before the
    /// returned task completes: the shard's URL buffer is reused for the next shard after that.
    /// </param>
    /// <param name="cancellationToken">
    /// A token to cancel the operation; it is passed to the source enumerator and to <paramref name="onShard"/>.
    /// </param>
    /// <returns>The number of shards written, for building the sitemap index. <c>0</c> for an empty input.</returns>
    /// <remarks>
    /// An exception thrown by <paramref name="onShard"/> stops enumeration and propagates. The byte size is the
    /// UTF-8 XML as <see cref="SitemapShard.WriteToAsync"/> writes it. One <see cref="SitemapUrl"/> whose own XML
    /// passes a limit, such as one with more alternates than <see cref="SitemapConstants.MaxSitemapUrls"/>, gets a
    /// shard of its own that exceeds it, because its entries cannot be split across files.
    /// </remarks>
    public static async Task<int> WriteAsync(
        this IAsyncEnumerable<SitemapUrl> sitemapUrls,
        Func<SitemapShard, CancellationToken, ValueTask> onShard,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sitemapUrls);
        Argument.IsNotNull(onShard);

        await using var sharder = new Sharder(onShard, capacity: 0);

        await foreach (var url in sitemapUrls.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (url is null)
            {
                throw new ArgumentException("Sitemap URLs cannot contain null elements.", nameof(sitemapUrls));
            }

            await sharder.AddAsync(url, cancellationToken).ConfigureAwait(false);
        }

        return await sharder.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes a sitemap file into the stream.</summary>
    /// <param name="sitemapUrls">The collection of sitemap URLs to write.</param>
    /// <param name="output">The output stream receiving the XML content.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the sitemap has been written to the stream.</returns>
    /// <exception cref="ArgumentException">
    /// The file would hold more than <see cref="SitemapConstants.MaxSitemapUrls"/> <c>&lt;url&gt;</c> elements or
    /// more than <see cref="SitemapConstants.MaxSitemapBytes"/> bytes. Nothing is written to
    /// <paramref name="output"/>. Call <see cref="WriteAsync(IEnumerable{SitemapUrl}, Func{SitemapShard, CancellationToken, ValueTask}, CancellationToken)"/>
    /// to split the URLs across several files.
    /// </exception>
    public static async Task WriteToAsync(
        this IReadOnlyCollection<SitemapUrl> sitemapUrls,
        Stream output,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sitemapUrls);
        Argument.IsNotNull(output);

        foreach (var sitemapUrl in sitemapUrls)
        {
            if (sitemapUrl is null)
            {
                throw new ArgumentException("Sitemap URLs cannot contain null elements.", nameof(sitemapUrls));
            }
        }

        var hasAlternateUrls = _HasAlternateUrls(sitemapUrls);
        var hasImages = _HasImages(sitemapUrls);

        // Validate before writing, so a rejected file leaves no partial output behind.
        var urlNodes = sitemapUrls.Sum(sitemapUrl => (long)_CountUrlNodes(sitemapUrl));

        Argument.IsTrue(
            urlNodes <= SitemapConstants.MaxSitemapUrls,
            $"A sitemap file holds at most {SitemapConstants.MaxSitemapUrls} <url> elements, but these URLs write {urlNodes}; call WriteAsync to split them across several files.",
            nameof(sitemapUrls)
        );

        var size = await _MeasureAsync(sitemapUrls, hasAlternateUrls, hasImages, cancellationToken)
            .ConfigureAwait(false);

        Argument.IsTrue(
            size <= SitemapConstants.MaxSitemapBytes,
            $"A sitemap file holds at most {SitemapConstants.MaxSitemapBytes} bytes, but these URLs write {size}; call WriteAsync to split them across several files.",
            nameof(sitemapUrls)
        );

        await _WriteUrlSetAsync(sitemapUrls, output, hasAlternateUrls, hasImages, cancellationToken)
            .ConfigureAwait(false);
    }

    // Writes without the limit checks. A shard from WriteAsync comes here: the sharder already sized it, and an
    // entry whose own XML passes a limit gets a shard of its own by design.
    internal static Task WriteShardToAsync(
        IReadOnlyCollection<SitemapUrl> sitemapUrls,
        Stream output,
        CancellationToken cancellationToken
    )
    {
        return _WriteUrlSetAsync(
            sitemapUrls,
            output,
            hasAlternateUrls: _HasAlternateUrls(sitemapUrls),
            hasImages: _HasImages(sitemapUrls),
            cancellationToken
        );
    }

    private static bool _HasAlternateUrls(IReadOnlyCollection<SitemapUrl> sitemapUrls) =>
        sitemapUrls.Any(static u => _CountUrlNodes(u) > 0 && u.AlternateLocations is { Count: > 0 });

    private static bool _HasImages(IReadOnlyCollection<SitemapUrl> sitemapUrls) =>
        sitemapUrls.Any(static u => _CountUrlNodes(u) > 0 && u.Images is not null && u.Images.Any());

    #region Helpers

    private static async Task _WriteUrlSetAsync(
        IReadOnlyCollection<SitemapUrl> sitemapUrls,
        Stream output,
        bool hasAlternateUrls,
        bool hasImages,
        CancellationToken cancellationToken
    )
    {
        /*
         * <?xml version="1.0" encoding="UTF-8"?>
         * <urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
         *   <url>
         *     <loc>https://www.example.com/foo.html</loc>
         *     <lastmod>2022-06-04</lastmod>
         *   </url>
         * </urlset>
         */

        await using var writer = XmlWriter.Create(output, SitemapConstants.WriterSettings);

        // Declare xmlns:xhtml and xmlns:image only when a URL uses them.
        await _WriteUrlSetStartAsync(writer, hasAlternateUrls, hasImages).ConfigureAwait(false);

        foreach (var sitemapUrl in sitemapUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _WriteUrlNodeAsync(writer, sitemapUrl, cancellationToken).ConfigureAwait(false);
        }

        await writer.WriteEndElementAsync().ConfigureAwait(false);
    }

    // The file's UTF-8 size as written, with the same namespace declarations, measured without buffering the XML.
    private static async Task<long> _MeasureAsync(
        IReadOnlyCollection<SitemapUrl> sitemapUrls,
        bool hasAlternateUrls,
        bool hasImages,
        CancellationToken cancellationToken
    )
    {
        // Only an entry that emits at least one <url> element closes the root start tag in XmlWriter; probing a
        // zero-node entry leaves the root element self-closing and skews DocumentOverhead.
        var sample = sitemapUrls.FirstOrDefault(static u => _CountUrlNodes(u) > 0);

        if (sample is null)
        {
            return 0;
        }

        await using var sizer = await SitemapEntrySizer<SitemapUrl>
            .CreateAsync(
                writer => _WriteUrlSetStartAsync(writer, hasAlternateUrls, hasImages),
                _WriteUrlNodeAsync,
                sample,
                cancellationToken
            )
            .ConfigureAwait(false);

        var size = sizer.DocumentOverhead;

        foreach (var sitemapUrl in sitemapUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            size += await sizer.MeasureAsync(sitemapUrl, cancellationToken).ConfigureAwait(false);
        }

        return size;
    }

    // Holds the sharding state both WriteAsync overloads share, so the sync and async sources differ only in
    // how they enumerate. One List is reused across shards: that is what bounds memory to one shard.
    private sealed class Sharder(Func<SitemapShard, CancellationToken, ValueTask> onShard, int capacity)
        : IAsyncDisposable
    {
        private readonly List<SitemapUrl> _buffer = [with(capacity)];
        private SitemapEntrySizer<SitemapUrl>? _sizer;
        private int _shardCount;

        // The limit is on <url> elements, not SitemapUrl entries: an entry with alternates writes one <url> per
        // emitted alternate.
        private int _urlNodeCount;

        // The bytes the buffered entries add to the file, measured as written. Long URLs, alternates, and images
        // pass the byte limit well before the URL limit, so a count-only cut writes files crawlers reject.
        private long _entryBytes;

        public async ValueTask AddAsync(SitemapUrl url, CancellationToken cancellationToken)
        {
            var urlNodes = _CountUrlNodes(url);

            // Skip entries that emit zero <url> elements so they neither buffer unboundedly nor emit empty shards.
            if (urlNodes == 0)
            {
                return;
            }

            _sizer ??= await SitemapEntrySizer<SitemapUrl>
                .CreateAsync(
                    static writer => _WriteUrlSetStartAsync(writer, hasAlternateUrls: true, hasImages: true),
                    _WriteUrlNodeAsync,
                    url,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var entryBytes = await _sizer.MeasureAsync(url, cancellationToken).ConfigureAwait(false);

            // Close the shard before an entry that would overflow it. An entry that alone exceeds a limit still
            // gets a shard of its own, because one entry's alternates cannot be split across files.
            if (
                _buffer.Count > 0
                && (
                    _urlNodeCount + urlNodes > SitemapConstants.MaxSitemapUrls
                    || _sizer.DocumentOverhead + _entryBytes + entryBytes > SitemapConstants.MaxSitemapBytes
                )
            )
            {
                await _FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            _buffer.Add(url);
            _urlNodeCount += urlNodes;
            _entryBytes += entryBytes;

            if (_urlNodeCount >= SitemapConstants.MaxSitemapUrls)
            {
                await _FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask<int> CompleteAsync(CancellationToken cancellationToken)
        {
            if (_buffer.Count > 0)
            {
                await _FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            return _shardCount;
        }

        public ValueTask DisposeAsync()
        {
            return _sizer?.DisposeAsync() ?? ValueTask.CompletedTask;
        }

        private async ValueTask _FlushAsync(CancellationToken cancellationToken)
        {
            var shard = new SitemapShard(_shardCount, _buffer);

            try
            {
                await onShard(shard, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                shard.Invalidate();
            }

            _shardCount++;
            _buffer.Clear();
            _urlNodeCount = 0;
            _entryBytes = 0;
        }
    }

    private static async Task _WriteUrlSetStartAsync(XmlWriter writer, bool hasAlternateUrls, bool hasImages)
    {
        await writer.WriteStartDocumentAsync().ConfigureAwait(false);

        await writer
            .WriteStartElementAsync(
                prefix: null,
                localName: "urlset",
                ns: "http://www.sitemaps.org/schemas/sitemap/0.9"
            )
            .ConfigureAwait(false);

        if (hasAlternateUrls)
        {
            await writer
                .WriteAttributeStringAsync(
                    prefix: "xmlns",
                    localName: "xhtml",
                    ns: null,
                    value: "http://www.w3.org/1999/xhtml"
                )
                .ConfigureAwait(false);
        }

        if (hasImages)
        {
            await writer
                .WriteAttributeStringAsync(
                    prefix: "xmlns",
                    localName: "image",
                    ns: null,
                    value: "http://www.google.com/schemas/sitemap-image/1.1"
                )
                .ConfigureAwait(false);
        }
    }

    private static int _CountUrlNodes(SitemapUrl sitemapUrl)
    {
        return sitemapUrl.AlternateLocations is null ? 1 : _GetEmittedAlternates(sitemapUrl).Count();
    }

    // The alternates that get their own <url> entry. Shared by the writer and the shard counter so the count a
    // shard is cut on always matches what the writer emits.
    private static IEnumerable<SitemapAlternateUrl> _GetEmittedAlternates(SitemapUrl sitemapUrl)
    {
        var alternateLocations = sitemapUrl.AlternateLocations ?? [];
        var languageCodes = sitemapUrl.WriteAlternateLanguageCodes;

        return languageCodes is null
            ? alternateLocations
            : alternateLocations.Where(alt =>
                languageCodes.Contains(alt.LanguageCode, StringComparer.OrdinalIgnoreCase)
            );
    }

    private static async Task _WriteUrlNodeAsync(
        XmlWriter writer,
        SitemapUrl sitemapUrl,
        CancellationToken cancellationToken
    )
    {
        var alternateLocations = sitemapUrl.AlternateLocations;

        if (alternateLocations is null)
        {
            await writer.WriteStartElementAsync(prefix: null, localName: "url", ns: null).ConfigureAwait(false);

            // Location is non-null here: the alternates constructor is the only one that leaves it null, and it
            // always sets AlternateLocations. A null AlternateLocations therefore implies the simple constructor,
            // which validates Location is non-null.
            await writer
                .WriteElementStringAsync(
                    prefix: null,
                    localName: "loc",
                    ns: null,
                    value: sitemapUrl.Location!.AbsoluteUri
                )
                .ConfigureAwait(false);

            if (sitemapUrl.Images is not null)
            {
                await _WriteImagesAsync(writer, sitemapUrl.Images, cancellationToken).ConfigureAwait(false);
            }

            await _WriteOtherNodesAsync(writer, sitemapUrl).ConfigureAwait(false);
            await writer.WriteEndElementAsync().ConfigureAwait(false);

            return;
        }

        // write with alternates
        foreach (var url in _GetEmittedAlternates(sitemapUrl))
        {
            cancellationToken.ThrowIfCancellationRequested();

            await writer.WriteStartElementAsync(prefix: null, localName: "url", ns: null).ConfigureAwait(false);

            await writer
                .WriteElementStringAsync(prefix: null, localName: "loc", ns: null, value: url.Location.AbsoluteUri)
                .ConfigureAwait(false);

            // Write images in each alternate URL
            if (sitemapUrl.Images is not null)
            {
                await _WriteImagesAsync(writer, sitemapUrl.Images, cancellationToken).ConfigureAwait(false);
            }

            // Write alternate URLs
            await _WriteAlternateUrlsReferenceAsync(writer, alternateLocations, cancellationToken)
                .ConfigureAwait(false);

            // Write properties
            await _WriteOtherNodesAsync(writer, sitemapUrl).ConfigureAwait(false);

            await writer.WriteEndElementAsync().ConfigureAwait(false);
        }
    }

    private static async Task _WriteAlternateUrlsReferenceAsync(
        XmlWriter writer,
        IEnumerable<SitemapAlternateUrl> alternateUrls,
        CancellationToken cancellationToken
    )
    {
        foreach (var alternate in alternateUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await writer.WriteStartElementAsync(prefix: "xhtml", localName: "link", ns: null).ConfigureAwait(false);
            await writer
                .WriteAttributeStringAsync(prefix: null, localName: "rel", ns: null, value: "alternate")
                .ConfigureAwait(false);

            await writer
                .WriteAttributeStringAsync(prefix: null, localName: "hreflang", ns: null, value: alternate.LanguageCode)
                .ConfigureAwait(false);

            await writer
                .WriteAttributeStringAsync(
                    prefix: null,
                    localName: "href",
                    ns: null,
                    value: alternate.Location.AbsoluteUri
                )
                .ConfigureAwait(false);

            await writer.WriteEndElementAsync().ConfigureAwait(false);
        }
    }

    private static async Task _WriteImagesAsync(
        XmlWriter writer,
        IEnumerable<SitemapImage> images,
        CancellationToken cancellationToken
    )
    {
        /*
         * <image:image>
         *     <image:loc>https://example.com/image.jpg</image:loc>
         * </image:image>
         */

        foreach (var image in images)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await writer.WriteStartElementAsync(prefix: "image", localName: "image", ns: null).ConfigureAwait(false);

            await writer
                .WriteElementStringAsync(prefix: "image", localName: "loc", ns: null, value: image.Location.AbsoluteUri)
                .ConfigureAwait(false);

            await writer.WriteEndElementAsync().ConfigureAwait(false);
        }
    }

    // Returns the interned lowercase sitemap token (no allocation), versus ToString().ToLowerInvariant()
    // which allocates a new lowercased string per URL.
    private static string _ToChangeFreqValue(ChangeFrequency frequency)
    {
        return frequency switch
        {
            ChangeFrequency.Always => "always",
            ChangeFrequency.Hourly => "hourly",
            ChangeFrequency.Daily => "daily",
            ChangeFrequency.Weekly => "weekly",
            ChangeFrequency.Monthly => "monthly",
            ChangeFrequency.Yearly => "yearly",
            ChangeFrequency.Never => "never",
            _ => throw new ArgumentOutOfRangeException(nameof(frequency), frequency, "Undefined change frequency."),
        };
    }

    private static async Task _WriteOtherNodesAsync(XmlWriter writer, SitemapUrl sitemapUrl)
    {
        if (sitemapUrl.Priority is not null)
        {
            var value = sitemapUrl.Priority.Value.ToString(format: "N1", provider: CultureInfo.InvariantCulture);
            await writer
                .WriteElementStringAsync(prefix: null, localName: "priority", ns: null, value)
                .ConfigureAwait(false);
        }

        if (sitemapUrl.ChangeFrequency is not null)
        {
            var value = _ToChangeFreqValue(sitemapUrl.ChangeFrequency.Value);
            await writer
                .WriteElementStringAsync(prefix: null, localName: "changefreq", ns: null, value)
                .ConfigureAwait(false);
        }

        if (sitemapUrl.LastModified is not null)
        {
            var value = sitemapUrl.LastModified.Value.ToString(
                format: SitemapConstants.SitemapDateFormat,
                provider: CultureInfo.InvariantCulture
            );

            await writer
                .WriteElementStringAsync(prefix: null, localName: "lastmod", ns: null, value)
                .ConfigureAwait(false);
        }
    }

    #endregion
}
