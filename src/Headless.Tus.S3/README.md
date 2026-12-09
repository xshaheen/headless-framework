# Headless.Tus.S3

Amazon S3, Cloudflare R2, and S3-compatible TUS store implementation.

## Why use this package

Provides `TusS3Store`, an `ITusStore` implementation that backs resumable uploads with an S3 bucket. It targets Cloudflare R2, Amazon S3, and S3-compatible servers such as MinIO or RustFS. Supports Creation, CreationDeferLength, Concatenation, Expiration, and Termination; it does not support Checksum.

Select it inside `AddHeadlessTus` with `UseCloudflareR2` (which creates an internal R2-tuned `IAmazonS3` client without registering an ambient `IAmazonS3`) or `UseS3` (using the application's own `IAmazonS3` client). It keeps each tenant's uploads under their own key prefix when uploads are scoped by tenant.

## Install

```bash
dotnet add package Headless.Tus.S3
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [TUS (Resumable Uploads) guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/tus.md#headlesstuss3)
