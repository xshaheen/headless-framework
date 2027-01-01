---
domain: Cloudflare
packages: Cloudflare, Cloudflare.AspNetCore
---

# Cloudflare

> Name Cloudflare's request and response headers, tell a Cloudflare edge address from any other, purge a zone's cache by URL, tag, prefix, host, or everything, and, in an ASP.NET Core host, take the visitor's address and location from a verified Cloudflare request, set Cloudflare's cache headers, sign users in from Cloudflare Access tokens, and serve the visitor's location as `ICloudflareIpLocation`.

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

`Headless.Cloudflare.AspNetCore` adds the web host's side: `UseCloudflareProxy` on the same builder, the `app.UseCloudflareProxy()` middleware that verifies a request came through Cloudflare, the `Cloudflare-CDN-Cache-Control` and `Cache-Tag` response helpers, `UseCloudflareGeolocation`, which serves the verified visitor location as `ICloudflareIpLocation`, and `AddCloudflareAccess`, an ASP.NET Core authentication scheme for apps behind Cloudflare Zero Trust Access. See [Headless.Cloudflare.AspNetCore](#headlesscloudflareaspnetcore), [Request location](#request-location), [Cloudflare Access authentication](#cloudflare-access-authentication), and [Compose every feature on one host](#compose-every-feature-on-one-host).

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
- In an ASP.NET Core host behind Cloudflare, use `UseCloudflareProxy` instead of checking `IsCloudflareIp` by hand. Call `app.UseCloudflareProxy()` before `app.UseHeadless(options => options.UseForwardedHeaders = false)`; the other order, or leaving `UseForwardedHeaders` on, throws `InvalidOperationException` at startup.
- Unset `ForwardedHeaders_Enabled` and `ASPNETCORE_FORWARDEDHEADERS_ENABLED` on hosts that run `UseCloudflareProxy()`, or configure `OriginSecretHeader` and `OriginSecrets`. When `ForwardedHeaders_Enabled=true` (or `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`), ASP.NET Core processes `X-Forwarded-For` with cleared `KnownProxies` ahead of the pipeline, letting any direct client spoof a Cloudflare edge IP; `UseCloudflareProxy()` throws `InvalidOperationException` at startup when `OriginSecrets` is empty.
- Do not put `[CloudflareCacheControl]`, `[NoCloudflareCache]`, or `[CloudflareCacheTags]` on a Minimal API handler. They are MVC resource filters; Minimal API endpoints and groups use `.WithCloudflareCacheControl(...)`, `.WithNoCloudflareCache()`, and `.WithCloudflareCacheTags(...)`.
- Read Cloudflare data through `HttpContext.GetCloudflareRequest()` and check `IsFromCloudflare`, not through `CF-*` request headers. The middleware leaves an unverified request's headers in place, and any client can send them.
- Read the visitor's location through `ICloudflareIpLocation`, registered with `UseCloudflareGeolocation`, not through `CF-IPCountry` or `ICloudflareRequestFeature.Country`. It maps Cloudflare's `XX` (unknown) and `T1` (Tor) markers to no country, and reads Cloudflare's values only on a verified request.
- Register `UseCloudflareProxy` in the same `AddHeadlessCloudflare` call as `UseCloudflareGeolocation` (omitting it throws `InvalidOperationException`), and call `app.UseCloudflareProxy()` in the pipeline. Without the middleware, no request is verified and `IIpGeolocator` locates the socket peer (the Cloudflare edge behind Cloudflare).
- Set an origin secret (`OriginSecretHeader` and `OriginSecrets`) whenever the origin is reachable from outside Cloudflare. Cloudflare's addresses are shared by every Cloudflare customer, so the address check alone proves only that some Cloudflare zone sent the request, not yours.
- Leave `TrustTrueClientIpHeader` off unless the zone has Cloudflare's Enterprise "True-Client-IP Header" setting on. Otherwise the header is whatever the client sent.
- Authenticate users of an app behind Cloudflare Access with `AddCloudflareAccess` on the `AuthenticationBuilder`, never by reading `Cf-Access-Authenticated-User-Email` or decoding `Cf-Access-Jwt-Assertion` without checking its signature. Any client that reaches the origin directly can send both headers.
- Require `identity_type` = `user` in every policy meant for people when `AllowServiceTokens` is on. A service token authenticates with `identity_type` = `service_token` and passes a policy that only asks for an authenticated user.
- Protect every browser-reachable state-changing endpoint behind Cloudflare Access with antiforgery tokens or a `Sec-Fetch-Site` check. Cloudflare's edge copies the browser's `CF_Authorization` cookie into `Cf-Access-Jwt-Assertion` on every request, a cross-site one included, so the scheme behaves like cookie authentication whatever `AllowCookieFallback` says.
- Do not wrap a purge in your own retry for a 429 with a long `Retry-After`. The purger already retries transient failures whose `Retry-After` is at most 5 seconds; a longer wait surfaces as `CloudflareApiException.RetryAfter` so the caller can schedule the retry. A job or a message consumer that lets the exception escape waits that long by itself, up to the `maxDelay` of its failure policy.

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

`UseIpRanges()` binds `Headless:Cloudflare:IpRanges` (`CloudflareIpRangeOptions.SectionPath`) when `IConfiguration` is registered, or keeps the compiled-in defaults; `UseCachePurge()` binds `Headless:Cloudflare:CachePurge` (`CloudflareCachePurgerOptions.SectionPath`), and `AddNamedZone(name)` binds `Headless:Cloudflare:CachePurge:{name}` in isolation. `Headless.Cloudflare` ships a generated `ConfigurationSchema.json` for both sections; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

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

The refresh needs no API token. It replaces the whole snapshot at once, and only when the published list passes every check: `success` is `true`, both IPv4 and IPv6 lists are non-empty (and `jdcloud_cidrs` is non-empty when `IncludeJdCloudRanges` is enabled), every entry is a network address in CIDR notation of the list's address family, no IPv4 network is wider than `/8` and no IPv6 network wider than `/16`, no network overlaps a private, loopback, link-local, documentation, or multicast range, and the list holds at most 4096 networks. A failed check keeps the current ranges. The refresh waits on the registered `TimeProvider`, so a test advances a fake clock to drive it.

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

---

## Headless.Cloudflare.AspNetCore

Use this package in an ASP.NET Core host that Cloudflare proxies. It verifies that a request came through Cloudflare, then gives every later step the visitor's address and scheme, and the request's Ray ID and location through `ICloudflareRequestFeature`. It can refuse every request that did not come through Cloudflare (Origin Lock), tag spans and log entries with the Ray ID, and write Cloudflare's cache headers.

### Setup

```csharp
builder.Services.AddHeadlessCloudflare(cf =>
    cf.UseCloudflareProxy(builder.Configuration.GetSection("Cloudflare:Proxy")));

builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddCloudflareInstrumentation());

var app = builder.Build();
app.UseCloudflareProxy();
app.UseHeadless(options => options.UseForwardedHeaders = false);
```

```json
{
  "Cloudflare": {
    "Proxy": {
      "RejectUnverifiedRequests": true,
      "OriginSecretHeader": "X-Origin-Secret",
      "OriginSecrets": ["<at least 32 bytes, from a secret store>"]
    }
  }
}
```

- `UseCloudflareProxy` takes the overloads every provider takes: none, `IConfiguration`, `Action<CloudflareProxyOptions>`, and `Action<CloudflareProxyOptions, IServiceProvider>`. It registers the compiled-in edge ranges when the app does not call `UseIpRanges`, before or after it. A second call throws `InvalidOperationException`.
- `app.UseCloudflareProxy()` throws `InvalidOperationException` when `UseHeadless()` already ran, or when `UseCloudflareProxy` was not called on the builder. A second call adds nothing.
- `UseHeadless()` throws `InvalidOperationException` after `app.UseCloudflareProxy()` unless `UseForwardedHeaders` is `false`, because a second forwarded-headers pass would accept a client's own `X-Forwarded-For` entry.
- `AddCloudflareInstrumentation()` copies the `headless.cloudflare.ray_id` and `headless.cloudflare.colo` tags (`CloudflareTelemetry.RayIdTag`, `ColoTag`) from the request span to every span started under it in the process.

**Verify:** a request through Cloudflare to an endpoint that returns `context.GetCloudflareRequest()` shows `IsFromCloudflare: true` and the Ray ID that the response's `CF-Ray` header carries. `curl -H "CF-Connecting-IP: 203.0.113.7" http://<origin-ip>/` sent straight to the origin shows `IsFromCloudflare: false` and the caller's own address, or a 403 under Origin Lock.

### Choose a topology

The middleware trusts the socket peer, never a forwarded header, so match the options to what sits between Cloudflare and the app:

| Topology | Peer the app sees | Options |
| --- | --- | --- |
| A. Cloudflare connects to the app (a public origin address) | A Cloudflare edge address | Defaults. Add `RejectUnverifiedRequests` and an origin secret so traffic that skips Cloudflare is refused. |
| B. Cloudflare connects to a load balancer or reverse proxy that appends to `X-Forwarded-For` and keeps the `CF-*` headers | The load balancer's address (rewritten to the Cloudflare edge by `UseForwardedHeaders`) | Call `app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = 1, KnownProxies = { <LB> } })` before `app.UseCloudflareProxy()` and `app.UseHeadless(o => o.UseForwardedHeaders = false)`. |
| C. Cloudflare Tunnel (`cloudflared`) on the same host or as a sidecar | Loopback | `TrustLoopbackProxy = true`. With no public origin address, Origin Lock is optional; an origin secret still keeps other local processes out. |

In topology B, pin `ForwardedHeaders` strictly to `ForwardedHeaders.XForwardedFor` (never `XForwardedHost`, which enables Host header poisoning) with `ForwardLimit = 1` and `KnownProxies` / `KnownIPNetworks` pinned to the load balancer. That strips only the load balancer's hop so `UseCloudflareProxy()` sees the Cloudflare edge address and verifies it against Cloudflare's ranges. Use `AdditionalTrustedProxies` (paired with an origin secret) only as a fallback when a load balancer does not append `X-Forwarded-For`.

### Verification and Origin Lock

- A request is verified when its peer is a Cloudflare edge address, an `AdditionalTrustedProxies` network, or loopback under `TrustLoopbackProxy`, and, when `OriginSecrets` is set, it carries exactly one `OriginSecretHeader` value equal to one of them. The peer check and the secret are both required.
- An IPv4 peer that a dual-stack socket reports as `::ffff:a.b.c.d`, and a `CF-Connecting-IP` in that form, are read as the IPv4 address.
- The middleware removes `OriginSecretHeader` from every request, verified or not, so later code and request logs never see the secret.
- A verified request gets its `RemoteIpAddress` from `CF-Connecting-IP`, its scheme from `CF-Visitor` (strictly `http` or `https`), and an `ICloudflareRequestFeature` with `RayId`, `Colo` (the data center, split from a sanitized, 64-character-capped `CF-Ray`), `Country`, `City`, `Region`, `RegionCode`, `PostalCode`, `Latitude`, `Longitude` (parsed in the invariant culture; `null` when malformed, not finite, or outside -90 to 90 and -180 to 180), `Timezone`, and `IsTorExitNode` (country `T1`). `CF-IPCountry` follows the zone's IP Geolocation setting; the other location headers arrive only when its "Add visitor location headers" Managed Transform is on.
- An unverified request keeps its peer address and scheme, and its feature has `IsFromCloudflare = false` and no other value. When a trusted Cloudflare peer arrives with a missing or mismatched origin secret, a Warning entry is logged (without secret material) so broken secret rotations stand out from scanner traffic.
- With `RejectUnverifiedRequests = true`, an unverified request gets a 403 `application/problem+json` response with `Cache-Control: no-store`, and an Information log entry (for untrusted peers). `ExcludedPaths` (default `/health` and `/alive`, matched by whole segment and case-insensitively) and peers in `BypassNetworks` pass unverified, so a platform's health probe still reaches the app. Setting an empty `ExcludedPaths` list excludes nothing and requires the `Action<CloudflareProxyOptions>` overload (an empty JSON array in `IConfiguration` binds to `null`, which uses the defaults).
- Options are validated at startup: a secret under 32 UTF-8 bytes, a header without secrets (or the reverse), an excluded path without a leading `/`, equal to `/`, ending with `/`, or containing `//`, whitespace, `?`, or `#`, a CIDR entry with host bits set (`10.0.0.1/8`), and `0.0.0.0/0` or `::/0` each fail the start with `OptionsValidationException`.

### Origin secrets

Create a Cloudflare Transform Rule (Modify Request Header) that sets `OriginSecretHeader` to the secret on every request to the zone, and put the same value in `OriginSecrets`.

- Give each zone and each environment its own secret. One secret shared across zones lets any of them pass as the others, including a zone another tenant controls in a Cloudflare for SaaS setup.
- Rotate without downtime: add the new secret to `OriginSecrets`, deploy, switch the Transform Rule to it, then remove the old one.
- Keep the secrets in a secret store, never in committed configuration.

### Logs

When the host enables log enrichment (`AddHeadlessLogging()` does), every entry written during a verified request carries `CfRay` and `CfColo`. Set `EnableLogEnrichment = false` to turn them off. With `UseRayIdAsCorrelationId = true`, a verified request with no `CorrelationId` request header logs its Ray ID as `CorrelationId`, so a support ticket that quotes a Cloudflare error page's Ray ID finds the request's entries.

### Edge cache headers

Use the Cloudflare helpers when Cloudflare should cache a response, or purge it by tag later. `Cloudflare-CDN-Cache-Control` applies only at Cloudflare and wins there over `CDN-Cache-Control` and `Cache-Control`; browsers never see it as a caching rule, so `UseHeadless()`'s `no-store` fallback for browsers still applies. Cloudflare caches a dynamic response only when a Cache Rule marks it eligible for cache.

```csharp
var catalog = app.MapGroup("/catalog")
    .WithCloudflareCacheControl(new CdnCacheControlOptions { MaxAge = TimeSpan.FromMinutes(10) })
    .WithCloudflareCacheTags("catalog");

catalog.MapGet("/products/{id}", (HttpContext context, int id) =>
{
    context.AddCloudflareCacheTags($"product-{id}");
    return GetProduct(id);
});
catalog.MapGet("/cart", GetCart).WithNoCloudflareCache();

[CloudflareCacheControl(600), CloudflareCacheTags("catalog")]
public sealed class ProductsController : ControllerBase { }
```

- Settings follow the `CdnCacheControlOptions` rules in [CDN caching](api.md#cdn-caching): the innermost setting wins, lifetimes go out only on a `GET` or `HEAD` 2xx response, and a response that sets a cookie, belongs to a signed-in user (unless `AllowAuthenticated`), or is marked `private` or `no-store` gets `Cloudflare-CDN-Cache-Control: no-store` (including tags-only endpoints). `[NoCloudflareCache]` runs ahead of other MVC authorization filters so short-circuited authorization responses still carry `Cloudflare-CDN-Cache-Control: no-store`. When `app.UseCloudflareProxy()` is outermost in the pipeline, it also catches `Set-Cookie` headers added during `Response.OnStarting` by inner middleware (such as session middleware), replacing public directives with `no-store` and stripping `Cache-Tag`; avoid cookie-writing middleware registered *outside* `UseCloudflareProxy()` on cached routes.
- Tags add up across the group, endpoint, controller, action, and the request's own `AddCloudflareCacheTags()`, each written once whatever its case. `Cache-Tag` goes out only on a response Cloudflare may share. Purge them with `ICloudflareCachePurger.PurgeTagsAsync`.
- A tag is printable ASCII with no space or comma. Any other tag throws `ArgumentException` where it is declared. When the tags pass Cloudflare's 16 KB `Cache-Tag` limit, `AddCloudflareCacheTags()` throws, and tags declared on endpoints make the response go out with `Cloudflare-CDN-Cache-Control: no-store` and no tags, because Cloudflare would cache it untagged and no tag purge could reach it.
- Cloudflare keys its cache by URL. Do not cache a response that varies by tenant, by `Accept-Language` or another request culture, or by any other header, unless the zone's cache key includes that input (a tenant host name, a culture route segment). Otherwise one tenant's or locale's response reaches every caller.

**Verify:** `curl -sI https://<host>/catalog/products/1` through Cloudflare shows `CF-Cache-Status: MISS` and then `HIT` on the second call. Sent to the origin, the response shows `Cloudflare-CDN-Cache-Control: max-age=600` and `Cache-Tag: catalog,product-1`. Cloudflare removes `Cache-Tag` before the response reaches the visitor.

### Request location

Use `UseCloudflareGeolocation` to inject the visitor's location as `ICloudflareIpLocation` (returning `IpLocation?` from `Headless.IpGeolocation`). It reads the location Cloudflare added to a verified request and, when the host also registers an `IIpGeolocator` (MaxMind, see [IP Geolocation](ip-geolocation.md)), fills or replaces it as `FallbackMode` says.

```csharp
builder.Services.AddHeadlessIpGeolocation(geo => geo.UseMaxMind(builder.Configuration.GetSection("MaxMind")));
builder.Services.AddHeadlessCloudflare(cf => cf
    .UseCloudflareProxy(builder.Configuration.GetSection("Cloudflare:Proxy"))
    .UseCloudflareGeolocation(options => options.FallbackMode = CloudflareGeolocationFallbackMode.EnrichWithGeolocator));

app.MapGet("/region", (ICloudflareIpLocation location) => Results.Ok(location.Current));
```

- `UseCloudflareGeolocation` takes the overloads every provider takes: none (binds `Headless:Cloudflare:Geolocation` / `CloudflareGeolocationOptions.SectionPath` when `IConfiguration` is registered, or uses defaults), `IConfiguration`, `Action<CloudflareGeolocationOptions>`, and `Action<CloudflareGeolocationOptions, IServiceProvider>`. Similarly, `UseCloudflareProxy()` binds `Headless:Cloudflare:Proxy` (`CloudflareProxyOptions.SectionPath`) when `IConfiguration` is registered. `Headless.Cloudflare.AspNetCore` ships a generated `ConfigurationSchema.json` covering `Headless:Cloudflare:Proxy`, `Headless:Cloudflare:Geolocation`, and `Headless:Cloudflare:Access`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion). It requires `UseCloudflareProxy` in the same `AddHeadlessCloudflare` call (in either order; omitting it throws `InvalidOperationException`) and registers `ICloudflareIpLocation` as a scoped service, replacing any earlier registration. A second call throws `InvalidOperationException`. An undefined `FallbackMode` fails startup with `OptionsValidationException`.
- Turn on the zone's "Add visitor location headers" Managed Transform for the city, region, postal code, coordinates, and time zone. Without it, Cloudflare sends only `CF-IPCountry`.
- Cloudflare's `Region` becomes `IpLocation.SubdivisionName`, and `RegionCode` becomes `SubdivisionCode`. Cloudflare sends no country name, accuracy radius, or autonomous system. A latitude without a valid longitude, or the reverse, gives no coordinates.

| `FallbackMode` | Verified request with a location | Verified request without one, or unverified | Calls `IIpGeolocator` |
| --- | --- | --- | --- |
| `CloudflareOnly` | Cloudflare's values | `null` | Never |
| `FallbackWhenUnavailable` | Cloudflare's values | The geolocator's location | Only when Cloudflare has none |
| `EnrichWithGeolocator` (default) | Cloudflare's values, enriched from the geolocator without mixing places | The geolocator's location | On every request it is read |

- `CF-IPCountry: XX` (unknown) and `T1` (Tor exit node) give `CountryCode = null`, never the marker. Other country codes are normalized to upper-case ISO 3166-1 alpha-2. `T1` also sets `ICloudflareRequestFeature.IsTorExitNode`.
- For a Tor exit node, in every mode, the geolocator adds only `AutonomousSystemNumber` and `AutonomousSystemOrganization`, never a country, city, or coordinates: its database locates the exit relay, not the visitor.
- Under `EnrichWithGeolocator`, when Cloudflare and the geolocator name different countries (compared without case) or Cloudflare sent a place without a country (such as `XX` with a city), the geolocator adds only the two autonomous system values. When both agree on the country and Cloudflare sent any sub-country place detail (city, subdivision, postal code, or coordinates), Cloudflare's place details stay intact and the geolocator adds only `CountryName`, `TimeZone` (when absent), and the two autonomous system values, so sub-country places are never mixed. When Cloudflare sent only a matching country (such as without the Managed Transform), the geolocator fills the remaining place fields and coordinates as one point.
- An unverified request never reads its `CF-*` headers. The geolocator looks up the socket peer, its IPv4 form when a dual-stack socket reports `::ffff:a.b.c.d`.
- `Current` is `null` outside an HTTP request, and when every value would be empty. Within a request it is computed once per client address, so a read in middleware that runs before `app.UseCloudflareProxy()` does not decide the location the endpoint reads.

**Verify:** through Cloudflare, `GET /region` returns the visitor's `countryCode`, and with `EnrichWithGeolocator` and MaxMind registered, also `autonomousSystemNumber`. `curl -H "CF-IPCountry: US" http://<origin-ip>/region` sent straight to the origin returns the MaxMind location of the caller's own address, or `null` under `CloudflareOnly`.

### Cloudflare Access authentication

Use `AddCloudflareAccess` when Cloudflare Zero Trust Access protects the app's hostname. Access signs the user in at the edge and sends every request on with a signed token in `Cf-Access-Jwt-Assertion`. The scheme checks that token and turns it into the request's user. It needs no `UseCloudflareProxy()`, because the token's signature, not the peer address, proves where it came from.

```csharp
builder.Services
    .AddAuthentication(CloudflareAccessDefaults.AuthenticationScheme)
    .AddCloudflareAccess(builder.Configuration.GetSection("Cloudflare:Access"));

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("people", policy => policy
        .AddAuthenticationSchemes(CloudflareAccessDefaults.AuthenticationScheme)
        .RequireClaim(CloudflareAccessDefaults.IdentityTypeClaimType, CloudflareAccessDefaults.UserIdentityType));

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
```

```json
{
  "Cloudflare": {
    "Access": {
      "TeamDomain": "myteam.cloudflareaccess.com",
      "AllowedAudiences": ["<the application's AUD tag>"]
    }
  }
}
```

- `AddCloudflareAccess()` binds `Headless:Cloudflare:Access` (`CloudflareAccessOptions.SectionPath`) for the default scheme, and `AddCloudflareAccess(authenticationScheme[, displayName])` binds `Headless:Cloudflare:Access:{authenticationScheme}` in isolation. Overloads taking `Action<CloudflareAccessOptions>` or `IConfiguration`, each with an optional scheme name and display name, bind from code or a custom section. The default scheme name is `CloudflareAccessDefaults.AuthenticationScheme` (`CloudflareAccess`). Register one scheme per Zero Trust team; each scheme keeps its own signing keys.
- Take `TeamDomain` from the Zero Trust dashboard's settings, and each AUD tag from the Access application's Overview page.

**Verify:** a request through Cloudflare to an endpoint that returns `User.Identity.Name` shows the signed-in email. `curl -H "Cf-Access-Jwt-Assertion: x" https://<origin>/<endpoint that requires the scheme>` sent straight to the origin gets `401`. A wrong `TeamDomain` or an empty `AllowedAudiences` fails startup with `OptionsValidationException`.

#### Options

| Option | Default | Description |
| --- | --- | --- |
| `TeamDomain` | required | Lower-case host name of the team, such as `myteam.cloudflareaccess.com`. A scheme, port, path, user information, IP address, or upper-case letter fails startup. Tokens must be issued by `https://{TeamDomain}`. |
| `AllowedAudiences` | required | AUD tags of the Access applications whose tokens the scheme accepts. A token must carry one of them. |
| `AllowServiceTokens` | `false` | Whether an Access service token authenticates. Off, a service token gets `401`. |
| `AllowCookieFallback` | `false` | Whether to read the `CF_Authorization` cookie when the header is absent. The edge always sends the header, so only a request that bypassed the edge needs it. The header wins when both are present. |
| `MaxTokenLength` | 16384 | Longest token read, in characters. A longer one gets `401` before it is parsed. At most 262144. |
| `MetadataAddress` | `https://{TeamDomain}/cdn-cgi/access/certs` | Where the signing keys are fetched. Set it only in tests. It must be `https`, or `http` on a loopback host. |
| `JwksAutomaticRefreshInterval` | 12 hours | How long fetched keys are used before they are fetched again. Between 5 minutes and 30 days. |
| `JwksRefreshCooldown` | 30 seconds | Shortest time between two key fetches, successful or not. Between 1 second and 1 hour, and at most `JwksAutomaticRefreshInterval`. |
| `ClockSkew` | 2 minutes | How far past its expiry a token is still accepted. At most 15 minutes. |
| `NameClaimType` | `ClaimTypes.Name` | Claim type the identity's name is written as. |
| `RoleClaimType` | `ClaimTypes.Role` | Claim type `IsInRole` reads. Access tokens carry no roles; add them in an `IClaimsTransformation`. |

#### Behavior

- A request with no token gets no result, so another scheme may still authenticate it. A request with an invalid token fails, and is never treated as anonymous: an endpoint whose policy lists only this scheme answers `401`.
- A token authenticates only when it is signed with `RS256` or `ES256` by one of the team's current keys, was issued by `https://{TeamDomain}` for one of `AllowedAudiences`, has not expired and is not before `nbf` on the host's registered `TimeProvider`, and has `type` = `app`. Two `Cf-Access-Jwt-Assertion` headers (or two `CF_Authorization` cookies, compared case-insensitively, under `AllowCookieFallback`) get `401`.
- A person's token (a non-empty `sub`) authenticates with `ClaimTypes.NameIdentifier` = `sub`, `ClaimTypes.Email` = `email`, a name of `email` (or `sub` when the token has no email), `country` when the token has one, and `identity_type` = `user`.
- A service token (an empty `sub` and a `common_name`, the token's Client ID) authenticates only under `AllowServiceTokens`, with `ClaimTypes.NameIdentifier` and the name set to `common_name`, and `identity_type` = `service_token`. A token with neither `sub` nor `common_name` gets `401`.
- The scheme fetches the keys on the first token, again after `JwksAutomaticRefreshInterval`, and at once when a token names a key it does not have (a key rotation), at most once per `JwksRefreshCooldown`. Concurrent requests share one fetch, and a single caller aborting its request does not cancel the shared fetch or reset the cooldown. A token that fails any check needing no key (length, format, algorithm, issuer, audience, expiry, `nbf`, `type`, or a missing identity / disabled service token) fails before any fetch; a token built with the right issuer and audience can trigger at most one fetch per `JwksRefreshCooldown`. A failed fetch keeps the last keys; with none ever fetched, every token gets `401`.
- The keys come through a named `HttpClient` with the standard resilience pipeline for safe reads.
- The scheme logs a rejected token at Information with a fixed reason, never the token, email, or name.

#### Cross-site requests

Cloudflare's edge copies a browser's `CF_Authorization` cookie into `Cf-Access-Jwt-Assertion` on every request to the application, so a page on another site that makes the browser send a request to the app sends it authenticated. `AllowCookieFallback = false` does not change that. On every browser-reachable endpoint that changes state:

- Validate an antiforgery token (`app.UseAntiforgery()` with forms, or a request header the page sets), or refuse a request whose `Sec-Fetch-Site` is present and not `same-origin`.
- Set the Access application's cookie `SameSite` attribute to `Lax` or `Strict` in its settings.

The dashboard shell already requires an `X-Requested-With` header on every state-changing request.

#### Sign in to the dashboard with Cloudflare Access

`Headless.Dashboard` host mode works over the Access scheme. The dashboard signs the user in from the Access token alone, with no sign-in page of its own.

```csharp
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("dashboard-view", policy => policy
        .AddAuthenticationSchemes(CloudflareAccessDefaults.AuthenticationScheme)
        .RequireClaim(CloudflareAccessDefaults.IdentityTypeClaimType, CloudflareAccessDefaults.UserIdentityType))
    .AddPolicy("dashboard-operate", policy => policy
        .AddAuthenticationSchemes(CloudflareAccessDefaults.AuthenticationScheme)
        .RequireClaim(CloudflareAccessDefaults.IdentityTypeClaimType, CloudflareAccessDefaults.UserIdentityType)
        .RequireClaim(ClaimTypes.Email, "ops@example.com"));

builder.Services.AddHeadlessDashboard(dashboard => dashboard.WithHostAuthentication(host =>
{
    host.ViewPolicy = "dashboard-view";
    host.OperatePolicy = "dashboard-operate";
    host.RevalidationInterval = TimeSpan.FromMinutes(5);
    // Ends the dashboard session once the Access session ends or another user signs in.
    host.Revalidate = async (context, session) =>
    {
        var access = await context.AuthenticateAsync(CloudflareAccessDefaults.AuthenticationScheme);
        return access.Succeeded
            && access.Principal?.FindFirstValue(ClaimTypes.NameIdentifier) == session.FindFirstValue(ClaimTypes.NameIdentifier);
    };
}));

app.MapPost("/sign-out", async context =>
{
    await context.SignOutHeadlessDashboardAsync();
    context.Response.Redirect("/cdn-cgi/access/logout");
});
```

- List the Access scheme in both policies. The dashboard then authenticates that scheme for sign-in even when it is not the host's default.
- Require `identity_type` = `user` in both policies, so a service token never gets a dashboard session. A service token that fails the view policy gets `403` and no cookie.
- Set `Revalidate`. Without it, a dashboard session outlives the Access session for up to `SessionLifetime`.
- End the host's sign-out at `/cdn-cgi/access/logout`, which ends the Access session at the edge. Protect the sign-out endpoint as [Cross-site requests](#cross-site-requests) says.

**Verify:** through Cloudflare, `GET /headless/auth/sign-in` answers `302` with a `__Host-headless-dashboard-<application>` cookie, and `GET /headless/api/auth/info` with that cookie reports `authenticated: true`, the email as `name`, and `canOperate` from the operate policy.

#### Test the Access scheme

Register a `FakeTimeProvider` as `TimeProvider` and a stub key endpoint, then sign tokens with your own key:

- Serve `{"keys":[<the public JWK, with kid, kty, alg, use: "sig">]}` from a stub primary handler set on every client through `services.ConfigureAll<HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(b => { b.AdditionalHandlers.Clear(); b.PrimaryHandler = stub; }))`. Clearing the additional handlers removes the resilience retries, so a failing stub fails at once.
- Sign with `JsonWebTokenHandler.CreateToken` and an `RsaSecurityKey` or `ECDsaSecurityKey` whose `KeyId` matches the JWK, with `iss` = `https://{TeamDomain}`, `aud` = an allowed AUD tag, `type` = `app`, and `sub` and `email`. Set `IssuedAt`, `NotBefore`, and `Expires` from the fake clock, and set `SetDefaultTimesOnTokenCreation = false`, or the token carries wall-clock times.
- Send the token in `Cf-Access-Jwt-Assertion`, and advance the fake clock past the expiry to test expiry.

### Compose every feature on one host

Register the features in this order. Each part keeps its own rules from the sections above; only the order of the middleware is shared.

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.AddHeadless();

builder.Services.AddHeadlessIpGeolocation(geo => geo.UseMaxMind(builder.Configuration.GetSection("MaxMind")));
builder.Services.AddHeadlessCloudflare(cf => cf
    .UseCloudflareProxy(builder.Configuration.GetSection("Cloudflare:Proxy"))
    .UseCloudflareGeolocation());
builder.Services
    .AddAuthentication(CloudflareAccessDefaults.AuthenticationScheme)
    .AddCloudflareAccess(builder.Configuration.GetSection("Cloudflare:Access"));
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("dashboard-view", policy => policy
        .AddAuthenticationSchemes(CloudflareAccessDefaults.AuthenticationScheme)
        .RequireClaim(CloudflareAccessDefaults.IdentityTypeClaimType, CloudflareAccessDefaults.UserIdentityType));
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddCloudflareInstrumentation());
builder.Services.AddHeadlessDashboard(dashboard =>
    dashboard.WithHostAuthentication(host => host.ViewPolicy = "dashboard-view"));

var app = builder.Build();
app.UseCloudflareProxy();
app.UseHeadless(options => options.UseForwardedHeaders = false);
app.UseAuthentication();
app.UseAuthorization();
app.MapHeadlessEndpoints();
app.MapHeadlessDashboard();

app.MapGet("/me", (ClaimsPrincipal user, ICloudflareIpLocation location) =>
        Results.Ok(new { user.Identity?.Name, location.Current?.CountryCode }))
    .RequireAuthorization();
app.MapGet("/catalog", GetCatalog)
    .WithCloudflareCacheControl(new CdnCacheControlOptions { MaxAge = TimeSpan.FromMinutes(10) })
    .WithCloudflareCacheTags("catalog");

app.Run();
```

- `app.UseCloudflareProxy()` runs first, so `UseHeadless()`'s steps, authentication, the dashboard's `Secure` session cookie, and `ICloudflareIpLocation` all see the visitor's address and `https` scheme.
- `AddCloudflareInstrumentation()` adds to the tracer provider `AddHeadless()` builds; no second provider starts.

**Verify:** through Cloudflare, signed in to Access:

- `GET /me` answers 200 with your name and country. Its request span and every span under it carry `headless.cloudflare.ray_id`, its log entries carry `CfRay`, the Ray ID from the `CF-Ray` response header without its `-<colo>` suffix, and it goes out with `Cloudflare-CDN-Cache-Control: no-store` if it has edge cache settings, because it belongs to a signed-in user.
- `GET /catalog` without Access shows `Cloudflare-CDN-Cache-Control: max-age=600` and `Cache-Tag: catalog` at the origin.
- `GET /headless/auth/sign-in` answers 302 with a `__Host-headless-dashboard-<application>` cookie.
- `curl -H "CF-Connecting-IP: 1.2.3.4" -H "CF-IPCountry: US" http://<origin-ip>/catalog` sent straight to the origin is served with the caller's own address and location, and no `CfRay` in its log entries, or a 403 under Origin Lock.

### Test

Start the app on `TestServer` and send requests with `server.SendAsync(context => context.Connection.RemoteIpAddress = IPAddress.Parse("173.245.48.10"))` to act as a Cloudflare edge, or any other address to act as a direct client. `173.245.48.0/20` is in the compiled-in ranges, so no network call is needed. Assert on `context.GetCloudflareRequest()`, `context.Connection.RemoteIpAddress`, and the response status. To test `ICloudflareIpLocation`, register your own `IIpGeolocator` that answers from a fixed table, send the `CF-IPCountry` and other location headers from the edge address, and read `context.RequestServices.GetRequiredService<ICloudflareIpLocation>().Current` in the endpoint.
