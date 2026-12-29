---
domain: Rate Limiting
packages: RateLimiting, RateLimiting.Dashboard
---

# Rate Limiting

> Exact, cross-process attempt quotas for flows an attacker can drive for free, counted in `ICache` under pseudonymised keys.

## Orientation

Use `IAttemptLimiter` from `Headless.RateLimiting` to cap how often one subject may do one thing: send a verification code to a phone number, request a password reset for an email address, submit a PIN for a card. The subject is usually known before any account exists, so these budgets cannot hang off a user id.

The limiter uses fixed windows by default. Set `AttemptQuota.Lockout` for a window that starts on first use and locks for a full duration when spent. Every replica that shares one Redis cache shares one budget, and a restart does not hand anyone a fresh allowance.

For coarse per-request load shedding at the HTTP edge, use `Microsoft.AspNetCore.RateLimiting`. Its limiters are in-process, so their limits apply per replica. That is acceptable for load shedding and wrong for a quota that guards a secret. Put such a quota behind `IAttemptLimiter` in the handler.

The framework ships no edge limiter: which endpoints get which limits, and who counts as the caller, are application policy. It ships the pieces every application would otherwise rewrite: the 429 response (`UseHeadlessProblemDetails`), an IP partition key that groups an IPv6 host's /64 (`GetIpAddressPartition`), and health endpoints that are never limited. [HTTP edge limits](#http-edge-limits) shows the wiring.

## Agent Rules

- Register a shared cache provider with the limiter: `UseRedis`, or `UseHybrid` with `AddRedisTier`. `UseInMemory` counts per process, so N replicas admit N times the limit.
- Point the counters at a single-tier cache, an `IRemoteCache` or an `IInMemoryCache`. The host refuses to start when the selected cache is a hybrid. When the only Redis is a hybrid's named remote tier (`HybridCacheOptions.RemoteCacheName`), set `CacheName` to that instance.
- When the default cache evicts (`allkeys-lru`), does not persist, or is cleared by your code, set `CacheName` to a named instance that has none of these problems.
- Normalize the subject before calling `AcquireAsync`: lower-case emails, E.164 phone numbers, a canonical IP form. `"A@x.com"` and `"a@x.com"` are separate budgets.
- Keep personal data out of the purpose string. The purpose appears in the cache key in the clear; only the subject is pseudonymised.
- Acquire before the account lookup, so the response does not reveal whether an identifier exists.
- Call `ResetAsync` only after the guarded state change is committed, such as after a verification code is consumed. Resetting earlier lets a caller replay a half-finished verification without limit.
- Keep security quotas fail-closed. Use `AttemptAcquireOptions` with `FailOpen` only for load shedding when availability matters more than enforcing the limit.
- Pass the quota on every call. Read it from options or settings each time rather than caching an `AttemptQuota` for the process lifetime; a changed limit then applies on the next attempt unless a lockout is already active.
- Declare every purpose and its quota in `AttemptLimiterOptions.Purposes`, and read the quota from there when you acquire. An operator screen then lists the same purposes and quotas the flows enforce. When a quota changes while the host runs, register an `IAttemptPurposeCatalog` that serves the current quotas instead; options bind once.
- To inspect a budget, call `PeekAsync`, never `AcquireAsync`. `AcquireAsync` charges an attempt even when you only want to look.
- Expose `ResetAsync(purpose, subject, quota)` only behind operator authorization, and audit each call with the purpose and the fingerprint. It lifts brute-force protection for that subject until the window ends. In application flows, reset with `ResetAsync(attempt)` instead.
- To give operators that screen without writing one, add `dashboard.AddRateLimiting()` from `Headless.RateLimiting.Dashboard`; see [Headless.RateLimiting.Dashboard](#headlessratelimitingdashboard).
- Show or log a subject's `AttemptSubjectFingerprinter.Compute(purpose, subject)` result, never the subject. Do not reimplement the HMAC: the fingerprinter is the derivation the counter keys use.
- Load `SubjectKey` from a secret store. Rotating it starts every budget over.
- At the HTTP edge, call `options.UseHeadlessProblemDetails()` inside `AddRateLimiter`. Without it, a rejection is ASP.NET Core's default 503 with no `Retry-After` header and no `g:rate_limited` code.
- Place `app.UseRateLimiter()` after `UseAuthentication()`, so a partition can read claims, and before `UseAuthorization()`, `UseHeadlessTenancy()`, and `UseHeadlessHttpIdempotency()`, so unauthenticated floods and idempotent replays are counted. When the app calls `UseRouting()` itself, put the limiter after it; partitions keyed by endpoint metadata need the selected endpoint.
- Partition anonymous callers with `HttpContext.GetIpAddressPartition()`, not `RemoteIpAddress` or `GetIpAddress()`. A raw IPv6 address gives one host a fresh budget per address in its /64.
- Map your own probe endpoints with `.DisableRateLimiting()`. `MapHeadlessEndpoints()` already does this for `/health` and `/alive`.
- Put the limit values in the partition key when limits can change at runtime. ASP.NET Core caches one limiter per key, so a key without them keeps enforcing the old limit.

## Core Concepts

### Purpose, subject, and quota

A **purpose** names the protected flow (`"otp-delivery"`, `"password-reset:email"`). Purposes keep separate counters even when they share a quota, so spending one flow's budget never locks the caller out of another.

A **subject** is whoever the budget belongs to: a phone number, email address, IP address, card id, or account id.

An **`AttemptQuota(limit, window)`** admits at most `limit` attempts per `window`. The window is a positive whole number of seconds.

### Windows

By default, windows align to Unix time. A one-minute window runs from `:00` to `:59` on every replica without coordination. The window number is part of the cache key, so the window closes when the clock moves past it, whatever the store does with the key's TTL. Each counter expires when its window closes.

For a rolling quota, use `new AttemptQuota(3, TimeSpan.FromMinutes(10)) { Lockout = TimeSpan.FromMinutes(15) }`. The first attempt opens a ten-minute window. If fewer than three attempts arrive, the budget expires ten minutes after the first. The third attempt is allowed and immediately starts a 15-minute lockout, even if the original window had only a second left. Refusals count without extending the lockout. Its expiry restores the full budget. A shorter lockout also replaces the time left in the window.

Fixed windows are keyed from each replica's `TimeProvider`, so window boundaries and rolling lockout ends shift by the clock skew between replicas. Fixed windows already admit up to twice the limit across a boundary, and clock skew does not change that bound. Keep replica clocks synchronized.

### Every attempt is charged

`AcquireAsync` increments before it compares, and it counts refused attempts too. A caller who keeps guessing past the limit does not earn allowance back by failing, and concurrent attempts across replicas cannot both take the last permit.

### Inspecting and lifting a budget

`PeekAsync(purpose, subject, quota)` reads the current window's counter and charges nothing. It returns an `AttemptSnapshot`. `ResetAsync(purpose, subject, quota)` deletes the current window's counter, so the next attempt counts from one. Both find the counter the same way `AcquireAsync` does, from the purpose, the fingerprint, and the quota's window. Pass the quota the flow acquires with: a different `Window` selects a different counter, so the read finds nothing.

## HTTP Edge Limits

Edge limits shed load per caller before a request reaches its handler. They use the limiters in `Microsoft.AspNetCore.RateLimiting` and the framework pieces in `Headless.Api` and `Headless.Api.ServiceDefaults`, with no extra package.

A global limiter that gives each API surface its own limit, partitioned by account and falling back to the client IP:

```csharp
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

builder.Services.Configure<EdgeLimitOptions>(builder.Configuration.GetSection("EdgeLimits"));
builder.Services.AddRateLimiter(options =>
{
    options.UseHeadlessProblemDetails();
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, EdgeLimitKey>(context =>
    {
        var limits = context.RequestServices.GetRequiredService<IOptionsMonitor<EdgeLimitOptions>>().CurrentValue;
        var surface = context.GetApiSurface()?.SurfaceName;

        if (surface is null || !limits.Surfaces.TryGetValue(surface, out var limit))
        {
            return RateLimitPartition.GetNoLimiter(default(EdgeLimitKey));
        }

        var caller = context.User.GetAccountId()?.ToString() ?? context.GetIpAddressPartition() ?? "unknown";

        // The limit values are part of the key: a changed limit moves callers to a new limiter on their next
        // request, and a reload that changes nothing keeps every budget.
        return RateLimitPartition.GetSlidingWindowLimiter(
            new EdgeLimitKey(surface, caller, limit.PermitLimit, limit.Window),
            static key => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = key.PermitLimit,
                Window = key.Window,
                SegmentsPerWindow = 6,
                QueueLimit = 0,
            }
        );
    });
});

var app = builder.Build();
app.UseHeadless();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.MapHeadlessEndpoints();

public sealed class EdgeLimitOptions
{
    public Dictionary<string, EdgeLimit> Surfaces { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class EdgeLimit
{
    public int PermitLimit { get; set; }

    public TimeSpan Window { get; set; }
}

public readonly record struct EdgeLimitKey(string Surface, string Caller, int PermitLimit, TimeSpan Window);
```

**Verify:** in an integration test against the host, send one request more than `PermitLimit` within the window from one caller. The last response is 429 with a `Retry-After` header and `error.code` `g:rate_limited`, and `/health` still returns 200.

### Design and runtime behavior

- `UseHeadlessProblemDetails()` sets `RejectionStatusCode` to 429 and `OnRejected` to write `IProblemDetailsCreator.TooManyRequests` with `error.code` `g:rate_limited` (`CommonErrorCodes.RateLimited`), a `Retry-After` header in whole seconds rounded up (at least 1), and `Cache-Control: no-store`. The body's `retryAfter` matches the header. When the rejected lease also publishes `HeadlessRateLimitMetadata.Limit` (`int`, positive) or `HeadlessRateLimitMetadata.Window` (`TimeSpan`, positive), the body includes `limit` and `windowSeconds` (whole seconds rounded up, at least 1). A named policy with its own `OnRejected` still overrides it for its endpoints.
- The retry delay comes from the rejected lease's `MetadataName.RetryAfter`. Fixed-window, sliding-window, and token-bucket limiters publish it. A limiter that publishes none, such as `ConcurrencyLimiter`, gets one second.
- `GetIpAddressPartition(ipv6PrefixLength = 64)` returns the whole address for IPv4 and the masked network for IPv6 (`2001:db8:1:2::/64`), or `null` with no remote address. IPv4-mapped IPv6 addresses (`::ffff:10.0.0.1`), which a dual-stack listener reports for IPv4 clients, stay IPv4; masking them would put every IPv4 client in one `::/64` partition. Pass a shorter prefix, such as 56 or 48, for networks that assign each site a larger block.
- The partition is only as trustworthy as `UseForwardedHeaders`. Behind a proxy, configure `KnownProxies` or `KnownIPNetworks`; with `TrustForwardedHeadersFromAnyProxy`, any client can forge `X-Forwarded-For` and choose its own partition.
- `MapHeadlessEndpoints()` adds `DisableRateLimiting` metadata to `/health` and `/alive`, which skips both the global limiter and endpoint policies. Probes arrive from a few orchestrator addresses, so an IP-partitioned limiter would eventually reject one and take a healthy instance out of rotation.
- Endpoint policies (`[EnableRateLimiting("login")]`, `RequireRateLimiting("login")`) run after the global limiter, so an endpoint can be stricter than its surface.
- Limits apply per replica: N replicas admit N times the configured rate. Do not divide a limit by the replica count, because the count changes under autoscaling. A quota that must hold across replicas goes through `IAttemptLimiter`.
- Do not send `RateLimit-*` or `X-RateLimit-*` headers from these limiters. Their counts are per replica, so a client would read a budget that the next replica does not share.
- ASP.NET Core removes a partition's limiter once it has been idle for about 10 seconds, so the keys left behind by a changed limit, and the keys of callers who have gone quiet, do not accumulate.

## Headless.RateLimiting

Fixed windows and rolling lockouts over `ICache`.

### Setup

```bash
dotnet add package Headless.RateLimiting
```

```csharp
builder.Services.AddHeadlessCaching(setup => setup.UseRedis(builder.Configuration.GetSection("Redis")));
builder.Services.AddAttemptLimiter(); // binds Headless:RateLimiting (AttemptLimiterOptions.SectionPath)
// or bind a custom section: builder.Services.AddAttemptLimiter(builder.Configuration.GetSection("AttemptLimiter"));
```

`AddAttemptLimiter` has a parameterless overload that binds `Headless:RateLimiting` (`AttemptLimiterOptions.SectionPath`), plus `IConfiguration`, `Action<AttemptLimiterOptions>`, and `Action<AttemptLimiterOptions, IServiceProvider>` overloads. `Headless.RateLimiting` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

The default `ICache` is usually tuned as a cache, with LRU eviction and no persistence. An evicted or lost counter reopens its budget, and `ClearAsync` or `FlushAsync` on the cache that holds the counters reopens every budget. Point the counters at a store that does not evict and survives restarts with a named instance. When it shares a Redis server with a cache you clear, give it a `KeyPrefix` of its own:

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.UseRedis(builder.Configuration.GetSection("Redis"));
    setup.AddNamed("attempt-limits", instance => instance.UseRedis(builder.Configuration.GetSection("RedisLimits")));
});

builder.Services.AddAttemptLimiter(options =>
{
    options.SubjectKey = builder.Configuration["AttemptLimiter:SubjectKey"]!;
    options.CacheName = "attempt-limits";
});
```

On a single node without Redis, count in a named in-memory cache that refuses new entries when it is full. The default policy evicts, so a caller who sprays subjects could push out an active lockout. At capacity, a new subject gets `AttemptLimiterUnavailableException`, and existing budgets keep charging and resetting. See [Refuse writes at capacity](caching/providers.md#refuse-writes-at-capacity).

The counters need a single-tier cache: an `IRemoteCache` (Redis) or an `IInMemoryCache`. A hybrid cache hides remote failures. It reads a failed remote read as a miss, so `PeekAsync` would report `Count` 0. It also queues a failed remote removal for replay and reports it as done, so `ResetAsync` would return `true` while the lockout still holds. The host start therefore checks the selected cache:

- With `CacheName` set, it checks the named cache.
- With `CacheName` `null`, it checks the registered `IRemoteCache`. `AddRedisTier` or `UseRedis` registers one. Without one, it checks the default `ICache`.

A hybrid fails the start with `InvalidOperationException`: `The default cache (HybridCache) is neither an IRemoteCache nor an IInMemoryCache. Attempt limiter counters need a single-tier cache, ... Set AttemptLimiterOptions.CacheName to the remote (Redis) instance, such as the one HybridCacheOptions.RemoteCacheName names.` A hybrid host whose remote tier is a named instance registers no `IRemoteCache`, so set `CacheName` to that instance:

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.AddMemoryTier();
    setup.AddNamed("redis", instance => instance.UseRedis(builder.Configuration.GetSection("Redis")));
    setup.UseHybrid(options => options.RemoteCacheName = "redis");
    setup.UseRedisBackplane();
});

builder.Services.AddAttemptLimiter(options =>
{
    options.SubjectKey = builder.Configuration["AttemptLimiter:SubjectKey"]!;
    options.CacheName = "redis";
});
```

**Verify:** start the host. It starts with a Redis or in-memory counter store, and fails with the `InvalidOperationException` above when the selected cache is a hybrid. The check resolves the cache but makes no call to Redis.

```csharp
public sealed class SendLoginCodeHandler(IAttemptLimiter limiter, ISmsSender sms)
{
    private static readonly AttemptQuota _Quota = new(limit: 5, window: TimeSpan.FromMinutes(15));

    public async Task HandleAsync(string phoneNumber, CancellationToken cancellationToken)
    {
        var attempt = await limiter.AcquireAsync("login-code-delivery", phoneNumber, _Quota, cancellationToken);

        // Throws RateLimitedException; the API exception handler turns it into 429 with Retry-After.
        attempt.ThrowIfRejected(retryAfter => LoginErrors.TooManyCodes(retryAfter)); // an entry under rate_limited

        // ... send the code
    }
}
```

**Verify:** the host start throws `MissingRequiredServiceException` when the cache the limiter counts in is not registered, and throws `OptionsValidationException` when `SubjectKey` is not base64 for at least 32 bytes or a declared purpose is blank. In a test, call `AcquireAsync` `limit + 1` times with one purpose and subject: the last result has `IsAllowed` `false` and `Remaining` 0. An unreachable store does not fail the start; the first attempt throws `AttemptLimiterUnavailableException`.

For a verification flow, keep the result and reset once the code is consumed:

```csharp
var attempt = await limiter.AcquireAsync("pin-verify", cardId, quota, cancellationToken);
attempt.ThrowIfRejected();

// ... verify the PIN and commit

await limiter.ResetAsync(attempt, cancellationToken);
```

For a rolling quota, pass the original result. A reset after a newer attempt or a new window leaves that budget intact. A fixed-window reset still clears its entire bucket.

### Bound a direct acquisition

For a non-security budget, pass the policy on the call that can tolerate an outage.

```csharp
var policy = new AttemptAcquireOptions
{
    StoreTimeout = TimeSpan.FromMilliseconds(250),
    StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen,
};
var result = await limiter.AcquireAsync("upload", subject, quota, policy, cancellationToken);
result.ThrowIfRejected();
```

**Verify:** disconnect the store in a test. This call returns `IsAllowed` and `IsFailOpen` both true. The same call without the policy throws `AttemptLimiterUnavailableException`. A real quota refusal stays refused.

- The default is `FailClosed` with no extra timeout. A timeout cancels the store token and bounds the asynchronous wait. A write in flight may still count. Caller cancellation propagates in either mode.
- On fail-open, the count is unknown. `Count`, `Remaining` and `RetryAfter` are zero. There is no reset token and the built-in limiter ignores a reset of this result.
- Use `OnStoreUnavailable` to observe the purpose and timeout flag before the policy applies. Keep exception details out of responses. A custom limiter should report store faults as `AttemptLimiterUnavailableException`. Direct calls handle that exception and `TimeoutException` only.

### Reuse the store for custom quotas

Inject `IAttemptLimiterStore` for a seen-item quota. Use `store.GetKey(purpose, subject)` for custom state under the configured prefix, isolated from both built-in counters. `store.Cache` is the selected single-tier cache. Use `store.Fingerprinter.Compute(purpose, itemId)` for sensitive item identifiers. Your code owns the expiry, atomic updates and failure handling of custom state. Never dispose the shared cache.

**Verify:** write custom state with `store.Cache.TryInsertAsync` and check that a second insert fails and `PeekAsync` still reports the original attempt count.

### Run several limiters in one host

Add a keyed limiter when two kinds of limits need different stores or failure behavior, such as fail-closed sign-in limits beside a fail-open HTTP edge limit:

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.UseInMemory();
    setup.AddNamed("security-limits", instance => instance.UseInMemory(options =>
    {
        options.MaxItems = 100_000;
        options.CapacityPolicy = InMemoryCacheCapacityPolicy.RejectNewEntries;
    }));
});

builder.Services.AddAttemptLimiter(); // the default limiter, bound from Headless:RateLimiting
builder.Services.AddKeyedAttemptLimiter("security", options =>
{
    options.SubjectKey = builder.Configuration["SecurityLimits:SubjectKey"]!;
    options.CacheName = "security-limits";
});

public sealed class SignInHandler([FromKeyedServices("security")] IAttemptLimiter limiter);
```

**Verify:** start the host. It fails with `MissingRequiredServiceException` naming the limiter when its `CacheName` is not registered, with `InvalidOperationException` when that cache is a hybrid, and with `OptionsValidationException` when its `SubjectKey` is invalid. In a test, charge one subject on both limiters: each reports `Count` 1.

- `AddKeyedAttemptLimiter(name)` binds `Headless:RateLimiting:{name}`. The other overloads take an `IConfiguration`, an `Action<AttemptLimiterOptions>`, or an `Action<AttemptLimiterOptions, IServiceProvider>` after the name. Nothing is inherited from the default section. Do not name a limiter after an option or `Dashboard`, because those keys already have a meaning in that section.
- It registers `IAttemptLimiter`, `IAttemptLimiterStore`, `AttemptSubjectFingerprinter`, and `IAttemptPurposeCatalog` under the key. It registers no unkeyed service, and `AddAttemptLimiter` is optional beside it.
- Set `CacheName` on each limiter. The key alone separates nothing: limiters that share a cache, a `KeyPrefix`, and a `SubjectKey` charge the same counters. With `CacheName` `null`, a keyed limiter selects its cache as the default limiter does.
- Read a keyed limiter's options with `IOptionsMonitor<AttemptLimiterOptions>.Get(name)`, not `IOptions<AttemptLimiterOptions>`.
- To use a keyed limiter at the HTTP edge, pass it to `PartitionedAttemptRateLimiter<TResource>`.
- The dashboard module shows the default limiter only.

### Declare and inspect purposes

Declare the purposes the app uses, then look a subject up and lift a lockout from an operator endpoint:

```csharp
builder.Services.AddAttemptLimiter(options =>
{
    options.SubjectKey = builder.Configuration["AttemptLimiter:SubjectKey"]!;
    options.Purposes["sign-in.password"] = new AttemptQuota(limit: 5, window: TimeSpan.FromMinutes(15));
    options.Purposes["otp.verify"] = new AttemptQuota(limit: 5, window: TimeSpan.FromMinutes(10));
});
```

```json
{
  "AttemptLimiter": {
    "Purposes": {
      "password-reset": { "Limit": 3, "Window": "01:00:00" }
    }
  }
}
```

```csharp
public sealed class AttemptBudgetOperator(IAttemptLimiter limiter, IOptions<AttemptLimiterOptions> options)
{
    public async Task<AttemptSnapshot?> LookUpAsync(string purpose, string subject, CancellationToken cancellationToken)
    {
        if (!options.Value.Purposes.TryGetValue(purpose, out var quota))
        {
            return null; // Map to 404 or 400 at the HTTP boundary.
        }

        return await limiter.PeekAsync(purpose, subject, quota, cancellationToken);
    }

    // Call only for an authorized operator, and write an audit record with the purpose and snapshot fingerprint.
    public async Task<bool?> LiftAsync(string purpose, string subject, CancellationToken cancellationToken)
    {
        if (!options.Value.Purposes.TryGetValue(purpose, out var quota))
        {
            return null; // Map to 404 or 400 at the HTTP boundary.
        }

        return await limiter.ResetAsync(purpose, subject, quota, cancellationToken);
    }
}
```

**Verify:** in a test, acquire `limit + 1` times, then `PeekAsync` returns `IsLockedOut` `true` and `Count` `limit + 1`. A second `PeekAsync` returns the same count. After `ResetAsync(purpose, subject, quota)` returns `true`, the next `AcquireAsync` has `Count` 1.

### Configuration

| Option | Default | Meaning |
| --- | --- | --- |
| `SubjectKey` | required | Base64 secret of at least 32 bytes. Subjects are HMAC-SHA256'd with it before they reach a cache key. |
| `KeyPrefix` | `attempts` | First segment of every counter key. Change it when applications share one cache. Environments that share one cache need no change: the cache puts the host-wide `Headless:Prefix` in front of every key ([Isolation prefix](utilities.md#isolation-prefix)). |
| `CacheName` | `null` | Named cache instance (`setup.AddNamed(name, ...)`) that holds the counters; `null` uses the registered `IRemoteCache` when there is one, otherwise the default `ICache`. The selected cache must be an `IRemoteCache` or an `IInMemoryCache`; a hybrid fails the start. An empty or blank name fails options validation. |
| `Purposes` | empty | The purposes the app acquires with and each one's `AttemptQuota`, keyed by purpose with ordinal comparison. Informational: the limiter still accepts an undeclared purpose. Configuration binds `Limit`, `Window` and an optional positive `Lockout` duration. A purpose containing `:` cannot be a configuration key, so declare it in code. A blank purpose or a missing quota fails options validation, and an invalid `Limit` or `Window` fails when the options bind. `IAttemptPurposeCatalog` serves these to readers; register your own catalog for quotas that change at runtime. |

### Design and runtime behavior

- `AttemptResult` reports `IsAllowed`, `Count` (attempts charged in the window, including refused ones), `Limit`, `Remaining`, and `RetryAfter`. `RetryAfter` is the time until the window or lockout ends. A caller needs it only once `Remaining` reaches zero.
- `ThrowIfRejected()` throws `RateLimitedException` (`Headless.Primitives`) with `g:rate_limited`. Pass a function from the wait to your own `RateLimitedError` to name the budget. With `Headless.Api` problem details registered, that maps to 429, the `Retry-After` header in whole seconds rounded up, and `retryAfter` plus `error` in the body. Outside HTTP, catch it or read `IsAllowed` instead.
- A changed limit applies on the next acquisition. An active lockout keeps its original limit and deadline. Switching window length or switching between fixed and rolling quotas selects a separate counter.
- Fixed keys have the shape `{KeyPrefix}:v1:{purpose}:{windowSeconds}:{windowNumber}:{fingerprint}`. Rolling keys use `rolling-v2` in place of the window number. The fingerprint is a base64url HMAC of the purpose and subject, so the same subject yields unrelated fingerprints under different purposes.
- With `CacheName` `null` on a hybrid host (`AddRedisTier` plus `UseHybrid`), the counters go straight to the registered `IRemoteCache`, not through the hybrid, so an attempt adds no local-tier write or invalidation broadcast. A hybrid whose remote tier is only a named instance (`RemoteCacheName`) registers no `IRemoteCache`, so the start fails until `CacheName` names the remote instance.
- The startup check validates options and resolves `IAttemptLimiter`. For the built-in limiter, resolving it checks the selected cache registration (`IRemoteCache` or default `ICache` when `CacheName` is `null`, otherwise the keyed `ICache` under that name) — throwing `MissingRequiredServiceException` when missing — and throws `InvalidOperationException` for a hybrid. It makes no round trip to the store, but building a Redis cache runs your `IConnectionMultiplexer` factory when you registered one. A custom `IAttemptLimiter` requires no `ICache` registration and gets no tier check.
- `AttemptSnapshot` reports `Purpose`, `Fingerprint`, `Count` (refused attempts included, so it can exceed `Limit`), `Limit`, `Remaining`, `IsLockedOut` (`Count >= Limit`, so the next attempt is refused), `WindowStartsAt`, `WindowEndsAt`, and `RetryAfter`. It never carries the subject. For an empty rolling budget, the bounds show a full window starting at the read time.
- `PeekAsync` is a plain read. It creates no counter for a subject with no attempts, and it does not move the counter's expiry. Because the counter store is single-tier, a peek reads the shared counter, and a store failure throws instead of reading as zero.
- `ResetAsync(purpose, subject, quota)` removes only the current window's counter and returns `false` when there was none. Earlier windows have already closed.
- `AttemptSubjectFingerprinter` is registered as a singleton. `Compute(purpose, subject)` returns the 43-character base64url HMAC-SHA256 that ends every counter key. The same subject has a different fingerprint under each purpose, and rotating `SubjectKey` changes every fingerprint.
- By default a cache failure in `AcquireAsync`, `PeekAsync`, or either `ResetAsync` throws `AttemptLimiterUnavailableException` (`Purpose`, and the store's exception as `InnerException`). Its message names only the purpose, never the server or the counter key, so you can return it as is. It derives from `UnavailableException` (`Headless.Primitives`), so with `Headless.Api` problem details registered it maps to 503 with `Cache-Control: no-store` and no `Retry-After`. The caller's own cancellation still surfaces as `OperationCanceledException`.
- `PartitionedAttemptRateLimiter<TResource>` adapts `IAttemptLimiter` to `System.Threading.RateLimiting.PartitionedRateLimiter<TResource>` (for example, `RateLimiterOptions.GlobalLimiter` in ASP.NET Core). Pass a partitioner returning `AttemptPartition?` (`null` bypasses limiting with an acquired lease) and `PartitionedAttemptRateLimiterOptions`. Denied leases expose `MetadataName.RetryAfter`, `RateLimitMetadataNames.Limit`, and `RateLimitMetadataNames.Window` (read by `UseHeadlessProblemDetails()` via `HeadlessRateLimitMetadata`). Each acquisition charges exactly one attempt: a `permitCount` other than 1 throws `ArgumentOutOfRangeException`. Configure `StoreFailureBehavior` (`AttemptStoreFailureBehavior.FailClosed`, the default, throws `AttemptLimiterUnavailableException`; `AttemptStoreFailureBehavior.FailOpen` returns an acquired lease and invokes `OnStoreUnavailable` with PII-free `AttemptStoreFailureContext`) and `StoreTimeout` (bounds slow backing-store calls and observes abandoned tasks so they never raise `UnobservedTaskException`).
- `AttemptResult` is publicly constructible, so a test can stub `IAttemptLimiter` without a cache: `new AttemptResult("otp-delivery", count: 6, limit: 5, retryAfter: TimeSpan.FromSeconds(30))` is a refusal. `ResetToken` is the opaque handle `ResetAsync` needs; a hand-built result has none, and the built-in limiter's `ResetAsync` throws `ArgumentException` for it. Stub `PeekAsync` the same way with `new AttemptSnapshot(...)`. A custom `IAttemptLimiter` implements all four members and puts its own reset state in the token.

## Headless.RateLimiting.Dashboard

The Rate limits module of the unified dashboard: the purposes `IAttemptPurposeCatalog` serves (by default those `AttemptLimiterOptions.Purposes` declares), a lookup of one subject's current window, and a confirmed, reasoned reset of it. Use it instead of writing the operator screen above.

Read [dashboards.md](dashboards.md) for the shell, its authentication modes, and the production security boundary. [dashboards/rate-limiting-module.md](dashboards/rate-limiting-module.md) lists the endpoints, the Reset command, its outcomes, and what the operator log records.

### Setup

```bash
dotnet add package Headless.RateLimiting.Dashboard
```

```csharp
using Headless.Dashboard;
using Headless.RateLimiting;

builder.Services.AddAttemptLimiter(builder.Configuration.GetSection("Attempts"));
builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => { host.ViewPolicy = "ops.view"; host.OperatePolicy = "ops.operate"; })
    .AddRateLimiting());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapHeadlessDashboard();
```

**Verify:** start the host. Without `AddAttemptLimiter(...)` it fails to start naming that call. With it, the Platform tab shows Rate limits with the count of declared purposes, and a signed-in viewer's `GET /headless/api/rate-limiting/catalogue` answers `200` with them.

### Runtime behavior

- The lookup is `POST {base}/api/rate-limiting/lookup`, so the subject never reaches a URL or a standard access log. Exclude `{base}/api/rate-limiting/lookup` and `{base}/api/rate-limiting/commands/*` from any HTTP request-body logging (or redact `subject`), because both endpoints receive the raw subject in the JSON body. It reads through `PeekAsync`, spends no attempt, and answers the fingerprint, never the subject. A failing counter store answers `503` naming only the purpose.
- Declare rolling quotas in the catalog so the dashboard uses their lockout policy for lookup and reset. The manual quota for an undeclared purpose supports fixed windows only. Declare the quota a flow acquires with, or the screen reads another counter and shows zero.
- Reset is the shell command `rate-limiting.reset` on the target `{purpose}:{fingerprint}`, with the subject as an argument. It needs operate permission, a confirmation, and a reason, and the operator log records the target and the reason, never the subject. A subject that does not hash to the target's fingerprint, or a reason that contains the subject, is refused and changes nothing.
- The module needs the `AttemptSubjectFingerprinter` that `AddAttemptLimiter` registers, so a custom `IAttemptLimiter` must be registered beside that call. Under a custom limiter the screen leaves the counter store out.

