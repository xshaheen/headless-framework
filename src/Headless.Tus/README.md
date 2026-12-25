# Headless.Tus

Root package of the Headless TUS (resumable upload) stack: the `AddHeadlessTus` registration, upload endpoints over `tusdotnet` that isolate, validate, and hand off each upload, CORS defaults for browser clients, and the expired-uploads cleanup job.

## Why use this package

`tusdotnet` serves the tus protocol and a store keeps the bytes. Headless adds these facilities for applications that accept uploads from signed-in users.

- **Isolation.** Each upload is bound to the endpoint, owner, and tenant that created it, and is "not found" for anyone else.
- **Validation.** A size limit, content-type and extension allow-lists checked against the upload's real first bytes, required metadata, and the application's own checks.
- **Exclusive consumption.** `ITusUploads.TryConsumeAsync` claims the upload while the application processes the bytes and removes it on a normal return. The claim of a consumer that crashed expires, and the upload can be consumed again. A callback can also return a value with an explicit choice to remove or keep the upload. A finish handler can also act inside the request that stored the last byte.
- **HTTP defaults.** Mapped routes mask file IDs in request logs and traces and disable HTTP logging. Set `PublicPathPrefix` when a proxy strips a fixed prefix from the upload URL.
- **Housekeeping.** Expired incomplete uploads are removed, finished uploads nobody took can be given a retention, an observer is told before an upload is removed, and browsers get the CORS headers that tus clients need to read `Location` and `Upload-Offset`.
- **Metrics.** The `Headless.Tus` meter counts uploads created, finished, refused, and removed, and the bytes received, and times each request and cleanup pass, with no file id, owner, or tenant in any tag.

Pair it with one store package (`Headless.Tus.Azure`, `Headless.Tus.CloudflareR2`, `Headless.Tus.S3`, or `Headless.Tus.FileSystem`) or any other `ITusStore`, and add `Headless.Tus.DistributedLocks` when more than one node serves uploads.

## Install

```bash
dotnet add package Headless.Tus
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [TUS (Resumable Uploads) guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/tus.md#headlesstus)
