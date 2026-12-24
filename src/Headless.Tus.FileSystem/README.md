# Headless.Tus.FileSystem

Local and mounted-volume TUS store implementation.

## Why use this package

Provides `TusFileSystemStore`, an `ITusStore` implementation that keeps resumable uploads as files in a folder on a local disk or a volume the hosts mount. It runs tusdotnet's disk store for the protocol and adds finished-upload retention and removal observers, a folder per tenant, a free-space floor that answers `507 Insufficient Storage`, and an expired-uploads cleanup that never deletes an upload a request is writing. Supports Creation, CreationDeferLength, Checksum (`sha1`), Concatenation, Expiration, and Termination.

Select it with `UseFileSystem` inside `AddHeadlessTus`. It keeps each tenant's uploads in a folder of their own when uploads are scoped by tenant.

## Install

```bash
dotnet add package Headless.Tus.FileSystem
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [TUS (Resumable Uploads) guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/tus.md#headlesstusfilesystem)
