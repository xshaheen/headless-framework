# Headless.Blobs.S3

Amazon S3 and S3-compatible implementation of `IBlobStorage` for storing files in S3 buckets.

## Why use this package

Provides integration with Amazon S3 (`UseS3`) and S3-compatible object storage such as MinIO, Ceph RGW, Garage, SeaweedFS, and RustFS (`UseS3Compatible`) using the unified `IBlobStorage` abstraction, with per-store S3 client construction, presigned URL support, public URL mapping, and an opt-in bucket-lifecycle capability. For Cloudflare R2, use `Headless.Blobs.CloudflareR2`.

## Install

```bash
dotnet add package Headless.Blobs.S3
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Blob Storage guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/blobs.md#headlessblobss3)
