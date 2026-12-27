---
domain: API & Web
packages:
---

# Cross-origin requests

> Part of [API & Web](../api.md). Write a CORS policy in code or bind it from configuration, approve origins at request time, and allow any origin in Development.

## CORS

Write a policy in code with ASP.NET Core's `AddCors`. Headless adds a policy bound from configuration and validated at startup, and origins approved at request time. `AddHeadlessCors()` binds the default `HeadlessCorsConstants.RestrictedCors` policy from `Headless:Api:Cors` (`HeadlessCorsOptions.SectionPath`), and `AddHeadlessCors(policyName)` binds a named policy in isolation from `Headless:Api:Cors:{policyName}`. Each `AddHeadlessCors([policyName,] IConfiguration | Action<HeadlessCorsOptions>)` overload registers the same named `HeadlessCorsOptions` policy from an explicit section or delegate, validated with `ValidateOnStart`. Registering the same name twice throws `InvalidOperationException`. `AddHeadlessAllowAnyCors(Action<HeadlessCorsOptions>?)` registers `HeadlessCorsConstants.AllowAnyCors`, which admits any origin and never credentials.

| Property | Default | Notes |
|---|---|---|
| `AllowedOrigins` | `[]` | Exact serialized origins: scheme, host, optional port. Any scheme with a host is accepted, so `capacitor://localhost` and `ionic://localhost` work. |
| `AllowedOriginTemplates` | `[]` | `https://*.example.com` matches any subdomain at any depth with the same scheme and port, never the bare suffix. |
| `AllowAnyOrigin` | `false` | Admits every origin. Excludes origin lists, origin sources, and credentials. |
| `AllowAnyOriginOutsideDevelopment` | `false` | Required for an `AllowAnyOrigin` policy in every environment other than Development, whatever the policy's name. Set it only for a public API that any site may call. |
| `AllowCredentials` | `false` | Sends `Access-Control-Allow-Credentials: true`. |
| `AllowedHeaders` | `[]` = any | A `*` entry also means any. |
| `AllowedMethods` | `[]` = any | A `*` entry also means any. |
| `ExposedHeaders` | `[]` | Response headers scripts may read, beyond the framework's own. |
| `ExposeFrameworkHeaders` | `true` | Exposes `HeadlessCorsOptions.FrameworkExposedHeaders` (`ETag`, `Location`, `Retry-After`, `Content-Disposition`, `Idempotent-Replayed`, `WWW-Authenticate`, `Link`) plus `TusCorsDefaults.ExposedHeaders` when `AddHeadlessTus` is registered. With plain `AddCors`, specify the lists yourself. |
| `MaxAge` | 10 minutes | Preflight cache lifetime. Without the header Chromium caches a preflight for five seconds. `00:00:00` sends `0` and turns caching off. Browsers cap it (Chromium at two hours). |

```csharp
builder.Services.AddHeadlessCors(builder.Configuration.GetSection("Cors"));    // RestrictedCors
builder.Services.AddHeadlessCors("public", o => { o.AllowAnyOrigin = true; o.AllowAnyOriginOutsideDevelopment = true; o.AllowedMethods = ["GET"]; });
builder.Services.AddHeadlessCorsOriginSource<TenantDomainOriginSource>();       // tenant custom domains

// A policy written in code needs no Headless options; the origin source still applies to it.
builder.Services.AddCors(o => o.AddPolicy("storefront", p => p
    .WithOrigins("https://shop.example.com")
    .WithExposedHeaders([.. HeadlessCorsOptions.FrameworkExposedHeaders])));
builder.Services.AddHeadlessCorsOriginSource<TenantDomainOriginSource>("storefront");

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddHeadlessAllowAnyCors(o => o.ExposedHeaders = ["X-Total-Count"]);
}

app.UseRouting();
app.UseCors();                                         // policies chosen per endpoint below
app.MapGroup("/api").RequireCors(HeadlessCorsConstants.RestrictedCors);
app.MapGroup("/public").RequireCors("public");
```

```json
{
  "Cors": {
    "AllowedOrigins": [ "https://app.example.com", "http://localhost:8081" ],
    "AllowedOriginTemplates": [ "https://*.tenants.example.com" ],
    "AllowCredentials": true
  }
}
```

**Verify:** an invalid policy fails startup with `OptionsValidationException`. A preflight `OPTIONS` request with `Origin: https://app.example.com` and `Access-Control-Request-Method: POST` answers with `Access-Control-Allow-Origin: https://app.example.com`.

**Origins known only at request time.** Implement `ICorsOriginSource.IsOriginAllowedAsync(origin, context, cancellationToken)` and register it per policy with `AddHeadlessCorsOriginSource<TSource>(policyName = RestrictedCors, lifetime = Scoped)`. It resolves from the request's services, so a scoped source may use a `DbContext`. The policy may come from `AddCors` or `AddHeadlessCors`. Register a custom `ICorsPolicyProvider` before the source.

- The source runs only when a request carries exactly one `Origin` header that the policy's static origins do not admit. It never runs for the opaque origin `null` or for another policy.
- An approved origin gets that policy's headers, methods, and credentials setting.
- Every allowed response of a policy with a source carries `Vary: Origin`, so a shared cache cannot replay it to another origin.
- Preflight and actual requests both call the source, so cache your lookups.

**Native and mobile clients.** Browsers enforce CORS, so it neither blocks nor protects non-browser callers. React Native on iOS and Android sends no `Origin`, and the CORS middleware passes such requests through unchanged. Anything running in a browser engine needs an origin: Expo and React Native Web (`http://localhost:8081` for the Metro dev server, `http://localhost:19006` for older Expo web, then the deployed web origin), and Capacitor or Ionic webviews. A `react-native-webview` page loaded from a local file has the opaque origin `null`, which no policy can safely admit. Serve that content from an `http(s)` origin instead. WebSocket upgrades bypass CORS. Restrict them with `WebSocketOptions.AllowedOrigins`.

**Origins per environment.** Configuration merges arrays by index, not by replacement. An environment variable `Cors__AllowedOrigins__0` replaces only the first entry, and every later entry in `appsettings.json` still reaches production. Keep development origins such as `http://localhost:5173` in `appsettings.Development.json`, and leave only the origins every environment needs in the base file. The validator cannot catch this, because a loopback origin is legitimate for some production clients, such as a Capacitor webview on `http://localhost`.

Startup fails with `OptionsValidationException` when:

- A policy has no `AllowedOrigins`, no `AllowedOriginTemplates`, no origin source, and no `AllowAnyOrigin`.
- `AllowAnyOrigin` is combined with origin lists, an origin source, or `AllowCredentials`, or is registered outside Development without `AllowAnyOriginOutsideDevelopment`.
- An origin contains `*`. Wildcards belong in `AllowedOriginTemplates`, and any-origin access belongs to `AllowAnyOrigin`.
- An origin or template is not a bare `scheme://host[:port]` origin: it carries a path or trailing slash, user info, a query, a fragment, surrounding whitespace, or an explicit default port (`https://app.example.com:443`), has no host, is a `file:` URL, or is not absolute (including the literal `null`). The browser's `Origin` header never carries these parts, so such an entry would match nothing.
- A template does not start with `<scheme>://*.`, has a second `*`, or has a literal suffix of fewer than two labels (`https://*`, `https://*.`, `https://*.com`). A two-label public suffix such as `https://*.co.uk` passes and admits every site under it. Never configure one.
- A header, method, or exposed-header entry is blank, or `MaxAge` is negative.
