// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Cloudflare;

/// <summary><see cref="ICloudflareCachePurger"/> over the Cloudflare API v4 <c>purge_cache</c> endpoint.</summary>
internal sealed class CloudflareCachePurger(
    string slot,
    IOptionsMonitor<CloudflareCachePurgerOptions> optionsMonitor,
    IHttpClientFactory httpClientFactory,
    TimeProvider timeProvider,
    ILogger<CloudflareCachePurger> logger
) : ICloudflareCachePurger
{
    /// <summary>The most entries Cloudflare accepts in one purge request on every plan.</summary>
    internal const int MaxEntriesPerRequest = 30;

    private const int _MaxTagLength = 1024;

    private static readonly MediaTypeHeaderValue _JsonContentType = new("application/json");

    public Task PurgeUrlsAsync(IEnumerable<string> urls, CancellationToken cancellationToken = default)
    {
        var unique = _Collect(
            urls,
            StringComparer.Ordinal,
            static url => _IsHttpUrl(url),
            "an absolute http or https URL"
        );

        return _SendBatchesAsync(
            unique,
            static batch => new CloudflarePurgeUrlsRequest { Files = batch },
            CloudflareJsonSerializerContext.Default.CloudflarePurgeUrlsRequest,
            cancellationToken
        );
    }

    public Task PurgeFilesAsync(IEnumerable<CloudflarePurgeFile> files, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(files);

        var unique = new List<CloudflarePurgeFileWire>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;

        foreach (var file in files)
        {
            if (file is null || !_IsHttpUrl(file.Url))
            {
                throw _InvalidEntry(nameof(files), index, "an entry with an absolute http or https URL");
            }

            if (seen.Add(_FileKey(file)))
            {
                unique.Add(new CloudflarePurgeFileWire { Url = file.Url, Headers = file.Headers });
            }

            index++;
        }

        return _SendBatchesAsync(
            unique,
            static batch => new CloudflarePurgeFilesRequest { Files = batch },
            CloudflareJsonSerializerContext.Default.CloudflarePurgeFilesRequest,
            cancellationToken
        );
    }

    public Task PurgeTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        // Cloudflare matches cache tags without regard to case.
        var unique = _Collect(
            tags,
            StringComparer.OrdinalIgnoreCase,
            static tag =>
                !string.IsNullOrWhiteSpace(tag)
                && !tag.Contains(',', StringComparison.Ordinal)
                && tag.Length <= _MaxTagLength,
            "a non-blank tag without commas, at most 1024 characters long"
        );

        return _SendBatchesAsync(
            unique,
            static batch => new CloudflarePurgeTagsRequest { Tags = batch },
            CloudflareJsonSerializerContext.Default.CloudflarePurgeTagsRequest,
            cancellationToken
        );
    }

    public Task PurgePrefixesAsync(IEnumerable<string> prefixes, CancellationToken cancellationToken = default)
    {
        var unique = _Collect(
            prefixes,
            StringComparer.Ordinal,
            static prefix => _IsPrefix(prefix),
            "a host and path prefix such as www.example.com/assets, without a scheme, query, or fragment"
        );

        return _SendBatchesAsync(
            unique,
            static batch => new CloudflarePurgePrefixesRequest { Prefixes = batch },
            CloudflareJsonSerializerContext.Default.CloudflarePurgePrefixesRequest,
            cancellationToken
        );
    }

    public Task PurgeHostsAsync(IEnumerable<string> hosts, CancellationToken cancellationToken = default)
    {
        var unique = _Collect(
            hosts,
            StringComparer.OrdinalIgnoreCase,
            static host => !string.IsNullOrEmpty(host) && Uri.CheckHostName(host) == UriHostNameType.Dns,
            "a DNS host name such as images.example.com"
        );

        return _SendBatchesAsync(
            unique,
            static batch => new CloudflarePurgeHostsRequest { Hosts = batch },
            CloudflareJsonSerializerContext.Default.CloudflarePurgeHostsRequest,
            cancellationToken
        );
    }

    public Task PurgeEverythingAsync(CancellationToken cancellationToken = default)
    {
        return _SendAsync(
            new CloudflarePurgeEverythingRequest(),
            CloudflareJsonSerializerContext.Default.CloudflarePurgeEverythingRequest,
            batchIndex: 0,
            totalBatches: 1,
            cancellationToken
        );
    }

    /// <summary>
    /// Returns how long the <c>Retry-After</c> header asks the caller to wait, measured from <paramref name="now"/> when
    /// it holds a date.
    /// </summary>
    internal static TimeSpan? GetRetryAfter(RetryConditionHeaderValue? header, DateTimeOffset now)
    {
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        if (header?.Date is { } date)
        {
            var wait = date - now;

            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }

    // Validates every entry before the first request, so an invalid entry purges nothing, and keeps the first of
    // each set of duplicates in input order.
    private static List<string> _Collect(
        IEnumerable<string> values,
        StringComparer comparer,
        Func<string, bool> isValid,
        string expected,
        [CallerArgumentExpression(nameof(values))] string? paramName = null
    )
    {
        Argument.IsNotNull(values, paramName: paramName);

        var unique = new List<string>();
        var seen = new HashSet<string>(comparer);
        var index = 0;

        foreach (var value in values)
        {
            if (value is null || !isValid(value))
            {
                throw _InvalidEntry(paramName!, index, expected);
            }

            if (seen.Add(value))
            {
                unique.Add(value);
            }

            index++;
        }

        return unique;
    }

    private static ArgumentException _InvalidEntry(string paramName, int index, string expected) =>
        new(
            string.Create(
                CultureInfo.InvariantCulture,
                $"The entry at index {index} is not {expected}. Nothing was purged."
            ),
            paramName
        );

    private static bool _IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
        )
        && !string.IsNullOrEmpty(uri.Host);

    private static bool _IsPrefix(string prefix) =>
        !string.IsNullOrWhiteSpace(prefix)
        && prefix[0] != '/'
        && !prefix.Contains("://", StringComparison.Ordinal)
        && prefix.IndexOfAny(['?', '#']) < 0
        && !prefix.Any(char.IsWhiteSpace);

    // Two entries purge the same variant when the URL and the header set match, whatever the header order.
    private static string _FileKey(CloudflarePurgeFile file)
    {
        if (file.Headers is not { Count: > 0 })
        {
            return file.Url;
        }

        var key = new StringBuilder(file.Url);

        foreach (var (name, value) in file.Headers.OrderBy(static h => h.Key, StringComparer.OrdinalIgnoreCase))
        {
            key.Append('\n').Append(name.ToLowerInvariant()).Append(':').Append(value);
        }

        return key.ToString();
    }

    private async Task _SendBatchesAsync<TItem, TRequest>(
        List<TItem> items,
        Func<IReadOnlyList<TItem>, TRequest> createRequest,
        JsonTypeInfo<TRequest> typeInfo,
        CancellationToken cancellationToken
    )
    {
        // An empty input purges nothing: it must never fall through to a request Cloudflare could read as a full purge.
        if (items.Count == 0)
        {
            return;
        }

        var batches = items.Chunk(MaxEntriesPerRequest).ToArray();

        for (var i = 0; i < batches.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await _SendAsync(createRequest(batches[i]), typeInfo, i, batches.Length, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task _SendAsync<TRequest>(
        TRequest payload,
        JsonTypeInfo<TRequest> typeInfo,
        int batchIndex,
        int totalBatches,
        CancellationToken cancellationToken
    )
    {
        var options = optionsMonitor.Get(slot);

        // Bytes, not a streamed JsonContent, so a retry re-sends the same body.
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload, typeInfo));
        content.Headers.ContentType = _JsonContentType;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"zones/{options.ZoneId}/purge_cache");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiToken);
        request.Content = content;

        var client = httpClientFactory.CreateClient(slot);

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);

        var envelope = await _ReadEnvelopeAsync(response, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode && envelope?.Success == true)
        {
            return;
        }

        var errors = envelope
            ?.Errors?.Select(static e => new CloudflareApiError { Code = e.Code, Message = e.Message ?? "" })
            .ToArray()
            ?? [];
        var cfRay = response.Headers.TryGetValues(CloudflareHeaders.Ray, out var rays) ? string.Join(", ", rays) : null;
        var errorCodes = errors.Length == 0 ? "none" : string.Join(", ", errors.Select(static e => e.Code));

        logger.LogCachePurgeFailed(batchIndex + 1, totalBatches, response.StatusCode, errorCodes, cfRay);

        throw new CloudflareApiException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Cloudflare cache purge request {batchIndex + 1} of {totalBatches} failed with status {(int)response.StatusCode} ({response.StatusCode}) and error codes {errorCodes}; {batchIndex} earlier request(s) succeeded."
            )
        )
        {
            StatusCode = response.StatusCode,
            Errors = errors,
            CfRay = cfRay,
            RetryAfter = GetRetryAfter(response.Headers.RetryAfter, timeProvider.GetUtcNow()),
            CompletedBatchCount = batchIndex,
            TotalBatchCount = totalBatches,
        };
    }

    private static async Task<CloudflareApiEnvelope?> _ReadEnvelopeAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await response
                .Content.ReadFromJsonAsync(
                    CloudflareJsonSerializerContext.Default.CloudflareApiEnvelope,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // A proxy error page, an unknown Content-Type charset, or an empty body: the status code alone then decides,
            // and the body is never logged.
            return null;
        }
    }
}
