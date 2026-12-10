# Headless.Cloudflare

Cloudflare header names, Cloudflare's edge IP ranges, and zone cache purge for any .NET host, with no ASP.NET Core dependency.

## Why use this package

Provides `CloudflareHeaders` for the request and response headers Cloudflare reads and writes, `ICloudflareIpRangeProvider` to tell a Cloudflare edge address from any other (served from a built-in snapshot with no startup network call, and refreshed in the background only when you opt in), and `ICloudflareCachePurger` to purge a zone's cache by URL, cache key, tag, prefix, host, or everything, with input validation, 30-item batching, and structured Cloudflare API errors. Everything registers through `AddHeadlessCloudflare`.

## Install

```bash
dotnet add package Headless.Cloudflare
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Cloudflare guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/cloudflare.md#headlesscloudflare)
