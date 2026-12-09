# Headless.Tus.CloudflareR2

Cloudflare R2 TUS resumable upload store integration.

## Why use this package

Provides `UseCloudflareR2` inside `AddHeadlessTus`, wrapping `TusS3Store` with a self-contained, R2-tuned `IAmazonS3` client (`ForcePathStyle = true`, `AuthenticationRegion = "auto"`, `WHEN_REQUIRED` checksums) without registering an ambient `IAmazonS3` in DI, forcing `TusS3Provider.R2`, and using out-of-band R2 bucket provisioning safe for object-scoped API tokens.

Supports Creation, CreationDeferLength, Concatenation, Expiration, Termination, and per-tenant upload isolation; it does not support Checksum.

## Install

```bash
dotnet add package Headless.Tus.CloudflareR2
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [TUS (Resumable Uploads) guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/tus.md#headlesstuscloudflarer2)
