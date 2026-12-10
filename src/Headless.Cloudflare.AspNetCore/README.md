# Headless.Cloudflare.AspNetCore

ASP.NET Core integration for an app behind Cloudflare: the visitor's real address and scheme from a verified Cloudflare request, optional Origin Lock, Ray ID trace and log tags, Cloudflare's edge cache headers, Cloudflare Access authentication, and the visitor's location as `ICloudflareIpLocation`.

## Why use this package

Any client that reaches your origin directly can send `CF-Connecting-IP` and the other `CF-*` headers. `UseCloudflareProxy()` trusts them only when the socket peer is a Cloudflare edge (or a proxy you name) and, when you set one, the request carries your origin secret. A verified request gets the visitor's address and scheme for every later step, and `HttpContext.GetCloudflareRequest()` returns its Ray ID, data center, and location. Origin Lock answers 403 to everything else. `AddCloudflareInstrumentation()` and the log enricher tag spans and log entries with the Ray ID, and `WithCloudflareCacheControl`, `WithCloudflareCacheTags`, and their MVC attributes write `Cloudflare-CDN-Cache-Control` and `Cache-Tag` only on responses Cloudflare may share. `AddCloudflareAccess` signs users in from the token Cloudflare Zero Trust Access signs, after checking its signature against the team's keys, so the app never trusts the unsigned `Cf-Access-Authenticated-User-Email` header. `UseCloudflareGeolocation` serves the visitor's location as `ICloudflareIpLocation`, from Cloudflare's verified headers with gaps filled from a registered `IIpGeolocator`, and never takes a database country or city for a Tor exit node.

## Install

```bash
dotnet add package Headless.Cloudflare.AspNetCore
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Cloudflare guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/cloudflare.md#headlesscloudflareaspnetcore)
