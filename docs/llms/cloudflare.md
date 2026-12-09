---
domain: Cloudflare
packages: Cloudflare
---

# Cloudflare

> Name Cloudflare's request and response headers, tell a Cloudflare edge address from any other, and purge a zone's cache by URL, tag, prefix, host, or everything.

## Orientation

`Headless.Cloudflare` is one package with no ASP.NET Core dependency, so a worker or console host can use it. It holds three independent features:

| Feature | Public API | Register with | Network calls |
| --- | --- | --- | --- |
| Header names | `CloudflareHeaders` constants | Nothing | None |
| Edge IP ranges | `ICloudflareIpRangeProvider`, `CloudflareIpRanges` | `cf.UseIpRanges(…)` | None by default. With `EnableBackgroundRefresh`, a GET to Cloudflare's `ips` endpoint at start and then every `RefreshInterval` |
| Cache purge | `ICloudflareCachePurger`, `ICloudflareCachePurgerProvider` | `cf.UseCachePurge(…)`, `cf.AddNamedZone(name, …)` | One POST to `zones/{ZoneId}/purge_cache` per batch of 30 entries |

```csharp
builder.Services.AddHeadlessCloudflare(cf =>
{
    cf.UseIpRanges();
    cf.UseCachePurge(builder.Configuration.GetSection("Cloudflare:CachePurge"));
});
```

**Verify:** the host starts. A malformed `ZoneId`, an empty `ApiToken`, or a plain-HTTP `ApiBaseUrl` that is not loopback fails startup with an `OptionsValidationException`.

## Agent Rules

- Call `AddHeadlessCloudflare` once, and select at least one feature in it. A second call, or a call that selects nothing, throws `InvalidOperationException` at registration. Selecting the same feature or zone name twice throws too.
- Register `UseIpRanges` only on hosts that check edge addresses. A purge-only worker calls `UseCachePurge` alone and gets no IP range provider and no refresh service.
- Trust a `CF-Connecting-IP`, `CF-IPCountry`, or other `CloudflareHeaders` request header only after `ICloudflareIpRangeProvider.IsCloudflareIp(connection remote address)` returns `true`. Any client that reaches the origin directly can send those headers.
- Pass the socket's remote address to `IsCloudflareIp`, not an address read from a forwarded header. An IPv4 address mapped to IPv6 (`::ffff:104.16.0.1`), as a dual-stack socket reports it, is checked as its IPv4 address.
- Leave `EnableBackgroundRefresh` off on a host without internet egress or in tests. The compiled-in ranges serve from the first call either way. Turn it on for long-running origins that must follow a Cloudflare range change without a package update.
- Store `ApiToken` in a secret store, never in committed configuration. Give the token only the `Zone > Cache Purge` permission on the zones it purges.
- Treat `ZoneId` as the 32-character lowercase hex ID from the zone's Overview page, not the domain name. Any other value fails options validation at startup.
- Inject `ICloudflareCachePurger` for the default zone. Inject `ICloudflareCachePurgerProvider` and call `GetPurger(name)` for a zone added with `AddNamedZone`. The provider returns named zones only, never the default zone.
- Catch `CloudflareApiException` around a purge for Cloudflare API rejections, and handle transport or resilience failures (`HttpRequestException`, timeout, circuit breaker) as transient outages. A failed batch stops the call; batches before it are already purged, so retrying the whole call purges them again, which is harmless.
- Do not wrap a purge in your own retry for a 429 with a long `Retry-After`. The purger already retries transient failures whose `Retry-After` is at most 5 seconds; a longer wait surfaces as `CloudflareApiException.RetryAfter` so the caller can schedule the retry, for example as a job.

---

## Headless.Cloudflare

Cloudflare header names, edge IP range checks, and zone cache purge for any host behind Cloudflare.

### Setup

```bash
dotnet add package Headless.Cloudflare
```

Register the features the host uses with `AddHeadlessCloudflare`, as [Orientation](#orientation) shows. The sections below cover each feature.

### Read Cloudflare headers

Use the `CloudflareHeaders` constants instead of string literals:

```csharp
var country = request.Headers[CloudflareHeaders.IpCountry].ToString();
var ray = request.Headers[CloudflareHeaders.Ray].ToString();
```

`CloudflareHeaders` also names the response headers Cloudflare reads from the origin: `CloudflareCdnCacheControl`, `CdnCacheControl`, and `CacheTag`. Set `Cache-Tag` on a response to purge it later with `PurgeTagsAsync`.

### Check edge addresses

```csharp
builder.Services.AddHeadlessCloudflare(cf => cf.UseIpRanges());
```

```csharp
public sealed class VisitorAddressReader(ICloudflareIpRangeProvider ranges)
{
    public IPAddress? Read(IPAddress remoteAddress, string? connectingIp)
    {
        if (!ranges.IsCloudflareIp(remoteAddress))
        {
            return remoteAddress;
        }

        return IPAddress.TryParse(connectingIp, out var visitor) ? visitor : remoteAddress;
    }
}
```

`ICloudflareIpRangeProvider` is a thread-safe singleton. `IsCloudflareIp` reads an in-memory snapshot and does no I/O. `Current` returns that snapshot: `IPv4Networks`, `IPv6Networks`, and `RefreshedAt`, which is `null` for the compiled-in ranges.

The compiled-in snapshot holds Cloudflare's 15 IPv4 and 7 IPv6 published ranges. It never includes the JD Cloud ranges of Cloudflare's China Network.

**Verify:** `IsCloudflareIp(IPAddress.Parse("104.16.0.1"))` returns `true` and `IsCloudflareIp(IPAddress.Parse("8.8.8.8"))` returns `false`.

#### Refresh the ranges in the background

```csharp
builder.Services.AddHeadlessCloudflare(cf =>
    cf.UseIpRanges(options =>
    {
        options.EnableBackgroundRefresh = true;
    })
);
```

| Option | Default | Effect |
| --- | --- | --- |
| `EnableBackgroundRefresh` | `false` | Fetch Cloudflare's list after the host starts, then every `RefreshInterval`. Startup does not wait for the first fetch. |
| `RefreshInterval` | 24 hours | Wait after a successful refresh (1 hour to 30 days). |
| `RetryDelay` | 15 minutes | Wait after a failed or rejected refresh (1 minute to 7 days). The last good ranges stay in use. |
| `IncludeJdCloudRanges` | `false` | Also trust the `jdcloud_cidrs` ranges. Takes effect only with the refresh on. |
| `ApiBaseUrl` | `https://api.cloudflare.com/client/v4/` | Base URL of the `ips` endpoint. HTTP is accepted only for a loopback test server. |

The refresh needs no API token. It replaces the whole snapshot at once, and only when the published list passes every check: `success` is `true`, both lists are non-empty, every entry is a network address in CIDR notation of the list's address family, no IPv4 network is wider than `/8` and no IPv6 network wider than `/16`, no network overlaps a private, loopback, link-local, documentation, or multicast range, and the list holds at most 4096 networks. A failed check keeps the current ranges. The refresh waits on the registered `TimeProvider`, so a test advances a fake clock to drive it.

**Verify:** the log shows `[Cloudflare] IP ranges refreshed: 15 IPv4 and 7 IPv6 networks` (event ID 1) after start, and `Current.RefreshedAt` is no longer `null`. A rejected or failed fetch logs a warning (event ID 2 or 3) with the retry delay.

### Purge cache

```csharp
builder.Services.AddHeadlessCloudflare(cf =>
    cf.UseCachePurge(options =>
    {
        options.ZoneId = builder.Configuration["Cloudflare:ZoneId"]!;
        options.ApiToken = builder.Configuration["Cloudflare:ApiToken"]!;
    })
);
```

```csharp
public sealed class ProductCacheInvalidator(ICloudflareCachePurger purger)
{
    public Task OnProductChangedAsync(string productId, CancellationToken cancellationToken) =>
        purger.PurgeTagsAsync([$"product-{productId}"], cancellationToken);
}
```

| Method | Input | Rules checked before any request |
| --- | --- | --- |
| `PurgeUrlsAsync` | URLs | Absolute `http` or `https` |
| `PurgeFilesAsync` | `CloudflarePurgeFile` (URL plus the request headers its cache key uses) | Absolute `http` or `https` URL |
| `PurgeTagsAsync` | Cache tags | Not blank, no comma, at most 1024 characters |
| `PurgePrefixesAsync` | `host/path` prefixes, such as `www.example.com/images` | No scheme, query, fragment, whitespace, or leading `/` |
| `PurgeHostsAsync` | Host names | A DNS host name |
| `PurgeEverythingAsync` | None | None |

Every method checks the whole input first. An invalid or `null` entry throws `ArgumentException` naming its index, and nothing is purged. Duplicates are dropped: tags and hosts ignoring case, files by URL and headers. An empty input sends no request. The rest goes out in requests of at most 30 entries, one after another; cancellation is checked between requests.

| Option | Default | Rule |
| --- | --- | --- |
| `ZoneId` | none | Required. 32 lowercase hex characters |
| `ApiToken` | none | Required. No whitespace |
| `ApiBaseUrl` | `https://api.cloudflare.com/client/v4/` | HTTPS, or HTTP to a loopback test server |

**Verify:** a call to `PurgeUrlsAsync` with one URL on the zone completes without an exception. A token without the Cache Purge permission throws `CloudflareApiException` with `StatusCode` 403.

#### Purge several zones

```csharp
builder.Services.AddHeadlessCloudflare(cf =>
{
    cf.AddNamedZone("marketing", builder.Configuration.GetSection("Cloudflare:Zones:Marketing"));
    cf.AddNamedZone("docs", builder.Configuration.GetSection("Cloudflare:Zones:Docs"));
});
```

```csharp
public sealed class SiteCachePurger(ICloudflareCachePurgerProvider purgers)
{
    public Task PurgeSiteAsync(string site, CancellationToken cancellationToken) =>
        purgers.GetPurger(site).PurgeEverythingAsync(cancellationToken);
}
```

`GetPurger` throws `InvalidOperationException` for a name that was not added. `GetPurgerOrNull` returns `null` instead, and `RegisteredNames` lists the names. A named zone is also a keyed `ICloudflareCachePurger` service under its name. `UseCachePurge` and `AddNamedZone` combine in one call.

**Verify:** `ICloudflareCachePurgerProvider.RegisteredNames` lists every zone name you added.

#### Handle failures and retries

A purge request succeeds only when the HTTP status is 2xx and the body says `"success": true`. Any other HTTP response throws `CloudflareApiException` (transport, timeout, or circuit-breaker failures surface from the HTTP resilience pipeline, such as `HttpRequestException`, and also stop remaining batches):

| Property | Holds |
| --- | --- |
| `StatusCode` | The HTTP status, including 200 when the body says `"success": false` |
| `Errors` | Cloudflare's error codes and messages, empty when the body is not Cloudflare JSON |
| `CfRay` | The `CF-Ray` response header, for Cloudflare support |
| `RetryAfter` | The `Retry-After` wait, from seconds or an HTTP date, or `null` |
| `CompletedBatchCount` | Requests Cloudflare accepted before this one |
| `TotalBatchCount` | Requests the call needed |

The exception message carries the status and error codes, never a response body or the token. Each failure is also logged as a warning (event ID 4) with the batch number, status, error codes, and `CF-Ray`.

Before throwing, the purger retries transient failures (429, 5xx, timeouts, connection errors) up to 3 times with back-off capped at 5 seconds. A response whose `Retry-After` is longer than 5 seconds is not retried. Every attempt of one request together stops after 60 seconds.

```csharp
try
{
    await purger.PurgeUrlsAsync(urls, cancellationToken);
}
catch (CloudflareApiException e) when (e.StatusCode == HttpStatusCode.TooManyRequests)
{
    // Schedule the whole call again after e.RetryAfter; the e.CompletedBatchCount batches already purged are purged again harmlessly.
}
```

### Test

Point `ApiBaseUrl` at a loopback test server (`http://127.0.0.1:<port>/client/v4/`), or set a stub primary handler on every client with `services.ConfigureAll<HttpClientFactoryOptions>(…)`, and assert on the request path `zones/{ZoneId}/purge_cache`, the `Authorization: Bearer` header, and the JSON body. Keep `EnableBackgroundRefresh` off in tests unless the test drives the refresh: then register a fake `TimeProvider` and advance it past `RefreshInterval` or `RetryDelay`.
