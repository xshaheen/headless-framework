---
domain: TUS (Resumable Uploads)
packages: Tus, Tus.Azure, Tus.CloudflareR2, Tus.S3, Tus.FileSystem, Tus.DistributedLocks
---

# TUS (Resumable Uploads)

> tus 1.0.0 upload endpoints over tusdotnet that bind each upload to its owner and tenant, validate it, and hand the application the finished file, with stores on Azure Blob Storage, Cloudflare R2, S3-compatible storage (Amazon S3, MinIO), and a local or mounted folder, and cross-node file locking.

## Orientation

tusdotnet serves the tus protocol. A store decides where the bytes land. An upload endpoint decides who may reach an upload and what may be uploaded. All six packages use the `Headless.Tus` namespace.

| Package | Role |
| --- | --- |
| `Headless.Tus` | `AddHeadlessTus` (store selection, upload endpoints, expired-upload cleanup), `MapHeadlessTus`, `ITusUploadValidator`, `ITusUploads`, `tenancy.Tus(...)`, `WithTusHeaders()`, and the `Headless.Tus` meter ([Metrics](#metrics)). Every store package brings it in. |
| `Headless.Tus.Azure` | `UseAzure`: `TusAzureStore`, uploads as Azure block blobs. |
| `Headless.Tus.CloudflareR2` | `UseCloudflareR2`: self-contained Cloudflare R2 setup over `TusS3Store` with an internal R2-tuned client and out-of-band bucket provisioning. |
| `Headless.Tus.S3` | `UseS3`: `TusS3Store`, uploads as S3 multipart uploads using the app's `IAmazonS3` client (Amazon S3, Cloudflare R2, MinIO, RustFS). |
| `Headless.Tus.FileSystem` | `UseFileSystem`: `TusFileSystemStore`, uploads as files in a folder on a local or mounted volume. |
| `Headless.Tus.DistributedLocks` | `UseDistributedLocks`: one request per upload across all nodes, through `IDistributedLock`. |

The default path:

1. Call `services.AddHeadlessTus(tus => ...)` once and select exactly one store in it: `UseAzure`, `UseS3`, `UseCloudflareR2`, `UseFileSystem`, or `UseStore` for any other `ITusStore` ([Choosing a store](#choosing-a-store)).
2. Declare each upload endpoint in the same call with `tus.AddUploadEndpoint(...)`, and map it with `app.MapHeadlessTus(pattern)`.
3. Add `tus.UseDistributedLocks()` when more than one node serves uploads.

`MapHeadlessTus` binds every upload to the endpoint, owner, and tenant that created it ([Isolation](#isolation)), checks a creating request's size, type, metadata, and first bytes ([Validation](#validation)), and lets the application take the finished upload through `ITusUploads` ([Finished uploads](#finished-uploads)).

A complete backend on Azure. For local development, Azurite serves blobs: `docker run -d -p 10000:10000 mcr.microsoft.com/azure-storage/azurite azurite-blob --blobHost 0.0.0.0`.

```csharp
using System.Security.Claims;
using Headless.Tus;
using Microsoft.Extensions.Azure;

var builder = WebApplication.CreateBuilder(args);

// 1. The storage account ("UseDevelopmentStorage=true" targets Azurite).
builder.Services.AddAzureClients(clients =>
    clients.AddBlobServiceClient(builder.Configuration.GetConnectionString("AzureStorage")));

// 2. The store, with options from the "Tus" section (ContainerName, BlobPrefix, ...), and one upload
//    endpoint. Both are validated at startup. The expired-upload cleanup runs by default.
builder.Services.AddHeadlessTus(tus =>
{
    tus.UseAzure(builder.Configuration.GetSection("Tus"));

    tus.AddUploadEndpoint(options =>
        {
            options.MaxSize = 2L * 1024 * 1024 * 1024; // required
            options.AllowedContentTypes.Add("video/mp4");
            options.RequiredMetadata.Add("filename");
        })
        // Who owns an upload. Without OwnedBy it is ICurrentUser.UserId.
        .OwnedBy(context => context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value);
});

// 3. CORS for browser clients on another origin (tus-js-client, Uppy).
builder.Services.AddCors(options =>
    options.AddPolicy("tus", policy => policy.WithOrigins("https://app.example.com").WithTusHeaders()));

// Authentication is the app's own: add its scheme here, for example .AddJwtBearer().
builder.Services.AddAuthentication();
builder.Services.AddAuthorization();

var app = builder.Build();
app.UseCors("tus");
app.UseAuthentication();
app.UseAuthorization();

// 4. The tus endpoint. An upload's URL is /files/{id}.
app.MapHeadlessTus("/files").RequireAuthorization();

app.Run();
```

For Cloudflare R2, replace step 1 and `UseAzure` with `UseCloudflareR2` ([Headless.Tus.CloudflareR2](#headlesstuscloudflarer2)); for Amazon S3 or an S3-compatible server, register `IAmazonS3` and call `UseS3` ([Headless.Tus.S3](#headlesstuss3)).

**Verify:** `dotnet MyApp.dll resources provision -k AzureBlob` reports `Ok`, and `resources verify -k AzureBlob` exits `0` (the `resources` verb needs [`RunHeadlessAsync(args)`](utilities.md#resource-provisioning)). Until the container exists, a started host's readiness endpoint reports the `warmup` check `Unhealthy` naming it. In a test, `await host.Services.WaitForWarmupAsync(ct)` returns once it exists. An authenticated `POST /files` with `Tus-Resumable: 1.0.0`, `Upload-Length`, and `Upload-Metadata` carrying `filename` and `filetype` (`video/mp4`) returns `201` with a `Location` header. With no signed-in user it returns `401`.

Any tus 1.0.0 client works (`tus-js-client`, Uppy's `@uppy/tus`, tuspy). [demo/Headless.Tus.Demo](https://github.com/xshaheen/headless-framework/blob/main/demo/Headless.Tus.Demo/README.md) runs an Azure-backed host with a React frontend that uses Uppy Dashboard and `use-tus`. It maps its endpoint with tusdotnet's `MapTus`, so it shows the protocol and the store, not the upload endpoint layer.

## Agent Rules

- Register TUS once with `services.AddHeadlessTus(tus => ...)` and select exactly one store in it: `UseAzure`, `UseS3`, `UseCloudflareR2`, `UseFileSystem`, or `UseStore`. `Headless.Tus` ships no store. No store, two stores, or a second `AddHeadlessTus` call throws `InvalidOperationException`.
- Map uploads with `app.MapHeadlessTus(pattern)`, or `MapHeadlessTus(pattern, name)`, not with tusdotnet's `MapTus`. Only `MapHeadlessTus` applies isolation, validation, the delete rule, the lock provider, and the request body limit ([Raw MapTus](#raw-maptus)).
- Give every upload endpoint an owner: `OwnedBy(...)`, or `ICurrentUser.UserId` when it has none (`builder.AddHeadless()` registers `ICurrentUser`). The layer trusts the key. When it comes from a route value, such as a workspace id, put an authorization policy on the mapped endpoint that proves the caller may act for it ([Isolation](#isolation)).
- Set `MaxSize` on every upload endpoint. Startup fails when it is not positive. A reverse proxy or IIS in front of the host keeps its own body limit ([Request body limits](#request-body-limits)).
- Take a finished upload with `ITusUploads.FindAsync(fileId)`, or `FindAsync(fileId, endpointName)`, inside the request that received the id, not through the store. Pass `FindUncheckedAsync(fileId)` only an id the application already checked ([Finished uploads](#finished-uploads)).
- Recheck access to the record an upload belongs to with `AuthorizeWith<TAuthorizer>()`, not with a wrapper around the mapped endpoint's request delegate. A wrapper's refusal has no `Tus-Resumable` header, and `ValidateWith<TValidator>()` runs only when the upload is created ([Authorization](#authorization)).
- Delete a finished upload with `TusUpload.DeleteAsync` when you are done with it. Its client cannot delete it (`403`), and by default it never expires. To have the cleanup remove the finished uploads no request ever takes, set `FinishedUploadRetention` on the endpoint and call `TusUpload.KeepAsync` on each upload you keep in the store ([Finished-upload retention](#finished-upload-retention)).
- Drop what the application recorded about an upload it did not delete itself, such as a pending row or a reserved quota, in an `ITusUploadObserver` named with `ObserveWith<TObserver>()`, not in a wrapper around the endpoint. Make it idempotent: it is called at least once per removal, before the delete ([Removal observers](#removal-observers)).
- Keep proxy logs and any custom request logging free of upload ids. `MapHeadlessTus` masks ids in hosting request paths and server traces ([File ids in logs](#file-ids-in-logs)).
- Use `ITusUploads.TryConsumeAsync` to process a finished upload while no other consumer and no cleanup pass can have it, and to remove it on return. To hand the caller a value, or keep the upload for a retry, return `TusConsumeDecision.Remove(value)` or `TusConsumeDecision.Keep(value)` from the callback instead of throwing a private exception. Make external writes idempotent by `FileId`: a consumer that crashes, or that loses its claim, leaves the upload to the next one. Pass the callback's token to everything the callback awaits, because it is canceled when the claim is lost. `FindAsync` reserves nothing.
- To link a finished upload to its record in the request that finished it, or to hand the client a header such as the new record's id, use an `ITusUploadFinishHandler` named with `OnFinishWith<THandler>()`, not a wrapper around the endpoint. Keep the client's call to your own API with `ITusUploads.FindAsync` as the fallback: a handler that throws answers `500` and is not called again ([Finish handlers](#finish-handlers)).
- Do not rely on the first-bytes check for Office files: an allowed docx, xlsx, or pptx accepts any ZIP archive, and an allowed doc, xls, or ppt accepts any compound file ([Validation](#validation)).
- In a tenant-aware host, add `tenancy.Tus(t => t.ScopeByTenant())`. It makes a tenant mandatory and keeps each tenant's uploads under `.tenants/{tenant}/` in the `UseCloudflareR2`, `UseS3`, `UseAzure`, and `UseFileSystem` stores ([Tenant scoping](#tenant-scoping)). When the same host also serves uploads that belong to no tenant, such as an admin console's, call `AllowTenantless()` on those endpoints instead of leaving scoping off.
- Set `PublicPathPrefix` for a fixed prefix stripped by a reverse proxy. Use trusted `X-Forwarded-Prefix` for variable prefixes ([Behind a reverse proxy](#behind-a-reverse-proxy)).
- `AddHeadlessCors` exposes tus response headers by default when you register `AddHeadlessTus`. For a policy written with `AddCors`, call `policy.WithTusHeaders()`. Add `.AllowCredentials()` when the client signs in with a cookie.
- In a multi-node deployment, add `Headless.Tus.DistributedLocks`, call `tus.UseDistributedLocks()`, and register an `IDistributedLock` backend, for example `services.AddHeadlessDistributedLocks(setup => setup.UseRedis())`. Without it, two nodes can write one upload at once: on Azure that can corrupt the block list, and on S3 all but one write fail with a `5xx` the client must retry.
- Do not map a store's stale-write exception to `400` or another non-retryable 4xx. `Azure.RequestFailedException` with status `412` (Azure) and `AmazonS3Exception` with `412`, `409`, or `404` (S3) answer `500`, which tus clients retry from HEAD. They treat `400` as fatal. Map to `409` if you map at all.
- Create the container, bucket, or folder as a deploy step: `dotnet MyApp.dll resources provision` (or `deploy`). No store creates it, and no store's constructor makes a network call or touches the disk. A development or test host can call `services.AddDeployStepsOnStartup()` instead. A store you construct yourself has no provisioner.
- Keep the default `application/octet-stream` content type unless you serve uploads from an isolated origin ([Default content type](#default-content-type)).
- Pair `MinimumFreeBytes` on `UseFileSystem` with an `ITusUploadValidator` that caps each owner's unfinished uploads. The floor alone lets one signed-in caller hold every tenant's headroom with creates it never writes to ([Free-space floor](#free-space-floor)).
- Validate file ids from a custom `ITusFileIdProvider`: they become blob names or object keys, and the store rejects unsafe ids with `TusStoreException`. Return a new id from every `CreateId` call, not a key of your own such as `avatar-{userId}`: a creation with the id of an existing upload, finished or not, fails with `500` and leaves that upload as it was. Do not reuse the id of a deleted upload either: a cleanup pass that still removes leftovers of the old upload can delete the new one.

## Core Concepts

### Choosing a store

| Store | Use when | Trade-off |
| --- | --- | --- |
| `Headless.Tus.Azure` | Uploads land in Azure Blob Storage, or clients send `Upload-Checksum`. | Supports every tus extension tusdotnet defines, Checksum included. |
| `Headless.Tus.CloudflareR2` | Uploads land in Cloudflare R2 and you want self-contained R2 setup without registering an ambient `IAmazonS3`. | Same S3 multipart engine as `Headless.Tus.S3` (no Checksum; incomplete uploads unreadable; 7-day multipart upload window; buckets managed out of band). |
| `Headless.Tus.S3` | Uploads land in Amazon S3, an S3-compatible server (MinIO, RustFS, Ceph), or Cloudflare R2 with your own `IAmazonS3` client. | No Checksum. An incomplete upload's content is not readable. On R2 an upload must finish within 7 days of its first part. |
| `Headless.Tus.FileSystem` | Uploads land on a local disk or a volume the hosts mount. | One host, or several on one shared volume with `UseDistributedLocks`. Checksum supports `sha1` only. A free-space floor answers `507` instead of a quota. |
| `UseStore(...)` | Any other `ITusStore` of your own. | No per-tenant layout and no provisioner. No `FinishedUploadRetention` and no observed expiry unless the store implements `ITusUploadLifecycleStore`, and then `TryConsumeAsync` needs `ITusUploadClaimStore` too. Must honor the [store contract](#stores-passed-to-usestore). Do not pass tusdotnet's `TusDiskStore` here: use `UseFileSystem`, because the cleanup removes a `TusDiskStore` upload without the upload lock and without telling an observer. |

The Azure and S3 stores reject writes from a stale request. Every Headless store reports a completed upload as never expiring to its tus client, holds the removal deadline of [finished-upload retention](#finished-upload-retention) and the claim of the upload's [consumer](#consuming-an-upload), and registers their storage as a [provisioned resource](utilities.md#resource-provisioning). To switch, swap the client registration and the `Use*` call. Uploads in flight do not move. An upload endpoint offers the store's tus extensions except Concatenation, so what the store sections say about concatenation applies to the store itself and to a raw `MapTus` endpoint.

### Stores passed to UseStore

`ITusUploads` needs `ITusReadableStore` on the store to open content and `ITusTerminationStore` to delete. A store of your own must also:

- **Answer existence through metadata.** `GetUploadMetadataAsync` returns `null`, or throws `TusStoreException`, for an id the store never issued. Any other exception counts as a store failure (`503`, or `423` to a status request), so the upload reads as unavailable instead of not found.
- **Implement `ITusPipelineStore` if it hashes as it reads.** The endpoint reads the first bytes from the request pipe and hands a stream-only store the pipe wrapped as a stream, for which tusdotnet's `GetUploadChecksumInfo()` returns `null`.
- **Make bulk cleanup safe against concurrent writes.** `RemoveExpiredFilesAsync` deletes only expired incomplete uploads, and must not delete one a request changed after the store selected it. The cleanup job calls it with no lock held.
- **Implement `ITusUploadLifecycleStore` for retention and for observed expiry.** Without it, mapping an endpoint that sets `FinishedUploadRetention` throws, and no `ITusUploadObserver` hears about the uploads the store expires (the cleanup logs a warning that names the store). The cleanup then calls `RemoveExpiredUploadsAsync` instead of `RemoveExpiredFilesAsync`.
- **Implement `ITusUploadClaimStore` beside `ITusUploadLifecycleStore`.** `TryConsumeAsync` throws `NotSupportedException` on a store that has the second and not the first, because the store's cleanup could remove the upload under the callback. On a store with neither, `TryConsumeAsync` holds the upload's file lock around the callback instead.

`ITusUploadLifecycleStore` has three members:

| Member | Rules |
| --- | --- |
| `SetRetentionDeadlineAsync(fileId, expiresAt, ct)` | Record the instant after which the upload is removed, or clear it with `null`. Return `false`, and write nothing, when the upload does not exist, is not finished, or is already being removed. A claim on the upload stays as it is. Once a clearing call returns `true`, no pass that read the old deadline may delete the upload. |
| `GetRetentionDeadlineAsync(fileId, ct)` | Return the deadline, or `null` when the upload has none, is not finished, or does not exist. |
| `RemoveExpiredUploadsAsync(beforeRemove, ct)` | Remove every expired unfinished upload and every finished upload past its deadline, in every tenant's location, and return the count. Call `beforeRemove` with a `TusExpiredUpload` (`FileId`, the stored `Upload-Metadata` value as `Metadata`, `IsFinished`) after deciding to remove an upload and before deleting anything it owns. When it throws, keep the upload, go on with the next, and offer it again on a later pass. The pass holds no file lock, so do not delete an upload a request changed after the pass judged it. Leave a finished upload with an unexpired claim alone, and call `beforeRemove` neither for it nor for an upload whose consumer already committed its removal. |

The endpoint calls `SetRetentionDeadlineAsync` right after your store reports the last byte, and `SetExpirationAsync` right after a creation. A process that stops between the two calls leaves a finished upload with no deadline, or a new upload with no expiry, and nothing in the layer finds it later. The Headless stores close both windows themselves. In a store of your own, remove an unfinished upload that has no expiry once its last write is older than your resume window. Your store has to find a finished upload that has no recorded deadline, because the layer cannot tell it from one the application kept. For example, store the retention with the write that finishes the upload, or list such uploads for an operator.

Keep a finished upload out of `GetExpirationAsync`, `GetExpiredFilesAsync`, and `RemoveExpiredFilesAsync`: its deadline is not a tus expiration, and a status request must still reach it. The two members that take a file id resolve a tenant's location as every other store member does.

`ITusUploadClaimStore` has four members. A claim is a token and the instant it expires, stored with the finished upload. Every member returns `false`, and changes nothing, when it refuses:

| Member | Rules |
| --- | --- |
| `TryClaimAsync(fileId, claimToken, duration, ct)` | Store the claim, expiring at the store's `TimeProvider` plus `duration`. Refuse an upload that does not exist, is not finished, is being removed, or holds another token's unexpired claim. Accept a repeated call with the same token, so a retry after a lost response succeeds. |
| `TryRenewClaimAsync(fileId, claimToken, duration, ct)` | Move the expiry to now plus `duration` while the upload still holds `claimToken`, also when that claim has expired. |
| `TryReleaseClaimAsync(fileId, claimToken, ct)` | Remove the claim while the upload still holds `claimToken`. The deadline stays. |
| `TryRemoveClaimedAsync(fileId, claimToken, ct)` | Remove the upload and everything the store keeps for it while the upload still holds `claimToken`. A call that stops halfway leaves an upload the next cleanup pass finishes removing. |

- **The token decides, not the clock.** A holder whose claim expired still holds the upload until another token claims it. A holder whose upload another token claimed gets `false` from every member.
- **Check and write in one atomic step**, such as a conditional write on the version that was read. Two consumers must never both be told `true`.
- **Never cache a claim.** Read it from storage in every member, because another host may have changed it.
- **A claim is not a deadline.** A claimed upload keeps the deadline it has, or keeps having none.

### Concurrent PATCH Safety

tus allows one PATCH at a time per upload. tusdotnet's in-process lock enforces it on one node. `tus.UseDistributedLocks()` enforces it across nodes: the lock is tried once with no wait, so a second request gets `423 Locked` at once, and a crashed holder's lease expires. Every `MapHeadlessTus` endpoint uses it, and so does `ITusUploads`, which decides that an upload is finished while holding the lock.

The lock is best effort. A holder can lose it without noticing (a process pause, a lock-backend failover). Both stores therefore condition their writes on what the request read, so the stale request fails with a retryable `500` instead of overwriting the other request's data. See **Write fencing** under [Headless.Tus.Azure](#headlesstusazure) and [Headless.Tus.S3](#headlesstuss3).

Do not take an Azure blob lease on an upload blob. The store writes without a lease, so a lease makes its own writes fail with `412`.

### Default content type

`DefaultTusAzureBlobHttpHeadersProvider` and `DefaultTusS3ObjectHeadersProvider` store every upload as `application/octet-stream` and ignore the `filetype` metadata. A browser downloads such an object instead of displaying it.

The client chooses `filetype`. An object served from your storage or CDN origin as `text/html`, `image/svg+xml`, or another type a browser renders or runs would run the uploader's script in that origin (stored XSS). To store the real type, implement the store's headers provider: allow-list the types you serve, and serve anything a browser can run from an isolated origin or with `Content-Disposition: attachment`.

---

## Headless.Tus

The `AddHeadlessTus` registration, upload endpoints, finished-upload lookup, the tenancy seam, the CORS helpers, and the expired-upload cleanup.

### Setup

```bash
dotnet add package Headless.Tus
```

Every store package brings it in. Two named endpoints over one S3 store, one owned by a workspace and one by the signed-in user:

```csharp
using Headless.Tus;

var builder = WebApplication.CreateBuilder(args);

// The IAmazonS3 registration is the app's own: see Headless.Tus.S3.

builder.Services.AddHeadlessTus(tus =>
{
    tus.UseS3(options => options.Bucket = "tus-uploads");
    tus.UseDistributedLocks(); // Headless.Tus.DistributedLocks, for more than one node

    tus.AddUploadEndpoint("videos", options =>
        {
            options.MaxSize = 2L * 1024 * 1024 * 1024;
            options.AllowedContentTypes.Add("video/mp4");
            options.AllowedFileExtensions.Add("mp4");
            options.RequiredMetadata.Add("filename");
        })
        .OwnedBy(context => context.Request.RouteValues["workspaceId"]?.ToString())
        .ValidateWith<VideoQuotaValidator>();

    // No OwnedBy: the signed-in user owns the upload (ICurrentUser).
    tus.AddUploadEndpoint("avatars", builder.Configuration.GetSection("Uploads:Avatars"));
});

var app = builder.Build();

// The layer trusts the owner key, so the policy must prove the caller belongs to the workspace.
app.MapHeadlessTus("/workspaces/{workspaceId}/videos", "videos").RequireAuthorization("WorkspaceMember");
app.MapHeadlessTus("/avatars", "avatars").RequireAuthorization();

app.Run();
```

```json
{
  "Uploads": {
    "Avatars": {
      "MaxSize": 5242880,
      "Expiration": "01:00:00",
      "AllowedContentTypes": ["image/png", "image/jpeg"],
      "AllowedFileExtensions": ["png", "jpg", "jpeg"]
    }
  }
}
```

A validator needs no registration of its own:

```csharp
using Headless.Tus;
using Microsoft.AspNetCore.Http;

public interface IStorageQuota
{
    ValueTask<bool> HasRoomAsync(string ownerKey, long bytes, CancellationToken cancellationToken);

    ValueTask ReleaseAsync(string ownerKey, string fileId, CancellationToken cancellationToken);
}

public sealed class VideoQuotaValidator(IStorageQuota quota) : ITusUploadValidator
{
    public async ValueTask<TusUploadValidationResult> ValidateAsync(
        TusUploadValidationRequest request,
        CancellationToken cancellationToken)
    {
        // Length is null when the client defers it: count such an upload at the endpoint's maximum.
        var bytes = request.Length ?? 2L * 1024 * 1024 * 1024;

        return await quota.HasRoomAsync(request.OwnerKey, bytes, cancellationToken)
            ? TusUploadValidationResult.Success
            : TusUploadValidationResult.Failure(
                StatusCodes.Status403Forbidden,
                "The workspace is over its storage quota.");
    }
}
```

Taking a finished upload. The client finishes the upload, then sends its file id in a request of the application's own:

```csharp
using Headless.Tus;

public sealed record CreateLesson(string Title, string UploadId);

public interface ILessonCatalog
{
    Task AddAsync(string title, string uploadId, long length, CancellationToken cancellationToken);
}

// The same route value and policy as the upload endpoint, so the owner resolved here is the upload's.
app.MapPost(
        "/workspaces/{workspaceId}/lessons",
        async (
            CreateLesson command,
            ITusUploads uploads,
            ILessonCatalog catalog,
            CancellationToken cancellationToken) =>
        {
            var upload = await uploads.FindAsync(command.UploadId, "videos", cancellationToken);

            if (upload is null)
            {
                // Unknown, another owner's, another tenant's, another endpoint's, or not finished.
                return Results.NotFound();
            }

            // Safe to repeat: the catalog keys its record on the upload id. The upload stays in the
            // store as the video's home, and its client can no longer delete it.
            await catalog.AddAsync(command.Title, upload.FileId, upload.Length, cancellationToken);

            return Results.Ok();
        })
    .RequireAuthorization("WorkspaceMember");
```

Working on an upload later, outside a request. The id and tenant come from the application's own record, written after `FindAsync` checked the upload:

```csharp
using Headless.MultiTenancy;
using Headless.Tus;

public sealed class VideoProcessor(ITusUploads uploads, ICurrentTenant currentTenant)
{
    public async Task ProcessAsync(string fileId, string? tenantId, CancellationToken cancellationToken)
    {
        using (currentTenant.Change(tenantId))
        {
            // No caller is checked here: never pass an id that came straight from a client.
            var upload = await uploads.FindUncheckedAsync(fileId, cancellationToken)
                ?? throw new InvalidOperationException($"Upload {fileId} is no longer in the store.");

            await using (var content = await upload.OpenContentAsync(cancellationToken))
            {
                // Read the content, for example copy it to its permanent storage.
            }

            // Without FinishedUploadRetention a finished upload never expires: delete it once it is no longer needed here.
            await upload.DeleteAsync(cancellationToken);
        }
    }
}
```

**Verify:** a cross-origin `POST` from the allowed origin returns `Access-Control-Expose-Headers` listing `Location` and `Upload-Offset`. A creating request that breaks an endpoint rule gets its status from [Response statuses](#response-statuses) with a plain-text reason. The cleanup logs `Removed {Count} expired upload(s)` at `Information` when a pass removes something, `Expired-upload cleanup pass failed` at `Error` when a pass throws, and `Expired-upload cleanup has nothing to do: store {StoreType} does not support upload expiration` on a store without expiration. `MapHeadlessTus` throws `InvalidOperationException` when the endpoint is not declared.

### Configuration

`Headless.Tus` ships a generated `ConfigurationSchema.json` for `Headless:Tus:Endpoints` (`TusUploadEndpointOptions.SectionPath`; named endpoints bind `Headless:Tus:Endpoints:{name}` via `AddUploadEndpoint(name)`) and `Headless:Tus:ExpiredUploadsCleanup` (`TusExpiredUploadsCleanupOptions.SectionPath`, bound via parameterless `ConfigureExpiredUploadsCleanup()`); see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

`TusUploadEndpointOptions`, one instance per endpoint, validated at startup:

| Option | Default | Notes |
| --- | --- | --- |
| `MaxSize` | none (required) | The largest upload, in bytes. Must be positive. Also the request body limit of the endpoint. Lowering it below the length of an existing upload makes a write return `413`. |
| `PublicPathPrefix` | `null` | A fixed prefix such as `/api` to prepend to the creation `Location`. Use unescaped URL segments without `.` or `..` segments. An empty string or `/` adds nothing. |
| `Expiration` | 24 hours | How long an incomplete upload stays resumable after its last write (sliding). Past it the upload answers `404` and the cleanup removes it. Must be positive and at most 3,650 days. A store without expiration support ignores it. |
| `FinishedUploadRetention` | `null` (never removed) | How long a finished upload stays before the cleanup removes it, unless the application called `TusUpload.KeepAsync` or deleted it. Must be positive and at most 3,650 days when set. Needs a store that implements `ITusUploadLifecycleStore` ([Finished-upload retention](#finished-upload-retention)). |
| `AllowedContentTypes` | empty (every type) | Content types an upload may declare, such as `image/png`. An entry turns on the type rule and the first-bytes check. |
| `AllowedFileExtensions` | empty (every extension) | File name extensions an upload may declare, such as `png`, with or without the dot. An entry turns on the extension rule and the first-bytes check. |
| `RequiredMetadata` | empty | Metadata keys every upload must carry with a value, compared by exact case. |
| `AllowEmptyUploads` | `false` | Whether a declared length of zero is accepted. |
| `VerifyFileSignature` | `true` | Whether the first bytes are checked against the two allow-lists. |
| `AllowDeferredLength` | `true` | Whether a creating request may send `Upload-Defer-Length` in place of `Upload-Length`, on a store that supports it. With `false` the endpoint stops advertising `creation-defer-length`, and every upload declares its length at creation. |
| `AllowCreationWithUpload` | `true` | Whether a creating request may carry the upload's first bytes. With `false` the endpoint stops advertising `creation-with-upload`. |

No list may hold a blank entry. The options are read on every request and are not stored with an upload, so a change also applies to uploads in progress. `FinishedUploadRetention` is the exception: it is read when an upload finishes, and the deadline is stored with that upload.

`TusExpiredUploadsCleanupOptions`, set through `tus.ConfigureExpiredUploadsCleanup()` (binds `Headless:Tus:ExpiredUploadsCleanup`), `tus.ConfigureExpiredUploadsCleanup(IConfiguration)`, or `tus.ConfigureExpiredUploadsCleanup(options => ...)`:

| Option | Default | Notes |
| --- | --- | --- |
| `Enabled` | `true` | Turn it off on hosts that should not sweep, for example when a dedicated worker sweeps for the deployment. |
| `Interval` | 5 minutes | Wait between the end of one pass and the start of the next. Each pass scans the store, so choose a longer interval for a large container or bucket. Must be between 1 ms and about 49.7 days (`4,294,967,294` ms). |

`AddHeadlessTus` contributes `TusCorsDefaults.ExposedHeaders` to every `AddHeadlessCors` policy with `ExposeFrameworkHeaders` enabled, in either registration order. This leaves the policy's origins, credentials, allowed request headers and methods unchanged. If you restrict the latter two, include `TusCorsDefaults.AllowedHeaders` and `TusCorsDefaults.AllowedMethods`. For plain `AddCors`, `WithTusHeaders()` applies all three lists.

### Design and runtime behavior

#### Registration

`AddHeadlessTus` registers the selected store as a singleton under `ITusStore` and its own type, so you can inject `TusS3Store`, `TusAzureStore`, or `ITusStore`. The capability interfaces (`ITusExpirationStore`, `ITusReadableStore`, `ITusTerminationStore`, and the rest) are not registered: cast the store. The container does not dispose an instance passed to `UseStore(store)`, and `UseStore(provider => ...)` builds one from DI. `AddHeadlessTus` also registers `ITusUploads` as a singleton, `IHttpContextAccessor`, and, keeping any the application registered, `TimeProvider.System`, `IFileFormatInspector`, and `IMimeTypeProvider`.

#### Upload endpoints

- **Declare.** `tus.AddUploadEndpoint()` declares the default endpoint (binding `Headless:Tus:Endpoints`), and `tus.AddUploadEndpoint("videos")` declares a named one (binding `Headless:Tus:Endpoints:videos` without inheriting defaults). Each also takes an `IConfiguration` section, an `Action<TusUploadEndpointOptions>`, or an `Action<TusUploadEndpointOptions, IServiceProvider>`. Names compare by ordinal. Declaring one twice throws `InvalidOperationException`.
- **Shape.** The returned builder takes `OwnedBy(...)`, synchronous or `ValueTask`-returning, `ValidateWith<TValidator>()`, `AuthorizeWith<TAuthorizer>()`, `ObserveWith<TObserver>()`, and `OnFinishWith<THandler>()` any number of times, and `AllowTenantless()`. A validator or authorizer resolves from the request's services, so it may depend on scoped services. An observer or a finish handler resolves from a scope created for each call ([Removal observers](#removal-observers), [Finish handlers](#finish-handlers)). An unregistered validator, authorizer, observer, or finish handler type is registered as scoped.
- **Map.** `app.MapHeadlessTus("/files")` maps the default endpoint, `app.MapHeadlessTus("/videos", "videos")` a named one. An upload's URL is the pattern plus its file id. The pattern may hold other route parameters, such as `{workspaceId}`, but not one named `TusFileId`. The call returns `IEndpointConventionBuilder` for `RequireAuthorization(...)` and `RequireCors(...)`. A declared endpoint serves nothing until it is mapped.
- **Mapping fails fast.** `MapHeadlessTus` throws `InvalidOperationException` when `AddHeadlessTus` was not called, the endpoint was not declared, the endpoint has no `OwnedBy` and no `ICurrentUser` is registered, or the endpoint sets `FinishedUploadRetention` on a store that does not implement `ITusUploadLifecycleStore`.
- **Requests.** Each request runs with the endpoint's `MaxSize`, a sliding `Expiration`, the registered `ITusFileLockProvider` (tusdotnet's in-process lock when none), and the store's extensions except Concatenation and any the endpoint's options turn off. A request with `Upload-Concat` gets `404`.
- **HTTP logging.** `MapHeadlessTus` sets `HttpLoggingFields.None` on the shared protocol route. Run `UseHttpLogging()` after routing so it sees the setting. This excludes binary PATCH bodies, inline uploads, client metadata and the creation response's `Location` header.

#### File ids in logs

When you declare an upload endpoint, `AddHeadlessTus` registers an `ILogPathRedactor` and enables [request log redaction](logging.md#headlessloggingredactionaspnetcore). It replaces the last segment of mapped file paths with `***` in hosting request logs and server span path tags. Route groups and parameters before the id are preserved. The redactor follows the endpoint list, so it also recognizes upload routes mapped after it has already checked other paths.

Hosting logs a request before `UsePathBase` runs. For routes with a literal segment immediately before the id, the redactor matches the end of the path. Mapping `/files` therefore masks both `/files/abc` and `/app/files/abc`, even if another endpoint serves the second path. Use a literal final segment when a proxy forwards the prefix.

This covers request paths. Explicit file ids in application or store messages, raw `MapTus` routes and upstream proxy logs need their own policy. Keep the endpoint's ownership and authorization checks in place.

**Verify:** request `HEAD /avatars/abc` on a mapped endpoint. The hosting request path reads `/avatars/***` and a creating `POST /avatars` keeps its path.

#### Isolation

- **The stamp.** At creation the layer stores `headless-endpoint` (the endpoint name, left out for the default), `headless-owner`, and `headless-tenant` (the ambient `ICurrentTenant.Id`, left out with no tenant) after the client's metadata, with or without [tenant scoping](#tenant-scoping). HEAD responses and `TusUpload.Metadata` leave the stamp out. A client key starting with `headless-`, in any case, is refused with `400`.
- **Not found for anyone else.** A request that names a file id is served only when the stamp's endpoint, owner, and tenant equal the caller's. Anyone else gets `404`, identical to an unknown id. That covers another owner or tenant, another endpoint's route, a caller with no tenant, and an upload with no stamp, such as one created through raw `MapTus`.
- **The owner key.** The `OwnedBy` result, or `ICurrentUser.UserId`, read on every request and compared by ordinal. With no key (`null`, empty, or white space) only `OPTIONS` is answered. A caller who is not signed in gets the host's authentication challenge (a bearer scheme answers `401` with `WWW-Authenticate`, a cookie scheme redirects, no authentication answers a plain `401`). A signed-in caller with no key gets `403`. A key over 256 characters is refused at creation with `400`.
- **The layer trusts the key.** With the default owner, authentication already proved it. With `OwnedBy(context => context.Request.RouteValues["workspaceId"]?.ToString())` the key is client input, and anyone who reaches the route can see, resume, and delete that workspace's uploads unless a policy such as `.RequireAuthorization("WorkspaceMember")` stops them. Everyone who presents the same key shares its uploads.
- **Store failures** while reading the stamp answer `503` to a write or delete and `423` to a status request, never `404`, because a tus client told an upload is gone abandons it.
- **Reading through the store** (`ITusReadableStore.GetFileAsync`) shows the `headless-` entries and applies none of these checks. Use `ITusUploads`.
- **Metadata budget.** On `TusAzureStore` the stored metadata, stamp included, is capped at about 7 KB, and a 256-character owner key alone takes about 1 KB. A creating request that no longer fits is refused with `400`.

#### Authorization

`AuthorizeWith<TAuthorizer>()` adds a check of your own to every request except `OPTIONS`. Use it for a rule the owner key cannot carry, such as "the record this upload attaches to is still editable". The rule then also stops a client that resumes an upload after the record was locked.

```csharp
using Headless.Tus;
using Microsoft.AspNetCore.Http;

internal sealed class CaseIsOpenAuthorizer(ICaseStore cases) : ITusUploadAuthorizer
{
    public async ValueTask<TusUploadAuthorizationResult> AuthorizeAsync(
        TusUploadAuthorizationRequest request,
        CancellationToken cancellationToken
    )
    {
        var caseId = request.HttpContext.Request.RouteValues["caseId"]?.ToString();

        if (caseId is null || !await cases.ExistsAsync(caseId, request.OwnerKey, cancellationToken))
        {
            return TusUploadAuthorizationResult.NotFound;
        }

        return await cases.IsOpenAsync(caseId, cancellationToken)
            ? TusUploadAuthorizationResult.Allow
            : TusUploadAuthorizationResult.Failure(StatusCodes.Status403Forbidden, "The case is closed.");
    }
}

// tus.AddUploadEndpoint("attachments", options => ...).AuthorizeWith<CaseIsOpenAuthorizer>();
// app.MapHeadlessTus("/cases/{caseId}/attachments", "attachments");
```

- **When it runs.** After the layer's own owner, tenant, and stamp checks pass, so an authorizer never sees another caller's upload or a request with no owner. On a creating request it runs before the [validation](#validation) rules. Authorizers run in declaration order, and the first refusal answers the request.
- **The request.** `TusUploadAuthorizationRequest` carries `Operation` (`Create`, `ReadStatus`, `Write`, or `Delete`), `FileId` (`null` on `Create`), `EndpointName`, `TenantId`, `OwnerKey`, `Metadata`, and `HttpContext`. `Operation` follows the tus operation, not the HTTP method, so a `POST` that overrides its method reports the operation it asks for. `Metadata` is the client's decoded metadata without the stamp: the request's own header on `Create`, and what the upload was created with on every other operation, so a rule can read a record id the client sent at creation. It is unverified client input. A malformed `Upload-Metadata` header on `Create` reads as empty, and the request is refused with `400` after the authorizer allows it.
- **The answer.** Return `Allow`, `NotFound` (an empty `404`, identical to an unknown file id), or `Failure(statusCode, message)` with a status from 400 to 599 and an optional plain-text reason. Every refusal carries `Tus-Resumable`, and `NotFound` and a refused HEAD also carry `Cache-Control: no-store`. A thrown exception fails the request with a server error.
- **A client `DELETE` of a finished upload** still gets `403` after the authorizer allows it.
- **A `POST` that carries bytes** is authorized twice: as `Create`, then as `Write` with the new `FileId`. When the `Write` check refuses, the response is still `201` with `Upload-Offset: 0`: the upload exists with none of the bytes, and the client's next `PATCH` gets the refusal.
- **Cost.** An authorizer runs on every `PATCH`, so a client with a small chunk size calls it once per chunk. Keep it to one cheap read.
- **It is an early refusal, not the last check.** No authorizer runs when the application takes the finished upload through `ITusUploads`, and the record can change between the last `PATCH` and that call. Check the same rule again in the request that attaches the upload to the record.

#### Validation

A creating request is checked before the store creates anything, in this order. The first failure refuses it.

| Rule | Option | Refused with |
| --- | --- | --- |
| The declared length is above the maximum | `MaxSize` | `413` |
| A metadata key holds white space or a control character | always | `400` |
| A metadata key starts with `headless-` (reserved for the server) | always | `400` |
| A required field is missing or has no value | `RequiredMetadata` | `400`, naming the field |
| No content type, or one not in the list | `AllowedContentTypes` (when non-empty) | `415` |
| No file name, no extension, or one not in the list | `AllowedFileExtensions` (when non-empty) | `415` |
| The declared length is zero | `AllowEmptyUploads` is `false` | `400` |
| An application validator fails | `ValidateWith<TValidator>()` | the failure's status and message |

- The content type comes from the `filetype` metadata field, or `type`, ignoring anything after `;`. The file name comes from `filename`, or `name`. Read them through `ContentType` and `FileName` on `TusUploadValidationRequest` and `TusUpload` instead of looking up one key in `Metadata`, which misses a client that sends the other. Types and extensions compare without regard to case.
- A deferred-length upload is not empty at creation, so `AllowEmptyUploads` does not apply. The write that carries it past `MaxSize` gets `413`.
- Validators run in declaration order after the endpoint's own rules. `ValidateAsync` receives a `TusUploadValidationRequest` (`Length`, `null` when deferred; `Metadata`; `FileName` and `ContentType`, read from the metadata as the endpoint's rules read them; `TenantId`; `OwnerKey`; `HttpContext`) and returns `TusUploadValidationResult.Success`, `Failure(message)` (`400`), or `Failure(statusCode, message)` with a status from 400 to 599. A thrown exception fails the request with a server error. `Metadata` is unverified client input.

**The first-bytes check.** While an allow-list has an entry and `VerifyFileSignature` is `true`, the upload's first write is checked against the format its leading bytes show:

- A recognized format passes when a list allows it by content type or extension. An allowed extension also allows its usual content type's format, so `jpeg` allows a file recognized as `jpg`. Any other recognized format gets `415`.
- An unrecognized upload passes when its declared type has no signature, such as `text/csv`, and gets `415` when it has one.
- **Containers only.** Office files are identified by a directory the first write does not carry, so an allowed docx, xlsx, or pptx accepts any ZIP archive, and an allowed doc, xls, or ppt any compound file. Inspect the content when you read the finished upload if you need more.
- **Short signatures match text.** `BM` (BMP), `MZ` (Windows executable), and `ID3` (MP3) are recognized from two or three characters, so a text upload starting with them on a text-only endpoint gets `415`.
- **The first write must be long enough**: a few hundred bytes (the refusal names the count), or the whole upload when shorter. A shorter first write gets `400`. A still-deferred length counts as long. An empty write is not a first write. This matters only for a client with a tiny chunk size.
- **A refused upload is deleted** (`400` or `415`) unless another request finished it meanwhile. When the store cannot delete, it stays until it expires.
- **Creation with upload answers `201`.** When the refused bytes arrive in the creating request, tusdotnet still answers `201` with `Upload-Offset: 0`, and nothing is stored. The client's next write gets the `400` or `415` and deletes the upload.
- **A stalled first write gets `408`** after tusdotnet's `ClientReadTimeout` (60 seconds). Nothing is stored, and the upload stays at offset zero.

#### Finished uploads

An upload is finished once every byte of its declared length is stored. The client names the file id, the last segment of the upload's URL, in a request of the application's own. To act inside the request that finished it instead, add a [finish handler](#finish-handlers).

| Member | Returns |
| --- | --- |
| `TryConsumeAsync(fileId, consume, [options,] ct)` | `true` after the callback and removal. `false` for an unavailable upload, including one another consumer has claimed. |
| `TryConsumeAsync<T>(fileId, consume, [options,] ct)` | A `TusConsumeResult<T>`: the callback's `Value`, and an `Outcome` of `Removed`, `Kept`, or `Unavailable`. The callback returns a `TusConsumeDecision<T>`. |
| `FindAsync(fileId)` | The default endpoint's finished upload that belongs to the current request's caller, or `null`. |
| `FindAsync(fileId, endpointName)` | The same for a named endpoint. `""` names the default endpoint, as `TusUpload.EndpointName` reports it. |
| `FindUncheckedAsync(fileId)` | The finished upload with that id, whoever owns it, or `null`. For trusted code outside a request. |
| `FindUncheckedAsync(fileId, endpointName)` | The same, only when the upload was created on that endpoint. With no ambient tenant it finds a tenantless upload of an [`AllowTenantless()`](#tenant-scoping) endpoint. Pass `""` for the default endpoint. |

A `TusUpload` carries `FileId`, `Length`, the client's `Metadata`, `FileName` (`filename`, else `name`) and `ContentType` (`filetype`, else `type`, without parameters), both unverified client input, `EndpointName` (empty for the default endpoint), `TenantId`, `OwnerKey`, `ExpiresAt`, `OpenContentAsync(ct)`, `KeepAsync(ct)`, and `DeleteAsync(ct)`. `OpenContentAsync` opens a new stream per call and throws `InvalidOperationException` once the upload is gone. `OpenContentAsync` and `DeleteAsync` throw `NotSupportedException` on a store without `ITusReadableStore` or `ITusTerminationStore`.

- **`FindAsync` checks the caller** exactly as the endpoint does (owner from `OwnedBy` or `ICurrentUser`, tenant from `ICurrentTenant`). Its `null` covers an unknown or malformed id, another owner's, tenant's, or endpoint's upload, an unstamped upload, a request with no owner, and an unfinished upload. Answer all the same way.
- **`null` can be momentary.** A lookup holds the upload's file lock while it decides, and returns `null` while another request (a write still verifying, a status request, another lookup) holds it. Retry a `null` if the same id can arrive twice at once. An upload that is being consumed is still found.
- **`FindAsync` needs the request.** Outside an HTTP request, or with an undeclared endpoint name, it throws `InvalidOperationException`. When `OwnedBy` reads a route value, give your endpoint the same route value and policy as the upload endpoint.
- **`FindUncheckedAsync` checks no caller.** Pass it an id from `FindAsync` or your own record, or compare `OwnerKey`, `TenantId`, and `EndpointName` yourself. It returns `null` for an unstamped upload. Under tenant scoping, call it inside `ICurrentTenant.Change(tenantId)`. With no ambient tenant it throws `MissingTenantContextException`, except that `FindUncheckedAsync(fileId, endpointName)` on an `AllowTenantless()` endpoint returns that endpoint's tenantless upload. An undeclared endpoint name throws `InvalidOperationException`.
- **A `TusUpload` keeps its tenant.** `OpenContentAsync`, `KeepAsync`, and `DeleteAsync` act on the tenant the upload was found in (`TusUpload.TenantId`), whatever tenant is ambient when you call them. You may return the upload from the `ICurrentTenant.Change(...)` block that found it and read, keep, or delete it afterwards.

What happens next is the application's decision: copy the content out and delete it, or keep it in the store as the file's home.

- **A finished upload never expires by default**, on every store. [Finished-upload retention](#finished-upload-retention) changes that per endpoint.
- **Its client cannot delete it.** A client `DELETE` gets `403`, including a cancel that arrives after the last write landed (tus-js-client's `abort(true)` rejects with it). Treat `403` on cancel as "the upload finished". A client may delete its own unfinished upload. An empty upload, where allowed, is finished from creation.
- **An upload nobody asks for stays, unless the endpoint sets a retention.** A signed-in client can leave finished uploads, each up to `MaxSize`, that no request ever names. Without `FinishedUploadRetention`, a create-time validator, such as a storage quota, is the only bound. A storage lifecycle rule cannot tell them from kept uploads.

#### Finished-upload retention

`FinishedUploadRetention` bounds the finished uploads no request ever takes. Set it on an endpoint whose application either copies each upload out or records it as kept:

```csharp
tus.AddUploadEndpoint("avatars", options =>
{
    options.MaxSize = 5 * 1024 * 1024;
    options.FinishedUploadRetention = TimeSpan.FromDays(1);
});
```

```csharp
var upload = await uploads.FindAsync(fileId, "avatars", cancellationToken);

if (upload is null)
{
    return Results.NotFound();
}

// The application serves the content from the upload store: record it, then keep it.
await avatars.SetAsync(userId, upload.FileId, cancellationToken);
await upload.KeepAsync(cancellationToken);
```

**Verify:** `FindAsync` returns an upload whose `ExpiresAt` is the finish time plus the retention. After `KeepAsync`, a new `FindAsync` returns `ExpiresAt` as `null`. An upload nobody kept is gone after the first cleanup pass past its deadline, which logs `Removed {Count} expired upload(s)`.

- **The deadline is set when the upload finishes**, as the finish time plus the retention, and stored with the upload. Changing the option applies to the uploads that finish afterwards. An upload that finished while the option was `null` is never removed.
- **`KeepAsync` clears the deadline.** Nothing removes the upload afterwards until the application deletes it. Calling it on an upload with no deadline, or on a store that cannot hold one, changes nothing. It throws `InvalidOperationException` when the upload is gone or the cleanup is already removing it. `ExpiresAt` on the instance keeps the value the upload was found with.
- **Record first, then keep.** A request that fails between the two leaves an upload that expires, and the retry repeats both steps. The other order can leave a kept upload no record names.

To copy an upload out instead of keeping it, [consume it](#consuming-an-upload).

- **The client sees no deadline.** `Upload-Expires` and a status request stay as for any finished upload until the cleanup removes it. Then every request gets `404`.
- **Removal is the cleanup's.** The upload goes on the first pass after its deadline, so it can stay up to one `Interval` longer. On a deployment with the cleanup turned off on every host, nothing removes it. An [observer](#removal-observers) is told first, with `RetentionExpired`.
- **A crash does not lose the deadline.** On the Headless stores, an upload whose process stops right after its last byte still has a deadline and is still removed. A store passed to `UseStore` keeps such an upload for good ([Stores passed to UseStore](#stores-passed-to-usestore)).
- **A deadline that cannot be recorded does not fail the upload.** The client still gets its success response, and the layer logs `Could not record the retention deadline of finished upload {FileId}; nothing removes it unless the store kept a fallback deadline` at `Error`. `UseFileSystem` keeps that fallback. On a store passed to `UseStore`, the upload is never removed.
- **The store must implement `ITusUploadLifecycleStore`.** `TusS3Store`, `TusAzureStore`, and `TusFileSystemStore` do. On tusdotnet's `TusDiskStore`, or a store of your own without it, `MapHeadlessTus` throws `InvalidOperationException` for an endpoint that sets the option.
- **Raw `MapTus` uploads get no deadline.**

#### Consuming an upload

Use `TryConsumeAsync` to copy an upload out and remove it, in the request that names the upload. It checks ownership like `FindAsync`, claims the upload in the store, runs your callback, and removes the upload when the callback returns. While the claim lives, no other consumer gets the upload and no cleanup pass removes it.

```csharp
var consumed = await uploads.TryConsumeAsync(
    fileId,
    async (upload, content, ct) => await avatars.ImportOnceAsync(upload.FileId, content, ct),
    new TusConsumeOptions { EndpointName = "avatars", RequireSeekable = true },
    cancellationToken);

return consumed ? Results.NoContent() : Results.NotFound();
```

Omit the options for the default endpoint and direct streaming. `RequireSeekable` buffers only forward-only streams, up to the declared length, spilling to a temporary file above 64 KiB. The callback borrows the stream until it returns.

Return normally after acceptance or final validation refusal. The helper closes the stream and deletes the upload even if the client disconnected. Throw for a retryable failure, or return `TusConsumeDecision.Keep`.

- **The claim lasts as long as the callback.** `TusConsumeOptions.ClaimDuration` (5 minutes, accepted from 1 second to 1 day) is renewed every third of it while the callback runs, so it does not limit how long the callback may take. It is how long an upload stays unavailable after its consumer's process died.
- **A crash leaves the upload as it was.** Its claim expires, and the next `TryConsumeAsync` with the same id runs the callback again. The retention deadline is never touched, so an upload nobody retries still goes on the first cleanup pass after both its deadline and the claim have passed. Key external effects on `FileId`, because the crashed callback may have finished them.
- **A lost claim cancels the callback.** When another consumer took the upload over, or no renewal succeeded and the claim could expire before the next one, the callback's token is canceled and `TryConsumeAsync` throws `TusUploadClaimLostException`. A process paused for longer than its claim loses it when it resumes, even if no other consumer took the upload. Nothing is removed or kept on behalf of the consumer that lost. Treat it as a retryable failure: what the callback wrote may be repeated by the consumer that has the upload now.
- **In the callback, `KeepAsync` and `DeleteAsync` act under the claim.** `KeepAsync` clears the deadline, and returning `Keep` afterwards leaves the upload with no deadline. `DeleteAsync` removes the upload at once, and the outcome is `Removed` whatever the callback returns. Both throw `TusUploadClaimLostException` once the claim is lost.
- **Keep the hosts' clocks together.** Each host compares the claim's expiry with its own `TimeProvider`. A host whose clock runs ahead by more than two thirds of `ClaimDuration` (3 minutes 20 seconds by default) can take an upload whose consumer is alive. Raise `ClaimDuration` when your hosts can drift further.
- **The store must support it.** `TusS3Store`, `TusAzureStore`, and `TusFileSystemStore` do. A store of your own needs `ITusReadableStore`, `ITusTerminationStore`, and the [claim contract](#stores-passed-to-usestore). A store or a custom `ITusUploads` that lacks them throws `NotSupportedException`.

**Returning a value, or keeping the upload without an exception.** When the callback refuses content for a reason that can clear, such as a quota or a busy record, return a decision with its value:

```csharp
var result = await uploads.TryConsumeAsync(
    fileId,
    async (upload, content, ct) =>
    {
        var import = await orders.ImportOnceAsync(upload.FileId, content, ct);

        return import.CanRetry ? TusConsumeDecision.Keep(import) : TusConsumeDecision.Remove(import);
    },
    cancellationToken);

return result.Outcome is TusConsumeOutcome.Unavailable ? Results.NotFound() : Results.Ok(result.Value);
```

- **`Keep` leaves the upload as a thrown exception does**, with the retention deadline it had, so the same id can be consumed again at once. The deadline is not extended.
- **Check `Outcome`, not the value.** The callback's value may be `null`. `Value` throws `InvalidOperationException` when the outcome is `Unavailable`.
- **An exception still keeps the upload and propagates.** A `null` decision keeps it too, and throws `InvalidOperationException`. A claim the store fails to release is logged as a warning and ends when it expires. Until then the id is `Unavailable`.

**Verify:** return `Keep` and call again with the same id. The first call reports `Kept`, `FindAsync` between the two returns the original `ExpiresAt`, and the second call runs the callback.

**Verify exclusivity:** hold the callback open and submit the same id again. The second call returns `false`, and `FindAsync` still returns the upload with its original `ExpiresAt`. After the first call returns `true`, a lookup returns `null`.

**Verify recovery:** stop the process while the callback runs, start it again, and submit the same id. The call returns `false` until `ClaimDuration` has passed since the last renewal, then runs the callback.

#### Finish handlers

An `ITusUploadFinishHandler` runs inside the request that stored an upload's last byte, before tusdotnet answers it. Use it to link the upload to the record it belongs to, to copy it out, or to hand the client what you created in a response header, so the client needs no second request.

```csharp
using Headless.Tus;

public sealed class VideoFinishHandler(IVideoCatalog catalog) : ITusUploadFinishHandler
{
    public async ValueTask OnFinishedAsync(TusFinishedUpload finished, CancellationToken cancellationToken)
    {
        var upload = finished.Upload;

        // Keyed on the file id, so the client's own claim of the same upload later finds it attached.
        var video = await catalog.AttachAsync(upload.FileId, upload.OwnerKey, upload.FileName, cancellationToken);

        // Kept as the video's file: clear the retention deadline the endpoint gave it.
        await upload.KeepAsync(cancellationToken);

        finished.HttpContext.Response.Headers["Video-Id"] = video.Id;
    }
}

tus.AddUploadEndpoint("videos", options => options.MaxSize = 2L * 1024 * 1024 * 1024)
    .OnFinishWith<VideoFinishHandler>();
```

**Verify:** send the `PATCH` that carries an upload's last byte and assert the `204` carries your header. In a test host, assert the record the handler wrote.

- **When.** Once per upload, in the request that finished it: a `PATCH`, a creating request that carried every byte (the header comes with its `201`), or a creating request for an empty upload. Handlers run in declaration order, after the endpoint gave the upload its [retention deadline](#finished-upload-retention), so `ExpiresAt` shows it and `KeepAsync` clears it.
- **What it gets.** `TusFinishedUpload.Upload` is the `TusUpload` that `ITusUploads` returns: `OpenContentAsync`, `KeepAsync`, and `DeleteAsync` work on it. `TusFinishedUpload.HttpContext` is the finishing request. Add response headers to it. Do not write the body or change the status: tusdotnet answers after the handler returns, and sets only its own headers.
- **No refusal.** The bytes are stored before the handler runs. To reject the content, check it at creation with a [validator](#validation), or delete the upload with `DeleteAsync`. A client told nothing then finds it gone on its next request.
- **At most once.** An exception that leaves a handler answers the request `500` with `Tus-Resumable` and a plain-text reason, logs an `Error` naming the handler, and skips the handlers after it. It never reaches your exception handling. The upload stays finished, so the client's retry sends nothing and no handler runs again. Keep the client's call to your API with `ITusUploads.FindAsync` as the path that recovers, and make the handler's write safe to repeat from there.
- **Scope and tenant.** Each call gets a new service scope, and `ICurrentTenant` is the upload's tenant. The token is not tied to the request: a client that disconnects does not cancel the handler.
- **Cost.** The client waits for it. Keep it to the writes that must land before the answer, and hand slow work, such as transcoding, to a job.

#### Removal observers

An `ITusUploadObserver` is told before an upload is removed by anything but the application's own `TusUpload.DeleteAsync`. Use it to drop what the application recorded when the upload was created, such as a pending row or a quota reservation a validator made.

```csharp
using Headless.Tus;

public sealed class VideoQuotaObserver(IStorageQuota quota) : ITusUploadObserver
{
    public async ValueTask OnRemovingAsync(TusUploadRemoval removal, CancellationToken cancellationToken)
    {
        // Keyed on the file id, so a second call for the same upload releases nothing twice.
        await quota.ReleaseAsync(removal.OwnerKey, removal.FileId, cancellationToken);
    }
}

tus.AddUploadEndpoint("videos", options => options.MaxSize = 2L * 1024 * 1024 * 1024)
    .ValidateWith<VideoQuotaValidator>()
    .ObserveWith<VideoQuotaObserver>();
```

**Verify:** create an upload, send a tus `DELETE` for it, and assert the observer ran with `Reason` `ClientDeleted` before the `204`. In a test host, make the observer throw and assert the `DELETE` answers `500` and a `HEAD` still finds the upload.

| `TusUploadRemoval.Reason` | Raised when | If the observer throws |
| --- | --- | --- |
| `ClientDeleted` | The client sends `DELETE` for its unfinished upload, after the authorizers allow it. | The request answers `500`, and the upload stays. The client may retry. |
| `Refused` | The first-bytes check refuses the upload ([Validation](#validation)). | The client still gets its `400` or `415`. The upload stays until it expires, and the observer is told again then. |
| `Expired` | The cleanup found an unfinished upload past its `Expiration`. | The upload is kept and offered again on the next pass. |
| `RetentionExpired` | The cleanup found a finished upload past its [retention deadline](#finished-upload-retention). | The same. |

- **The removal.** `TusUploadRemoval` carries `FileId`, `Reason`, `EndpointName`, `TenantId`, `OwnerKey`, and the client's decoded `Metadata` without the stamp, which is unverified client input.
- **Before the delete, at least once.** The upload is deleted only after every observer of its endpoint returned, in declaration order. The delete can still fail, and a later removal then calls the observer again. On the S3 and Azure stores a client that resumes an expired upload at the same instant can win, and the upload lives on after the call. Make the observer idempotent, and never treat the call as proof the upload is gone or as exactly-once delivery.
- **An observer cannot keep an upload.** Throwing only delays the removal and logs an `Error` each time. Do not call `KeepAsync` from an observer. Decide to keep an upload in the request that takes it.
- **Not raised for** the application's own `TusUpload.DeleteAsync`, an upload `TryConsumeAsync` removed, an upload with no stamp (raw `MapTus`), an upload whose endpoint is no longer declared, or a `DELETE` an authorizer or the finished-upload rule refused. An upload that finishes raises a [finish handler](#finish-handlers), not an observer.
- **Scope and tenant.** Each call gets a new service scope, so the observer may use scoped services such as a `DbContext`, and it shares none with the request. `ICurrentTenant` is the upload's tenant for the call, whatever the caller had, and none for a tenantless upload. A cleanup pass has no `HttpContext` and no `ICurrentUser`: read `OwnerKey`.
- **Reading the upload.** Inside a `RetentionExpired` call, `ITusUploads.FindUncheckedAsync(removal.FileId, removal.EndpointName)` returns the upload and its content. For every other reason it returns `null`, because the upload is unfinished. Carry what the observer needs in the upload's metadata or your own record.
- **Cancellation.** The token is cancelled when the host stops during a cleanup pass. A removal an endpoint decided is not cancelled when its client disconnects.
- **Stores.** `Expired` and `RetentionExpired` need a store that implements `ITusUploadLifecycleStore`. On any other store, tusdotnet's `TusDiskStore` included, the cleanup logs `Upload observers are not told about expired uploads` at `Warning` once at start and removes expired uploads unobserved. `ClientDeleted` and `Refused` are raised on every store.
- **Cost.** Keep it to one cheap write. A cleanup pass calls it once per removed upload, one upload at a time.

#### Tenant scoping

The stamp records the ambient tenant, so a caller in another tenant, or none, gets `404` with no further setup. `ScopeByTenant()` also makes a tenant mandatory and separates tenants in storage:

```csharp
using Headless.MultiTenancy;
using Headless.Tus;

builder.AddHeadlessTenancy(tenancy => tenancy.Tus(tus => tus.ScopeByTenant()));
```

- **Answers.** A creating request with no tenant, or a tenant id that cannot be a storage path segment, gets `403` and creates nothing. A valid id starts and ends with a lowercase ASCII letter or digit and holds only those, `.`, `_`, and `-` (`TenantStorageSegment.IsValid`). Any other request in that state gets `404`.
- **Layout.** The `UseS3`, `UseAzure`, and `UseFileSystem` stores put `.tenants/{tenant}/` before the file id, in a shared bucket, container, or folder ([Azure](#headlesstusazure), [S3](#headlesstuss3), [file system](#headlesstusfilesystem)). A file id cannot start with `.`, so tenant keys never collide with unscoped ones.
- **Tenantless endpoints.** `tus.AddUploadEndpoint("avatars", options => ...).AllowTenantless()` lets that endpoint serve a request with no ambient tenant while the host's other endpoints stay tenant-only. Such an upload is stamped with no tenant and kept outside `.tenants/`. A request that does carry a tenant is stored under that tenant as on any other endpoint, and an invalid tenant id is still refused. The two never mix: a caller in a tenant gets `404` for a tenantless upload, and a caller with no tenant gets `404` for a tenant's upload. `FindAsync(fileId, endpointName)`, and the `TusUpload` it returns, work with no ambient tenant on such an endpoint.
- **Sweep and purge** run with no ambient tenant and cover every tenant and the unscoped uploads.
- **Outside a request**, a scoped store needs `ICurrentTenant.Change(tenantId)` on every call, or throws `MissingTenantContextException`. Reach a tenantless upload through `ITusUploads.FindUncheckedAsync(fileId, endpointName)`, not through the store.
- **A store passed to `UseStore`**, including a Headless store you construct, keeps tenants side by side, separated by the stamp alone.
- **Switching it on later** does not move uploads. Existing ones answer `404`. Incomplete ones expire into the cleanup, and complete ones stay until the application deletes them.
- **Setup.** The order of `AddHeadlessTus` and the tenancy call does not matter. The posture manifest reports `Tus` with the `scope-by-tenant` capability. Startup fails with `HEADLESS_TENANCY_TUS_NO_STORE` when the seam is recorded and `AddHeadlessTus` was never called. [Multi-Tenancy](multi-tenancy.md) covers how a request gets its tenant.

#### Request body limits

tus-js-client and Uppy send a whole upload in one PATCH by default, and Kestrel's default body limit is 30 MB. `MapHeadlessTus` sets the body limit of every request to the endpoint to `MaxSize`, replacing the server's limit, unless the server exposes no such limit or no longer lets it change.

Limits in front of the application cannot be lifted from code: a reverse proxy (nginx `client_max_body_size`, 1 MB by default), a gateway or CDN, and IIS request filtering (`maxAllowedContentLength`, about 28.6 MB by default). Raise them, or set a client `chunkSize` below the lowest limit on the path.

#### Behind a reverse proxy

For a proxy that strips `/api`, set `options.PublicPathPrefix = "/api"` in `AddUploadEndpoint`. A `POST /files` at the host then returns `/api/files/{id}`. The prefix goes before any existing path base. If the base already starts with `/api`, the endpoint leaves it alone. This setting changes only the creation `Location`.

For a prefix that varies per request, leave `PublicPathPrefix` unset and use forwarding.

1. Make the proxy send the stripped prefix: `header_up X-Forwarded-Prefix /api` in Caddy, `proxy_set_header X-Forwarded-Prefix /api;` in nginx.
2. Add the header to the ones the host honors, and name the proxy. A forwarded header from an address outside `KnownProxies` and `KnownIPNetworks` is ignored.

```csharp
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders =
        ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost
        | ForwardedHeaders.XForwardedPrefix;
    options.KnownProxies.Add(IPAddress.Parse("10.0.0.5"));
});
```

`UseHeadless()` applies these options ([api.md](api.md#headlessapiservicedefaults)). A host without it calls `app.UseForwardedHeaders()` once, before routing. When the prefix never changes and the proxy cannot send the header, call `app.UsePathBase("/api")` before routing and let the proxy forward the path unstripped.

**Verify:** through the proxy, a creating `POST /api/files` returns `Location: /api/files/{id}`, and a `HEAD` to that URL returns `200` with `Upload-Offset`. A `Location` of `/files/{id}` means the header did not arrive or the proxy's address is not trusted.

#### Response statuses

Every refusal is a tus response with a plain-text body and `Tus-Resumable`. A refused HEAD also carries `Cache-Control: no-store`. The layer writes no `ProblemDetails`.

The body of a [validation](#validation) refusal (each endpoint rule in the table, a declared length over `MaxSize`, and each first-bytes check refusal) is worded in the request's UI culture: Egyptian Arabic for `ar-EG`, formal Arabic for `ar` and its other regional cultures, English otherwise. Register `UseRequestLocalization` before `MapHeadlessTus` so `Accept-Language` sets that culture. The status does not change with the culture, so branch on the status, never on the body. Other refusals are in English, and the messages your validators and authorizers return are passed through unchanged.

| Status | When |
| --- | --- |
| `400` | Missing required metadata; an empty upload where none is allowed; a `headless-` metadata key; an owner key over 256 characters; metadata over the store's limit; a first write too short for the first-bytes check; an `Upload-Length` below the bytes a deferred-length upload already holds (the length stays deferred, so the client can declare the right one); a validator failure with no status. |
| `401` | No owner key and nobody signed in. A registered authentication scheme's challenge sets the response instead. |
| `403` | No owner key and the caller is signed in; tenant scoping with no tenant on create, on an endpoint without `AllowTenantless()`, or an invalid tenant id on create; a client `DELETE` of a finished upload. |
| `404` | Unknown file id; another endpoint's, owner's, or tenant's upload; no stamp; an expired upload; `Upload-Concat`. |
| `408` | The first write's first bytes stopped arriving before `ClientReadTimeout`. |
| `413` | The declared length, or the bytes that arrive, exceed `MaxSize`; a write to an upload longer than a `MaxSize` lowered since it was created. |
| `415` | The declared type or extension is missing or not allowed; the first bytes are not an allowed or declared format. |
| `423` | Another request holds the upload's lock; the store failed while a status request was authorized. |
| `503` | The store failed while a write or delete was authorized. |
| `507` | A create the store has no room for, such as one that would take a `UseFileSystem` volume below `MinimumFreeBytes` ([Free-space floor](#free-space-floor)). Nothing is created. |

A validator or an authorizer can answer any status from 400 to 599. A validator or authorizer exception answers `500` unless your exception handling says otherwise. A client `DELETE` whose [observer](#removal-observers) throws answers `500` with `The upload could not be deleted.`, and the upload stays. A request whose [finish handler](#finish-handlers) throws answers `500` with `The upload is stored, but the server could not finish processing it.`, and the upload stays finished. tusdotnet's protocol errors keep their statuses.

#### Raw MapTus

tusdotnet's `MapTus` works beside `MapHeadlessTus` for a `DefaultTusConfiguration` you build by hand. It gets none of the layer's checks: no owner or tenant check (anyone holding a file id can read, resume, or delete it), no validation or delete rule beyond what the configuration sets, and no lock provider or body limit unless the factory sets them (tusdotnet then locks within the process, and Kestrel's 30 MB limit applies). Concatenation stays available when configured. A `UseS3` store learns an upload's sliding window from the first refresh it sees, so give every raw endpoint over an S3 store one fixed expiration policy. On the Azure and S3 stores, `MapTus` sets the expiry in a second write after the creation. When the process stops between the two, the upload has no expiry and the cleanup never removes it.

For `UseFileSystem`, cleanup serializes with a raw endpoint only when both use the same upload lock. Set `FileLockProvider` to the registered `ITusFileLockProvider` when the host has one. If the host has no registered provider, both use tusdotnet's in-process lock by default.

The two do not mix over one store. `MapHeadlessTus` and `ITusUploads` never find a raw upload, unless its client sent `headless-` entries of its own choosing, which a raw endpoint does not refuse. A raw endpoint serves a `MapHeadlessTus` upload to anyone who holds its id and echoes its stamp in HEAD. With tenant scoping on, a `UseS3`, `UseAzure`, or `UseFileSystem` store still scopes a raw request by tenant and throws `MissingTenantContextException` with none.

```csharp
using tusdotnet;
using tusdotnet.Interfaces;
using tusdotnet.Models;
using tusdotnet.Models.Expiration;

app.MapTus(
    "/raw-files",
    httpContext => Task.FromResult(new DefaultTusConfiguration
    {
        // The store AddHeadlessTus registered.
        Store = httpContext.RequestServices.GetRequiredService<ITusStore>(),
        MaxAllowedUploadSizeInBytesLong = 100L * 1024 * 1024,
        Expiration = new SlidingExpiration(TimeSpan.FromHours(1)),
        // Match the provider used by Headless TUS cleanup.
        FileLockProvider = httpContext.RequestServices.GetService<ITusFileLockProvider>()
            ?? tusdotnet.FileLocks.InMemoryFileLockProvider.Instance,
    }));
```

#### Expired-upload cleanup

tusdotnet only reports `Upload-Expires`. `AddHeadlessTus` registers a job, on by default, that removes expired uploads from the store.

- **What it removes.** Unfinished uploads past their `Expiration`, and finished uploads past the deadline `FinishedUploadRetention` gave them. A Headless store never reports a finished upload as expired to a tus client, and removes none without a deadline.
- **Observers first.** On a store that implements `ITusUploadLifecycleStore`, each upload's [observers](#removal-observers) run before its delete. One that throws keeps that upload for the next pass, logged at `Error`, and the pass goes on.
- **Schedule.** The first pass runs at host start, reclaiming uploads that expired while it was down, then each next one `Interval` after the previous pass ends, on the registered `TimeProvider`. Advancing a fake clock past many intervals at once runs one pass, not one per interval. A failed pass, for example before the bucket is provisioned, is logged and the next pass runs normally. A store with neither `ITusExpirationStore` nor `ITusUploadLifecycleStore` gets no passes.
- **Several nodes.** With `UseDistributedLocks`, a node runs a pass only when it takes the `{resourcePrefix}:expired-uploads-cleanup` lease. On TTL-backed lock providers (such as Redis), the lease lasts for 90% of the interval (capped at `2,147,483,646` ms, about 24.8 days) so the cluster sweeps about once per interval; on connection-scoped database lock providers (PostgreSQL, SQL Server), the lock is held for the duration of the pass and released when it finishes so no database connection is leaked. Without it, each node runs its own pass. A `UseFileSystem` folder that several nodes share needs `UseDistributedLocks` on every node that writes or sweeps it.
- **File system.** For each unfinished `UseFileSystem` candidate, cleanup tries the upload lock used by `MapHeadlessTus`. It skips a busy upload and checks again on a later pass. With the lock held, cleanup deletes the upload only if it still exists, is expired, and is incomplete. A `TusDiskStore` passed to `UseStore` gets tusdotnet's own `RemoveExpiredFilesAsync`, which takes no lock and tells no observer.
- **Azure and S3.** Azure conditions deletion on the blob ETag. S3 conditions deletion on the upload state object's ETag. A resume that changed the state after selection survives. A resume that has yet to change the state can still lose its expired upload.

#### Metrics

Upload endpoints record their metrics under the `Headless.Tus` meter (`TusDiagnostics.MeterName`). Subscribe with `metrics.AddTusInstrumentation()` (namespace `OpenTelemetry.Metrics`), or with `AddMeter` and the constant. `builder.AddHeadless()` with `OpenTelemetry.Enabled` already subscribes to every `Headless.*` meter. Nothing is recorded until something subscribes.

| Instrument | Kind | Unit | Attributes | Meaning |
| --- | --- | --- | --- | --- |
| `headless.tus.uploads.created` | Counter | `{upload}` | `headless.tus.endpoint` | An upload the endpoint created. |
| `headless.tus.uploads.finished` | Counter | `{upload}` | `headless.tus.endpoint` | An upload whose last byte the endpoint stored, whether by `PATCH`, in its creating request, or as an empty upload. |
| `headless.tus.uploads.refused` | Counter | `{request}` | `headless.tus.endpoint`, `headless.tus.refusal.stage` (`create`, `write`, `capacity`) | A request refused by the endpoint's [validation](#validation) rules or a validator at `create`, by the first-bytes check or a lowered `MaxSize` at `write`, or by a store with no room left for the upload at `capacity` ([Free-space floor](#free-space-floor)). A creating request that declares a length over `MaxSize` counts at `create`; a write that declares one does not. |
| `headless.tus.uploads.removed` | Counter | `{upload}` | `headless.tus.removal.reason` (`client_deleted`, `refused`, `expired`) | An upload its client deleted, one the endpoint removed after refusing its content, or the uploads a [cleanup](#expired-upload-cleanup) pass removed: unfinished ones past `Expiration` and finished ones past their retention deadline alike. `TusUpload.DeleteAsync` is not counted. |
| `headless.tus.bytes.received` | Counter | `By` | `headless.tus.endpoint` | Upload bytes the store took from a request. |
| `headless.tus.request.duration` | Histogram | `s` | `headless.tus.endpoint`, `http.request.method`, `http.response.status_code` | One request to a mapped endpoint, from routing to the end of the response. A method an endpoint does not serve is `_OTHER`, and an exception that escapes is `500`. |
| `headless.tus.cleanup.duration` | Histogram | `s` | `headless.tus.cleanup.result` (`success`, `failure`) | One cleanup pass this node ran. A pass another node claimed is not recorded. |

The endpoint attribute is the name the endpoint was declared with, `default` for the one declared without a name. No measurement carries a file id, an owner key, a tenant id, or a metadata value. For per-tenant or per-owner numbers, count in the application, for example in a [validator](#validation) or an [observer](#removal-observers).

**Verify:** run the host with `metrics.AddTusInstrumentation()` and the console or OTLP exporter, create and finish one upload, and read one `headless.tus.uploads.created` point, one `headless.tus.uploads.finished` point, `headless.tus.bytes.received` summing to the upload's length, and one `headless.tus.request.duration` point per request. In a test, record the meter with `TelemetryRecorder(TusDiagnostics.MeterName)` from `Headless.Testing` and assert on `recorder.Of("headless.tus.uploads.finished")`.

---

## Headless.Tus.Azure

`TusAzureStore` stores each upload as an Azure block blob. It supports Creation, Creation Defer Length, Concatenation, Expiration, Checksum (SHA1, SHA256, SHA512, MD5), Termination, and reading a file back (`GetFileAsync`).

### Setup

```bash
dotnet add package Headless.Tus.Azure
```

```csharp
using Azure.Storage.Blobs;
using Headless.Tus;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(new BlobServiceClient(builder.Configuration["Azure:Storage:ConnectionString"]));

builder.Services.AddHeadlessTus(tus =>
{
    tus.UseAzure(options =>
    {
        options.ContainerName = "uploads";
        options.BlobPrefix = "tus/";
    });

    tus.AddUploadEndpoint(options => options.MaxSize = 1024L * 1024 * 1024);
});

var app = builder.Build();

// No OwnedBy on the endpoint: the signed-in user owns each upload (ICurrentUser).
app.MapHeadlessTus("/files").RequireAuthorization();

app.Run();
```

Create the container as a deploy step: `dotnet MyApp.dll resources provision -k AzureBlob`. The kind's constant is `SetupTusAzure.ContainerResourceKind`.

`UseAzure` has a parameterless overload that binds `Headless:Tus:Azure` (`TusAzureStoreOptions.SectionPath`), plus `IConfiguration`, `Action<TusAzureStoreOptions>`, and `Action<TusAzureStoreOptions, IServiceProvider>` overloads. `Headless.Tus.Azure` ships a generated `ConfigurationSchema.json` for IDE completion. It needs a `BlobServiceClient` in DI, uses an `ITusAzureBlobHttpHeadersProvider` or `ITusFileIdProvider` the application registered, adds `IHttpContextAccessor`, and registers the `AzureBlob` provisioner named after `ContainerName`.

A store you construct yourself goes through `UseStore`, with no provisioner and no per-tenant layout. Pass it `httpContextAccessor` to read each blob once per tus request:

```csharp
using Azure.Storage.Blobs;
using Headless.Tus;

builder.Services.AddHeadlessTus(tus =>
{
    tus.UseStore(provider => new TusAzureStore(
        provider.GetRequiredService<BlobServiceClient>(),
        new TusAzureStoreOptions { ContainerName = "uploads", BlobPrefix = "tus/" },
        httpContextAccessor: provider.GetService<IHttpContextAccessor>()));

    tus.AddUploadEndpoint(options => options.MaxSize = 1024L * 1024 * 1024);
});
```

The constructor is `new TusAzureStore(blobServiceClient, options, blobHttpHeadersProvider, fileIdProvider, loggerFactory, timeProvider, httpContextAccessor)`. Every parameter after `options` is optional, and invalid options throw `ValidationException`.

**Verify:** `dotnet MyApp.dll resources verify -k AzureBlob` exits `0`. Invalid `TusAzureStoreOptions` fail the host start with `OptionsValidationException`.

Custom HTTP headers per upload:

```csharp
using System.Collections.Frozen;
using Azure.Storage.Blobs.Models;
using Headless.Tus;

public sealed class MyHeadersProvider : ITusAzureBlobHttpHeadersProvider
{
    // The client chooses "filetype", so store it only when it is a type this app serves safely.
    private static readonly FrozenSet<string> _ServedTypes = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "image/png",
        "image/jpeg",
        "application/pdf"
    );

    public ValueTask<BlobHttpHeaders> GetBlobHttpHeadersAsync(IReadOnlyDictionary<string, string> metadata)
    {
        var contentType = metadata.TryGetValue("filetype", out var fileType) && _ServedTypes.Contains(fileType)
            ? fileType
            : "application/octet-stream";

        return ValueTask.FromResult(new BlobHttpHeaders
        {
            ContentType = contentType,
            CacheControl = "private, max-age=3600",
        });
    }
}

// UseAzure keeps a provider the application registered.
builder.Services.AddSingleton<ITusAzureBlobHttpHeadersProvider, MyHeadersProvider>();
```

The headers apply at creation and on every later commit, so a custom content type survives each PATCH.

### Configuration

| `TusAzureStoreOptions` | Default | Notes |
| --- | --- | --- |
| `ContainerName` | `"tus-uploads"` | Azure Blob container. Required. |
| `BlobPrefix` | `"uploads/"` | Prefix of every blob name the store writes. Must not be empty or start with `/`. A missing trailing `/` is added. |
| `ContainerPublicAccessType` | `PublicAccessType.None` | Access type `resources provision` applies when it creates the container. Ignored for an existing one. |
| `EnableChunkSplitting` | `true` | Splits a PATCH body into several Azure blocks. |
| `BlobDefaultChunkSize` | 4 MB | Block size for medium uploads. 1 byte to 100 MB, and at most `BlobMaxChunkSize`. |
| `BlobMaxChunkSize` | 16 MB | Block size for uploads of 100 MB and more, and the per-request buffer for them. At most 100 MB, a memory cap the store sets (Azure allows 4,000 MiB per block). |
| `MaxNoSplitBufferSize` | 256 MB | With `EnableChunkSplitting = false`, the largest PATCH body the store buffers. 1 byte to about 2 GB. |
| `DeletePartialFilesOnConcat` | `false` | Deletes partial uploads after a final upload commits. The cleanup deletes what a failure or a stopped process left. Keep `false` when clients reuse partials. |

Block size by declared length: under 10 MB, `min(BlobDefaultChunkSize, length)`; 10 MB to 100 MB, `BlobDefaultChunkSize`; 100 MB and more, `BlobMaxChunkSize`.

### Design and runtime behavior

**Upload limits.**

- An upload holds at most 50,000 committed blocks, Azure's limit. A block size too small for a very large upload throws `TusStoreException` at commit. Raise the chunk sizes for fewer, larger blocks.
- With `EnableChunkSplitting = false`, the whole PATCH body is buffered and staged as one block. For a deferred-length upload, `MaxNoSplitBufferSize` and the request body limit are the only memory bounds. A larger body fails with `TusStoreException` (`400`). For a declared length, tusdotnet answers an over-length PATCH with `413` before buffering.
- `Upload-Metadata` is stored verbatim and returned byte for byte on HEAD. A value that is not printable ASCII, or metadata over about 7 KB (Azure allows 8 KB of blob metadata), fails with `TusStoreException`. A concatenation final also stores its partial ids. `CreateFinalFileAsync` throws `TusStoreException` when the metadata would leave fewer than 203 bytes of the 8 KB free, because a finished upload can still get an expiration, a retention deadline, and a consumer's claim.
- A file id must not start with `.`, contain `/`, `\`, `..`, `,`, or a control character, or start or end with whitespace. Every entry point rejects it with `TusStoreException`, besides the id provider's own `ValidateId`.

**Offsets and checksums.** The offset is the blob's committed length, so staged blocks never advance it. Both `Upload-Checksum` forms use a constant-time comparison. In the header form, blocks commit only after the checksum passes; on a mismatch they stay uncommitted and Azure removes them within 7 days. In the trailer form (`checksum-trailer`), data commits during the append, and a mismatch or a missing or faulty trailer rolls the chunk back.

**Unverified trailer chunks.** A chunk whose PATCH declares an `Upload-Checksum` trailer counts only after its checksum passes. Until then, HEAD, `GetUploadOffsetAsync`, `ITusUploads`, the expiration check, and `GetFileAsync` content all stop at the chunk's start. If the verification throws (a storage error during the check or the rollback) or the process stops first, the PATCH fails, HEAD reports the offset before the chunk, and the client resumes from there; the next PATCH discards the unverified bytes before it appends. A PATCH that declares the trailer but sends it empty, without disconnecting, is not verified, so its chunk counts at once. The store sees the declared trailer through the `IHttpContextAccessor` that `UseAzure` adds. A `TusAzureStore` constructed without one counts every committed chunk as soon as it commits.

**Upload length.** `SetUploadLengthAsync` sets a deferred length once. Repeating the same length does nothing; a different length throws `TusStoreException`, as does a length below the bytes the upload holds.

**Disconnects.** Reading the body follows the request token. Storing bytes already received runs to completion: a disconnected PATCH commits what arrived, and the expiration refresh and checksum verification run after the request token is cancelled. A checksum chunk that fully arrived and verified before the disconnect is committed. Expired-file deletion finishes once a file is enumerated, and a cancelled enumeration returns the files found so far.

**Expiration.** `GetExpirationAsync` returns `null` for a completed upload, so HEAD still reaches it after its window. A [retention deadline](#finished-upload-retention) is kept in the blob's `tus_finished_expiration` metadata entry, which HEAD responses and `TusUpload.Metadata` leave out. An upload created through `MapHeadlessTus` has its expiry from the write that creates the blob, and its deadline from the write that finishes the upload, so a process that stops in between loses neither. A chunk that still waits for its checksum trailer does not finish the upload and sets no deadline. Setting a later deadline or clearing it is one metadata write conditioned on the blob ETag. The cleanup reads it from the listing, calls the observers, and deletes the blob only if its ETag is unchanged, so an upload kept during the pass survives.

**Consumer claims.** [`TryConsumeAsync`](#consuming-an-upload) keeps its claim in the blob's `tus_claim_token` and `tus_claim_expiration` metadata entries, which HEAD responses and `TusUpload.Metadata` leave out, so it holds across every host that shares the container, with or without `UseDistributedLocks`. Claiming, each renewal, and the release cost one read and one metadata write each: at the default `ClaimDuration`, that is one renewal every 100 seconds while the callback runs. The removal is one read and one conditional delete, so it never stops halfway. A pass skips a claimed upload from the listing alone. An observer can be told about an upload that a consumer claims a moment later, and the upload then stays.

**Reading uploads.** A content stream goes on when only the blob's metadata changed while it was open, for example through a claim's renewal: after a dropped connection it downloads the rest. It throws `IOException` when the blob's length changed.

**Write fencing.** Every block-list commit and metadata write is conditioned on the blob ETag the request read. A stale request fails with `Azure.RequestFailedException` status `412`, which tusdotnet answers with `500` and the client retries. The expiration refresh instead re-reads and retries up to three times, so it does not fail a PATCH whose data already committed. A creation or a concatenation writes its blob only when no blob has its name. When the connection breaks after that write and the SDK sends it again, the store finds its own blob and goes on. With your own `ITusFileIdProvider`, the blob it finds can be another upload's, so the creation fails with `409` or `412` instead, and the client creates another upload. A tus `DELETE` and the deletion of partials are unconditional; the cleanup's deletes are conditional.

**Storage requests.** With the `IHttpContextAccessor` that `UseAzure` adds, the store reads a blob once per tus request: a HEAD costs one request, a creation with sliding expiration two, a PATCH five, a checksum-header PATCH six. A checksum-trailer PATCH adds the ranged read that verifies the chunk and, when the checksum passes, one metadata write. A retention adds no request to the PATCH that finishes an upload. The finished check made by the delete rule and `ITusUploads` reads the blob again. Without an accessor the store reads on every call and stays correct.

**Concatenation.** The final upload copies blocks server-side. When the server cannot (Azurite answers `501`; a private container answers `403` because the source has no SAS), the store downloads and re-uploads the data.

**Deleting partials.** With `DeletePartialFilesOnConcat`, the final upload's blob carries a `tus_delete_partials` metadata entry until its partials are gone. A partial that could not be deleted does not fail the concatenation. The next cleanup pass deletes it and removes the entry, without calling an expiration observer or counting the partial, so run the [cleanup](#expired-upload-cleanup) when you turn the option on. Deleting or consuming the final upload deletes the remaining partials first. When storage refuses one of them, that call throws and the final upload stays, so call it again. The option costs a concatenation one delete per partial and one metadata write. It also costs a delete one read when the store has not read the upload in that request.

**Tenant layout.** Under [tenant scoping](#tenant-scoping), the blob is `{BlobPrefix}.tenants/{tenant}/{id}`, for example `uploads/.tenants/acme/{id}`. The cleanup lists the whole prefix once and reads each upload's tenant from its blob name.

**Provisioning.** `resources provision` creates the container with `ContainerPublicAccessType`, so the serving host needs no container-create permission. A starting host checks the container with one request and holds the `warmup` readiness check until it exists; change that per kind with `ResourceProvisioningOptions.StartupChecks`. `resources purge` deletes the blobs under `BlobPrefix`, every tenant's included, and keeps the container. `resources delete` also deletes the container, only when nothing else is left in it.

---

## Headless.Tus.CloudflareR2

Dedicated Cloudflare R2 registration over `TusS3Store` (`Headless.Tus.S3`). Constructs an internal R2-tuned `IAmazonS3` client (`ForcePathStyle = true`, `AuthenticationRegion = "auto"`, `WHEN_REQUIRED` checksums) without registering an ambient `IAmazonS3` in DI, forces `Provider = TusS3Provider.R2`, and uses out-of-band R2 bucket provisioning safe for object-scoped API tokens.

### Setup

```bash
dotnet add package Headless.Tus.CloudflareR2
```

```csharp
using Headless.Tus;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessTus(tus =>
{
    tus.UseCloudflareR2(builder.Configuration.GetSection("Tus:R2"));

    tus.AddUploadEndpoint(options =>
    {
        options.MaxSize = 5L * 1024 * 1024 * 1024;
        // Below R2's 7-day multipart upload window. 24 hours is also the default.
        options.Expiration = TimeSpan.FromDays(1);
    });
});

var app = builder.Build();

app.MapHeadlessTus("/files").RequireAuthorization();

app.Run();
```

```json
{
  "Tus": {
    "R2": {
      "AccountId": "<cloudflare-account-id>",
      "AccessKeyId": "<r2-access-key-id>",
      "SecretAccessKey": "<r2-secret-access-key>",
      "Bucket": "tus-uploads",
      "Prefix": "uploads/"
    }
  }
}
```

`UseCloudflareR2` has a parameterless overload that binds `Headless:Tus:CloudflareR2` (`TusCloudflareR2StoreOptions.SectionPath`), plus `IConfiguration`, `Action<TusCloudflareR2StoreOptions>`, and `Action<TusCloudflareR2StoreOptions, IServiceProvider>` overloads. `Headless.Tus.CloudflareR2` ships a generated `ConfigurationSchema.json` for IDE completion. It leaves `IAmazonS3` unregistered in DI so hosts using AWS S3 elsewhere do not collide, honors an application-registered `ITusS3ObjectHeadersProvider` or `ITusFileIdProvider`, adds `IHttpContextAccessor`, and registers the `S3Bucket` provisioner named after `Bucket`.

**Verify:** Create the R2 bucket out of band first (Cloudflare dashboard, Wrangler, or Terraform). `dotnet MyApp.dll resources provision -k S3Bucket` and `resources verify -k S3Bucket` both verify bucket reachability via `ListObjectsV2(MaxKeys = 1)` without calling `PutBucket`, and `resources delete -k S3Bucket` purges store objects without calling `DeleteBucket`. Until the bucket exists, a started host's readiness endpoint reports the `warmup` check `Unhealthy` naming it. Invalid `TusCloudflareR2StoreOptions` fail host start with `OptionsValidationException`.

### Configuration

`TusCloudflareR2StoreOptions` exposes all `TusS3StoreOptions` settings ([Headless.Tus.S3 Configuration](#configuration-3), except `Provider`, which is forced to `TusS3Provider.R2`) plus Cloudflare R2 connection settings:

| `TusCloudflareR2StoreOptions` | Default | Notes |
| --- | --- | --- |
| `AccountId` | `""` | Required. Cloudflare account id (valid single DNS label: letters, digits, and hyphens, up to 63 chars) used to build the R2 S3 endpoint. |
| `AccessKeyId` | `""` | Required. R2 S3 API access key id. |
| `SecretAccessKey` | `""` | Required. R2 S3 API secret access key. |
| `Jurisdiction` | `TusCloudflareR2Jurisdiction.Default` | `Default` (global), `EuropeanUnion` (`.eu`), or `FedRamp` (`.fedramp`). Ignored when `EndpointUrl` is set. |
| `EndpointUrl` | `null` | An absolute HTTPS URL without userinfo, query or fragment. `{0}` expands to `AccountId`. For a local emulator you may use HTTP on loopback, for example `http://127.0.0.1:9000`. |

Runtime behavior (object layout, length limits, write fencing, 7-day R2 multipart upload lifetime, retention, and storage request counts) is shared with `TusS3Store` — see [Headless.Tus.S3](#headlesstuss3).

---

## Headless.Tus.S3

`TusS3Store` stores each upload as one S3 multipart upload, in Amazon S3, Cloudflare R2, or an S3-compatible server such as MinIO or RustFS. It supports Creation (with upload), Creation Defer Length up to a cap, Concatenation, Expiration, Termination, and reading a file back. It does not support Checksum, so tusdotnet does not advertise it. Use `Headless.Tus.Azure` when clients send `Upload-Checksum`.

### Setup

```bash
dotnet add package Headless.Tus.S3
```

For Cloudflare R2 without manual `IAmazonS3` registration, install [`Headless.Tus.CloudflareR2`](#headlesstuscloudflarer2) and call `UseCloudflareR2`. For Amazon S3 (`new AmazonS3Client()`, default `Provider = TusS3Provider.Aws`) or an S3-compatible server (MinIO, Ceph RGW, RustFS), register `IAmazonS3` configured as the [client settings](#s3-client-settings) table says, then call `UseS3`:

```csharp
using Headless.Tus;

builder.Services.AddHeadlessTus(tus =>
{
    tus.UseS3(builder.Configuration.GetSection("Tus"));
    tus.AddUploadEndpoint(options => options.MaxSize = 5L * 1024 * 1024 * 1024);
});
```

```json
{
  "Tus": {
    "Bucket": "tus-uploads",
    "Prefix": "uploads/",
    "Provider": "S3Compatible"
  }
}
```

Create the bucket as a deploy step: `dotnet MyApp.dll resources provision -k S3Bucket`. The kind's constant is `SetupTusS3.BucketResourceKind`.

`UseS3` has a parameterless overload that binds `Headless:Tus:S3` (`TusS3StoreOptions.SectionPath`), plus `IConfiguration`, `Action<TusS3StoreOptions>`, and `Action<TusS3StoreOptions, IServiceProvider>` overloads. `Headless.Tus.S3` ships a generated `ConfigurationSchema.json` for IDE completion. It resolves `IAmazonS3` from DI and does not configure it, uses an `ITusS3ObjectHeadersProvider` or `ITusFileIdProvider` the application registered, adds `IHttpContextAccessor`, and registers the `S3Bucket` provisioner named after `Bucket`. A store you construct, `new TusS3Store(s3, options, objectHeadersProvider, fileIdProvider, loggerFactory, timeProvider, httpContextAccessor)`, goes through `UseStore` with no provisioner and no per-tenant layout. Every parameter after `options` is optional, and invalid options throw `ValidationException`.

**Verify:** For S3 / S3-compatible servers, `dotnet MyApp.dll resources provision -k S3Bucket` creates the bucket and reports `Ok`, and `resources verify -k S3Bucket` exits `0`. For `Provider = TusS3Provider.R2`, create the bucket out of band first (Cloudflare dashboard, Wrangler, or Terraform); `resources provision -k S3Bucket` and `resources verify -k S3Bucket` both verify bucket reachability via `ListObjectsV2(MaxKeys = 1)` without calling `PutBucket`, and `resources delete -k S3Bucket` purges store objects without calling `DeleteBucket`. Until the bucket exists, a started host's readiness endpoint reports the `warmup` check `Unhealthy` naming it. Invalid `TusS3StoreOptions` fail host start with `OptionsValidationException`.

Custom headers on the finished object:

```csharp
using System.Net.Http.Headers;
using Headless.Tus;

public sealed class DownloadHeadersProvider : ITusS3ObjectHeadersProvider
{
    private readonly DefaultTusS3ObjectHeadersProvider _default = new();

    public async ValueTask<TusS3ObjectHeaders> GetObjectHeadersAsync(IReadOnlyDictionary<string, string> metadata)
    {
        // Content-Type stays application/octet-stream; see Default content type.
        var headers = await _default.GetObjectHeadersAsync(metadata);

        if (!metadata.TryGetValue("filename", out var fileName) || string.IsNullOrWhiteSpace(fileName))
        {
            return headers;
        }

        // The header type encodes the client-supplied name instead of pasting it into the header raw.
        var disposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = fileName };

        return headers with { ContentDisposition = disposition.ToString() };
    }
}

// UseS3 keeps a provider the application registered.
builder.Services.AddSingleton<ITusS3ObjectHeadersProvider, DownloadHeadersProvider>();
```

`TusS3ObjectHeaders` carries `ContentType`, `CacheControl`, `ContentDisposition`, `ContentEncoding`, and `ContentLanguage`. They are fixed when the multipart upload starts and cannot change without copying the object. Metadata values are client input: validate or encode them before they become stored response headers.

### Configuration

| `TusS3StoreOptions` | Default | Notes |
| --- | --- | --- |
| `Bucket` | `""` | Required. |
| `Prefix` | `"uploads/"` | The key prefix the store owns. Must not be empty. A missing trailing `/` is added. Share it with no other writer, because `resources purge` deletes objects there. |
| `Provider` | `TusS3Provider.Aws` | `Aws`, `S3Compatible`, or `R2`. Sets per-request settings and, for `R2`, the default `MultipartUploadLifetime`. |
| `PartSize` | 8 MiB | Part size for a deferred-length upload, and the minimum for a known length. At least 5 MiB. Sets the deferred-length cap. |
| `MaxPartSize` | 64 MiB | Largest part size for a long known-length upload. At least `PartSize`, at most 1 GiB. Sets the largest accepted length. |
| `MaxConcurrentPartUploads` | `2` | Parts one PATCH uploads in parallel. At least 1. |
| `PartClaimWindow` | `64` | Part numbers one state write reserves. 1 to 250. A wider window lowers both length limits. |
| `MaxTailSegments` | `16` | Tail segments an upload holds before the store merges them. At least 1. |
| `PersistTimeout` | 30 seconds | How long the store keeps storing received bytes after a client disconnects. Must be positive and at most about 49.7 days (`4,294,967,294` ms). Keep it below the distributed lock lease. |
| `MultipartUploadLifetime` | `null` (7 days with `Provider = R2`) | When the server aborts an incomplete multipart upload. Set it to match a bucket abort rule. Must be positive and at most 3,650 days when set. |

### Design and runtime behavior

#### S3 client settings

The app registers `IAmazonS3`, and registration does not check its settings:

| Server | `ServiceURL` | `ForcePathStyle` | `AuthenticationRegion` | Checksum settings | `Provider` |
| --- | --- | --- | --- | --- | --- |
| Cloudflare R2 | `https://<account-id>.r2.cloudflarestorage.com` | `true` | `auto` | `WHEN_REQUIRED` (required) | `R2` |
| Amazon S3 | SDK default | SDK default | SDK default | SDK default | `Aws` |
| MinIO or another S3-compatible server | The server URL; `http` allowed | `true` | The server's region, often `us-east-1` | `WHEN_REQUIRED` (most servers reject the SDK's default CRC checksums) | `S3Compatible` |

Every write sends a plain `Content-Length` body. `R2` skips the payload hash over HTTPS. For an HTTP loopback `ServiceURL` it signs both objects and parts so the AWS SDK accepts local writes. The seven-day R2 lifetime and verification-only provisioning still apply. `S3Compatible` keeps payloads signed. `Aws` keeps the SDK default.

Set the client's `Timeout` and `MaxErrorRetry` deliberately. Completion, the expiry refresh, and the cleanup removals ignore cancellation, so the client's timeout and retry count are the only bound on a call to a slow or unreachable server.

R2 is tested against a real R2 bucket, Amazon S3 against LocalStack. MinIO is supported as an S3-compatible server; its upstream repository was archived in April 2026.

Any `S3Compatible` server must enforce conditional `PutObject` (`If-None-Match`, `If-Match`) and conditional `CopyObject` (`x-amz-copy-source-if-match`), which completion uses to publish the completed record only while the committing state's ETag still matches. The capability probes cover AWS S3, RustFS, LocalStack, and Cloudflare R2. A server that ignores `x-amz-copy-source-if-match` allows a stalled completion to copy a state object that cleanup already claimed into the completed record instead of rejecting the copy up front, and a server that also ignores `If-Match` on `PutObject` loses write fencing and can leave a completed record pointing at a deleted object.

**Object layout.** For file id `{id}`: `{Prefix}{id}` is the finished object; `{Prefix}.tus/{id}/info` is the JSON state of an incomplete upload (length, part size, metadata, expiry, committed parts); `{Prefix}.tus/{id}/seg/...` holds tail segments, bytes that do not yet fill a part; `{Prefix}.tus-completed/{id}` is the record a completed upload keeps. Under [tenant scoping](#tenant-scoping) these become `{Prefix}.tenants/{tenant}/{id}`, `{Prefix}.tus/.tenants/{tenant}/{id}/...`, and `{Prefix}.tus-completed/.tenants/{tenant}/{id}`. The tus metadata lives in the state object, so S3's 2 KB user-metadata limit does not apply. The store rejects a file id that starts with `.`, contains `/`, `\`, or a control character, or starts or ends with whitespace, with `TusStoreException`.

**Length limits.** S3 and R2 allow 10,000 parts per multipart upload, and R2 needs every part except the last to be the same size. The store fixes the part size at creation and holds four claim windows in reserve, so an upload spans at most `10,000 − 4 × PartClaimWindow` parts: 9,744 at the defaults.

- **Known length.** The part size is the larger of `PartSize` and the length divided by the part budget, rounded up to 1 MiB. The largest accepted length is the part budget × `MaxPartSize`: 623,616 MiB (about 609 GiB) at the defaults. Creation rejects a longer upload with `TusStoreException` (`400`).
- **Deferred length.** The part budget × `PartSize`: 77,952 MiB (about 76 GiB) at the defaults. Declaring or appending past it fails with `TusStoreException`. Raising `PartSize` raises the cap and the memory each PATCH holds.

**Memory.** A client may send chunks of any size, below 5 MiB included: bytes that do not fill a part become tail segments, read back into the next part. One PATCH holds at most `MaxConcurrentPartUploads` + 1 part buffers, each the part size rounded up to a power of two (6 MiB parts take 8 MiB buffers). The store writes nothing to local disk.

**Disconnects.** After a disconnect the store still stores every byte it received, bounded by `PersistTimeout`. Keep `PersistTimeout` below the `IDistributedLock` lease, or a lock failover can start a second writer while the first is still storing, and the write fencing fails one of them.

**Write fencing.** Creation writes the state object only when it does not exist, and every later write is conditioned on the ETag the request read. When the connection breaks after the state object was written and the SDK sends it again, the store finds its own state and goes on. With your own `ITusFileIdProvider`, the state it finds can be another upload's, so the creation fails with `412` or `409` instead, and the client creates another upload. With such a provider, a creation or a concatenation also first reads whether a finished upload has the id, and throws `InvalidOperationException` when one does. That read reserves nothing, so an upload that finishes under the same id right after it is not caught. A stale request fails with `AmazonS3Exception` (`412 PreconditionFailed`, `409 ConditionalRequestConflict`, or `404 NoSuchKey`), which tusdotnet answers with `500`, and the client retries from HEAD. A PATCH reserves its part numbers before uploading any part, so a stale writer fails before it can replace a part on R2.

**Completion.** The final PATCH completes the multipart upload, writes the completed record, and deletes the state object. If completion is interrupted, HEAD reports the offset from before the final PATCH; the client sends it again, the store finishes, and tusdotnet raises `OnFileCompleteAsync`. The retention deadline then counts from that second request. An empty upload completes the same way inside its creating request, so its state object exists until that request ends. When the process stops first, `{Prefix}.tus/{id}/info`, and possibly an empty object at `{Prefix}{id}`, stay behind. The cleanup removes both once the upload is past its `Expiration` (24 hours when no upload endpoint created it). When the process stopped later, while recording the finished object, the cleanup also waits until an hour after that step. If the cleanup claimed the upload first, the final PATCH fails with a retryable `500` and leaves no finished object.

**Concatenation.** The store builds the final upload inside `CreateFinalFileAsync`, copies parts server-side, accepts partials of any size, and keeps the partials. While it builds, `{Prefix}.tus/{id}/info` holds the build's state, as for an upload in progress. A build that fails removes what it wrote. When the process stops during the build, the cleanup removes the state, the open multipart upload, and the finished object on its first pass at least 24 hours after the build started. It calls no expiration observer and does not count the build, because no client ever received its id. A client that disconnects while parts are copied stops the build. The partials stay in every case, so the client can send the concatenation again. A build that runs for more than 24 hours can lose to the cleanup, and `CreateFinalFileAsync` then throws `AmazonS3Exception`.

**Aborted multipart uploads.** R2 aborts an incomplete multipart upload 7 days after creation by default. With `Provider = R2` and no `MultipartUploadLifetime`, the store applies the same 7 days: once they pass since the first part, the upload reads as missing (`404`) and the cleanup removes it. An upload whose final PATCH already completed the multipart upload stays reachable. Finish an R2 upload within 7 days of its first part, and keep the endpoint's `Expiration` below that. When the server reports the multipart upload gone (`NoSuchUpload`), the store answers with `TusStoreException`, never a corrupt upload. The store never edits bucket lifecycle rules: when a rule changes R2's window, or a bucket elsewhere has an abort rule, set `MultipartUploadLifetime` to match.

**Provisioning.** On Amazon S3 and S3-compatible servers, `resources provision -k S3Bucket` creates the bucket (a bucket the account already owns counts as created), and `resources delete` purges store objects then deletes the bucket when no foreign objects remain. On Cloudflare R2 (`UseCloudflareR2` or `Provider = TusS3Provider.R2`), buckets are treated as out-of-band infrastructure so object-scoped R2 API tokens work cleanly: `resources provision -k S3Bucket` verifies bucket existence via `ListObjectsV2(MaxKeys = 1)` without calling `PutBucket` (throwing `ResourceProvisioningException` with out-of-band creation guidance if missing), `resources delete` purges store objects and skips `DeleteBucket`, and `403 AccessDenied` maps to an actionable `ResourceProvisioningException`. On every provider, a starting host checks the bucket with one `ListObjectsV2` call and holds the `warmup` readiness check until it exists, and `resources purge` deletes only the store's objects under `Prefix` (working sets, completed records, the finished objects they name, and retention markers, every tenant's included) while keeping the bucket and foreign objects.

**Storage requests.** With the `IHttpContextAccessor` that `UseS3` adds, the store reads an upload's state once per tus request. Without one it reads on every call and stays correct. R2 and S3 bill per operation:

| tus operation | Storage requests |
| --- | --- |
| HEAD, incomplete upload | 1 |
| HEAD, completed upload | 2 |
| Creation | 1, plus 1 when expiration is on under raw `MapTus` |
| Creation of an empty upload | 6, plus 1 with a retention |
| PATCH that only adds a tail segment | 3 |
| PATCH that writes N parts | N + 4 + ⌈N / 64⌉, plus 1 per tail segment read back, plus 1 on the first part-writing PATCH |
| Final PATCH, on top of its append | 5, plus 1 delete, plus 1 with a retention |
| Concatenation of N partials, final upload of at most one part | 3N + 6 |
| Concatenation of N partials into M parts | 2N + M + 8, plus 1 read per partial that a part spanning several partials takes bytes from |
| Cleanup pass | 1 listing per 1,000 in-progress uploads and 1 read per in-progress upload, plus 1 listing when a tenant has an upload in progress. A pass that removes uploads adds 1 multipart-upload listing page and the deletes. Completed uploads cost nothing. |

Under raw `MapTus` with a sliding expiration, the first writing PATCH after creation costs one more state write to refresh the expiry. An upload created through `MapHeadlessTus` stores its expiry and its window in the creating write. With your own `ITusFileIdProvider`, a creation and a concatenation cost 1 more read each.

**Cleanup.** The pass lists every tenant's in-progress uploads, reads each state object, and skips an upload a request changed since the read. An upload stuck mid-completion is removed, with its finished object when one exists, once it is past its earlier expiry. When it stopped while recording its finished object, the pass also waits until an hour after that step. The pass also aborts a leaked multipart upload, older than one hour, on the key of an upload it read. MinIO lists multipart uploads only by exact key, so there the pass finds none; a tus `DELETE` still aborts them, and a bucket abort rule covers the rest.

**Finished-upload retention.** A [retention deadline](#finished-upload-retention) is part of the upload's completed record from its first write, and an empty marker object at `{Prefix}.tus-expiring/{yyyyMMddHHmmss}/{id}` (with `.tenants/{tenant}/` before the id for a tenant's upload) lets the cleanup find due uploads by listing one folder, without reading the uploads that are kept or not yet due. Finishing an upload on an endpoint with a retention costs 1 more request, `KeepAsync` 3, and a pass 1 listing per 1,000 markers plus 3 requests and the deletes per due upload. A pass leaves an upload whose completion was interrupted to its client, even when an earlier attempt already recorded a deadline that has passed. The pass commits an upload's removal in its record before it calls the observers. From then on the upload is on its way out: `KeepAsync` throws, no consumer can claim it, and an observer that throws only postpones the delete to the next pass. Until the delete, `ITusUploads` still finds the upload and reads its content. `TusUpload.DeleteAsync` deletes the content first and the record after it, and a caller that cancels once the deletes started does not stop them. A process that stops between the two leaves an upload that `ITusUploads` still finds and whose content is gone. Call `DeleteAsync` again to remove it. The cleanup removes it too once its deadline passes, but never when it has none. `DeleteAsync` and a deadline that was replaced leave a marker that names nothing. The first pass after the marker's time removes it and logs at `Debug`. Do not put a bucket lifecycle rule on `.tus-expiring/`: deleting a marker early makes its upload permanent.

**Consumer claims.** [`TryConsumeAsync`](#consuming-an-upload) keeps its claim in the upload's completed record, so it holds across every host that shares the bucket, with or without `UseDistributedLocks`. Claiming costs 2 reads and 1 write. Each renewal and the release cost 1 read and 1 write: at the default `ClaimDuration`, that is one renewal every 100 seconds while the callback runs. The removal costs 1 read, up to 2 writes, and the deletes. A pass leaves a claimed upload alone, whatever its deadline. When a process stops halfway through the removal, nobody can claim or keep the upload any more, and the cleanup deletes what is left on its first pass at least five minutes later, without calling an expiration observer. Keep the cleanup running on at least one host even when no endpoint has a retention. An upload whose final request was interrupted cannot be claimed until its client repeats that request.

**Reading uploads.** `GetFileAsync` returns `null` for an unknown or removed upload. For an incomplete upload it returns the metadata, but `GetContentAsync` throws `InvalidOperationException`, because S3 does not serve the parts of an incomplete multipart upload. A finished upload streams from the finished object, through `GetContentAsync` inside `OnFileCompleteAsync` or through `TusUpload.OpenContentAsync`.

---

## Headless.Tus.FileSystem

`TusFileSystemStore` keeps each upload as files in a folder on a local disk or a volume the hosts mount. It runs tusdotnet's disk store for the protocol and adds what a production host needs: [finished-upload retention](#finished-upload-retention) and [removal observers](#removal-observers), a folder per tenant, a free-space floor, and a cleanup that never deletes an upload a request is writing. It supports Creation (with upload), Creation Defer Length, Checksum (`sha1`), Concatenation, Expiration, Termination, and reading a file back, unfinished uploads included.

### Setup

```bash
dotnet add package Headless.Tus.FileSystem
```

```csharp
using Headless.Tus;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessTus(tus =>
{
    tus.UseFileSystem(options =>
    {
        options.BaseDirectoryPath = "/var/lib/app/uploads";
        // Refuse a create with 507 once the volume would keep less than 10 GiB free.
        options.MinimumFreeBytes = 10L * 1024 * 1024 * 1024;
    });

    tus.AddUploadEndpoint(options => options.MaxSize = 1024L * 1024 * 1024);
});

var app = builder.Build();

app.MapHeadlessTus("/files").RequireAuthorization();

app.Run();
```

Create the folder as a deploy step: `dotnet MyApp.dll resources provision -k TusDirectory`. The kind's constant is `SetupTusFileSystem.DirectoryResourceKind`. A development or test host can call `services.AddDeployStepsOnStartup()` instead.

`UseFileSystem` has a parameterless overload that binds `Headless:Tus:FileSystem` (`TusFileSystemStoreOptions.SectionPath`), plus `IConfiguration`, `Action<TusFileSystemStoreOptions>`, and `Action<TusFileSystemStoreOptions, IServiceProvider>` overloads. `Headless.Tus.FileSystem` ships a generated `ConfigurationSchema.json` for IDE completion. It uses an `ITusFileIdProvider` or `ITusFileLockProvider` the application registered (`UseDistributedLocks` registers the second), adds `IHttpContextAccessor`, and registers the `TusDirectory` provisioner named after `BaseDirectoryPath`. A store you construct, `new TusFileSystemStore(options, fileIdProvider, fileLockProvider, loggerFactory, timeProvider, httpContextAccessor)`, goes through `UseStore` with no provisioner and no per-tenant folders. Every parameter after `options` is optional, and invalid options throw `ValidationException`.

**Verify:** `dotnet MyApp.dll resources provision -k TusDirectory` reports `Ok`, and `resources verify -k TusDirectory` exits `0`. Until the folder exists and the host can write to it, a started host's readiness endpoint reports the `warmup` check `Unhealthy` naming the folder. Invalid `TusFileSystemStoreOptions` fail the host start with `OptionsValidationException`.

### Configuration

| `TusFileSystemStoreOptions` | Default | Notes |
| --- | --- | --- |
| `BaseDirectoryPath` | `""` | Required. An absolute path. The store owns everything under it: `resources purge` and `resources delete` remove the folder's whole content. |
| `MinimumFreeBytes` | `null` (no check) | The free bytes the store keeps on the folder's volume. A create that would leave less answers `507 Insufficient Storage`. Must be positive when set ([Free-space floor](#free-space-floor)). |
| `RestrictDirectoryAccess` | `true` | Creates the root and every tenant folder with mode `0700`, so only the host's account can read them. Ignored on Windows. |
| `OrphanGracePeriod` | 24 hours | How long an upload a crash left half-created stays before the cleanup removes it, measured from its last write. Must be positive. |

### Design and runtime behavior

**Topologies.** One host owns the folder, or several hosts mount one shared volume and every one of them calls `UseDistributedLocks`. A shared volume needs a file system whose exclusive create is atomic, such as a local disk, NFSv4, or Amazon EFS. Do not put hosts that each have their own folder behind one load balancer: a `PATCH` that reaches another host answers `404`.

**Folder layout.** For file id `{id}`, `{root}/{id}` holds the bytes. tusdotnet keeps the upload's state beside it in `{id}.uploadlength`, `{id}.metadata`, `{id}.expiration`, `{id}.uploadconcat`, `{id}.chunkstart`, and `{id}.chunkcomplete`. The store adds `{id}.retention` (the retention deadline, or `pending` and the retention until the finish is recorded), `{id}.reserved` (the room a deferred-length upload holds), `{id}.claim` (the claim of the upload's consumer), `{id}.unverified` (where a chunk starts whose declared checksum has no answer yet), and `{id}.removing` (a removal that was decided and must be finished). Under [tenant scoping](#tenant-scoping), a tenant's files live in `{root}/.tenants/{tenant}/`. Put nothing else in the folder: the cleanup reads every file name without a dot as an upload, and deletes an `{id}.*` file of these kinds when the folder has no `{id}`. Stop the hosts before you restore the folder from a backup, so that no pass runs before the restore has written every `{id}`.

**Folder access.** With `RestrictDirectoryAccess`, the provisioner and the first upload of a tenant create their folder with mode `0700`, and provisioning narrows a root that already existed. Files get the process umask, so the folder's mode is what keeps other local accounts out.

#### Free-space floor

With `MinimumFreeBytes` set, a creating request is refused with `507` and creates nothing when the volume's free bytes, minus what every unfinished upload still owes, minus what other creating requests reserved, minus the new upload's length, would fall below the floor. A deferred-length upload counts as the endpoint's `MaxSize` until it finishes or is removed. The refusal is counted in `headless.tus.uploads.refused` with `headless.tus.refusal.stage` set to `capacity`.

- **It is a floor, not a quota.** Each create reserves its full length until the upload finishes, expires, or is deleted, so one signed-in caller can hold every tenant's headroom with creates it never writes to. Pair the floor with an `ITusUploadValidator` that caps each owner's unfinished uploads, for example `TusUploadValidationResult.Failure(429, "Too many uploads in progress.")`.
- **Exact within one process.** Hosts that share a volume each count the reservations their own requests hold, so two hosts can admit creates that fit only alone. Leave room for that in the floor.
- **The volume's own numbers.** Free bytes come from the volume the root lives on. Space other programs use or free counts as it happens.

**Verify:** with `MinimumFreeBytes` above the volume's free space, a creating `POST` answers `507` and leaves no file in the folder.

#### Retention and cleanup

- **Retention.** `TusUpload.KeepAsync` and a retention deadline work as on the other stores ([Finished-upload retention](#finished-upload-retention)). The deadline is a file beside the upload, so it survives a restart, and the cleanup judges it on the registered `TimeProvider`. The file exists from the creation on. If the process stops between the last byte and the exact deadline, the deadline is the data file's last write plus the retention, so do not touch the data files' timestamps, for example with a restore that resets them.
- **A removal that started is finished.** A pass marks a finished upload past its deadline before it calls the observers. From then on `KeepAsync` throws `InvalidOperationException`, `TryConsumeAsync` reports the upload as unavailable, and an observer that throws only postpones the delete to the next pass. The next pass finishes a removal whose process crashed. When a consumer started that removal, no observer is told, because the upload was consumed and did not expire.
- **A delete that stopped is finished.** Every delete removes the upload's bytes first, and from then on the upload does not exist. If the process stops before the files beside them are gone, the next pass deletes those and tells no observer that the upload expired. `RemoveExpiredFilesAsync`, which a raw `MapTus` host calls itself, does the same for the folder of the current call.
- **Unverified chunks.** The bytes of a chunk sent with `Upload-Checksum`, as a header or as a trailer, reach the data file before tusdotnet verifies them. Until the verification accepts them, `HEAD`, `GetUploadOffsetAsync`, and the content that `GetFileAsync` returns end where the chunk starts, and the upload is not finished: it cannot be consumed, and only its expiration removes it. If the process stops before the verification, the client resumes at the chunk's start, and its next `PATCH` replaces the bytes. For a trailer, the store must see the request: `UseFileSystem` wires that, and a store you construct yourself needs the `httpContextAccessor` argument.
- **Consumers on several hosts.** The claim is a file beside the upload, and hosts that share a volume change it under the lock `UseDistributedLocks` provides. Without that, two hosts can consume one upload at once.
- **Unfinished uploads.** The pass takes each candidate's upload lock without waiting, checks again that it is still expired and unfinished, and skips one a request holds. Expiry is judged on the registered `TimeProvider`.
- **Half-created uploads.** A crash between tusdotnet's file writes can leave an upload with no metadata or no expiration, which no client can resume. The pass removes it once its last write is older than `OrphanGracePeriod`.
- **Every tenant.** The pass walks the root and every tenant folder with no ambient tenant. The tus `ITusExpirationStore` members cover only the folder of the current call.

**Moving from `TusDiskStore`.** Point `BaseDirectoryPath` at the folder `UseStore(new TusDiskStore(...))` used, then run `resources provision -k TusDirectory` to narrow its mode. Uploads in flight keep working. A finished upload from before the move has no deadline and stays until the application deletes it. Do not turn on `ScopeByTenant()` in the same release: the root's uploads then answer `404` to every tenant request, and only the unfinished ones expire into the cleanup.

---

## Headless.Tus.DistributedLocks

`UseDistributedLocks` registers an `ITusFileLockProvider` over `IDistributedLock`: one request per upload across nodes, cross-node `ITusUploads` lookups, and the cleanup on one node per interval.

### Setup

```bash
dotnet add package Headless.Tus.DistributedLocks
```

```csharp
using Headless.DistributedLocks;
using Headless.Tus;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

// 1. A Headless distributed lock backend (Redis shown; any backend works).
builder.Services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

// 2. Select the lock provider beside the store.
builder.Services.AddHeadlessTus(tus =>
{
    tus.UseS3(options => options.Bucket = "tus-uploads"); // or UseAzure
    tus.UseDistributedLocks();
    tus.AddUploadEndpoint(options => options.MaxSize = 1024L * 1024 * 1024);
});

var app = builder.Build();

// 3. The mapped endpoint uses the lock provider with no further wiring.
app.MapHeadlessTus("/files").RequireAuthorization();

app.Run();
```

A raw `MapTus` endpoint does not pick the provider up: set `FileLockProvider` in its factory ([Raw MapTus](#raw-maptus)).

**Verify:** start two PATCH requests for the same upload at once. The second gets `423 Locked`. Resolving `ITusFileLockProvider` throws when no `IDistributedLock` is registered.

### Configuration

`UseDistributedLocks(string resourcePrefix = "tus-file-lock")` is the only setting. An upload's lock resource is `{resourcePrefix}-{fileId}`, and the cleanup lease is `{resourcePrefix}:expired-uploads-cleanup`. When several applications share one `IDistributedLock` backend, give each its own prefix so equal file ids do not contend.

### Design and runtime behavior

- `ITusFileLockProvider` is a singleton. `IDistributedLock` resolves once the host is built, so the order of `AddHeadlessDistributedLocks` and `AddHeadlessTus` does not matter.
- A lock attempt does not wait. When another node holds the upload, tusdotnet answers `423 Locked`, and `ITusUploads.FindAsync` returns `null`.
- The lease does not expire while held and extends itself. A crashed holder's lease expires, freeing the upload.
- The lock implements `ITusLeasedFileLock` and forwards `IDistributedLease.LostToken` to tusdotnet, which aborts an in-flight write with `409 Conflict` once lease loss is observed (including through the snapshot-refreshing wrapper used by Azure and S3 stores). Writes that landed before loss was observed still rely on the store's write fencing, which rejects a stale write with a retryable `500`. What the application does with a finished upload has no such fence, so keep that step safe to repeat.
