---
domain: API & Web
packages: DataProtection.Blobs
---

# Data Protection keys in blob storage

> Part of [API & Web](../api.md). Persist the ASP.NET Core Data Protection key ring to any `IBlobStorage` provider.

## Headless.DataProtection.Blobs

Persists ASP.NET Core Data Protection keys to any `IBlobStorage` provider.

### API and behavior

- `PersistKeysToBlobStorage()` on `IDataProtectionBuilder`, with overloads for the registered `IBlobStorage`, an explicit instance, a factory, and a keyed store (`serviceKey`).
- Stores the key ring in the container that `BlobStorageDataProtectionOptions.ContainerName` names (default `DataProtection`).
- Registers the `DataProtectionKeys` resource (`BlobStorageDataProtectionOptions.KeysResourceKind`). The `resources provision` deploy step creates the container and the first key. A running host never creates the container.
- A starting host verifies the resource and keeps the `warmup` readiness check `Unhealthy` until the container exists and holds a key.
- `ValidateKeyRing()`: opt-in check that runs after the host starts and keeps the host unready until Data Protection can read a key from the ring. It only reads.
- `AddDataProtectionKeyRing()`: opt-in readiness health check that re-checks the key store on every probe. By default it only reads.
- Key-ring reads are bounded to 1 MiB per XML blob, 1,000 blobs, and 16 MiB of XML in total. DTD processing is prohibited. Exceeding any limit aborts the whole key-ring load, and so does a blob that cannot be read, so a running host keeps the ring it already loaded instead of losing a key. Malformed XML within the limits is skipped.

### Install

```bash
dotnet add package Headless.DataProtection.Blobs
```

### Setup and use

```csharp
var builder = WebApplication.CreateBuilder(args);

// Resolves the registered IBlobStorage (and IBlobContainerManager, when present); register a blob provider first.
builder.Services.AddDataProtection()
    .PersistKeysToBlobStorage()
    // Opt-in: read the key ring through Data Protection after the start and stay unready until it loads a key.
    .ValidateKeyRing();

// Opt-in continuous check: re-reads the key store on every health probe.
builder.Services.AddHealthChecks().AddDataProtectionKeyRing();

// Or with an explicit storage instance and no manager. For a provisioning-requiring backend this throws at config
// time unless you acknowledge that the key container exists. See Configuration.
builder.Services.AddDataProtection().PersistKeysToBlobStorage(storageInstance, provisioning: BlobContainerProvisioning.PreProvisioned);

// Or with an explicit storage instance and container manager ('resources provision' creates the container with it)
builder.Services.AddDataProtection().PersistKeysToBlobStorage(storageInstance, containerManager);

// Or with a factory
builder.Services.AddDataProtection().PersistKeysToBlobStorage(sp => sp.GetRequiredService<IBlobStorage>());

// Or against a named/keyed blob store (resolves the keyed IBlobStorage + IBlobContainerManager)
builder.Services.AddDataProtection().PersistKeysToBlobStorage(serviceKey: "keys");

// Any overload: store the key ring in a container of its own (required on S3, whose bucket names are global)
builder.Services.AddDataProtection()
    .PersistKeysToBlobStorage(configure: options => options.ContainerName = "orders-api-prod-keys");
```

Then create the container and the first key once per environment, before the first replica starts:

```bash
dotnet MyApp.dll resources provision -k DataProtectionKeys   # or `deploy`, which also runs it
```

In a test or development host, call `await app.Services.ProvisionResourcesAsync()` on the built host instead (see [Provision as a development or test host starts](../utilities.md#provision-as-a-development-or-test-host-starts)).

**Verify:** `resources verify -k DataProtectionKeys` passes, and `resources status` shows the container as `exists` (or `pre-provisioned`) with a non-zero `keys` count. Until the provision step runs, the `warmup` readiness check on `/health` stays `Unhealthy` with a message that names the key container and `resources provision -k DataProtectionKeys`.

### Configuration

`BlobStorageDataProtectionOptions` (validated at startup):

| Option | Default | Description |
| --- | --- | --- |
| `ContainerName` | `"DataProtection"` | Top-level container for the key XML blobs. Must not be empty. The storage's naming normalizer applies, so on S3 the default is the bucket `dataprotection`. |

Set it through any overload's `configure` parameter or `services.Configure<BlobStorageDataProtectionOptions>(...)`.

Set `ContainerName` per application and environment whenever the container namespace is shared. S3 bucket names are global across all AWS accounts, so the default `dataprotection` bucket almost certainly belongs to someone else: the provision step or the first write fails, or, if that bucket grants write access, the keys land in a foreign bucket. Applications that share one Azure storage account, file-system root, or Redis server also share the default container, and each one loads every other application's keys.

**The `DataProtectionKeys` resource.** Every overload registers it once, named after the container. Its operations:

| Operation | Effect |
| --- | --- |
| `provision` | Creates the container through the `IBlobContainerManager`, when one is wired. Then creates one key when the ring holds no unrevoked, unexpired key, valid for `KeyManagementOptions.NewKeyLifetime`. A rerun keeps the existing key. |
| `verify` | Fails when the manager reports the container missing, or when the container holds no key blob. One existence read and one listing. |
| `status` | `container` (`exists`, `missing`, or `pre-provisioned` when no manager is wired) and `keys` (the key-blob count). |
| `purge`, `delete` | Unsupported. Losing the keys makes every protected payload (cookies, antiforgery and signed-URL tokens) unreadable. Revoke keys through `IKeyManager` instead. |

The starting host runs `verify` as a `GateReadiness` check (see [What a starting host checks](../utilities.md#what-a-starting-host-checks)). To skip it, call `services.ConfigureResourceProvisioning(o => o.StartupChecks[BlobStorageDataProtectionOptions.KeysResourceKind] = ResourceStartupCheck.None)`. When another `PersistKeysTo*` call replaces the blob repository, the resource is not offered.

**Key generation at run time.** The provision step owns the first key so replicas start read-only and no two replicas race to create it. Data Protection still generates keys itself: it rotates before a key expires, and when `AutoGenerateKeys` is `true` (the default) and it finds no usable key in a reachable store, it creates one on the first protect or at startup. That happens on a container created out of band but never provisioned, and on FileSystem and Redis, which need no container. Run `resources provision` before the first start to keep the start read-only.

**Container provisioning.** When no container manager is present and the storage reports `IBlobStorage.RequiresContainerProvisioning == true`, `PersistKeysToBlobStorage` throws `InvalidOperationException` unless you pass `provisioning: BlobContainerProvisioning.PreProvisioned` to confirm the container was created out of band (portal, CLI, infrastructure as code). The storage-instance overload throws at the call. The DI, factory, and keyed overloads throw when the options first resolve, which the host's startup checks do at start. A present manager is always wired. `PreProvisioned` never turns it off.

| Mode | When | What `resources provision` does |
| --- | --- | --- |
| Managed | A manager is registered, keyed, or passed | Creates the container, then the first key. |
| Pre-provisioned | No manager on AWS, Azure, FileSystem, SSH, or Cloudflare R2 (R2 ships no `IBlobContainerManager`, so this is its only mode) | Creates the first key only. Create the container out of band and pass `BlobContainerProvisioning.PreProvisioned`. |
| Exempt | Redis (`RequiresContainerProvisioning == false`) | Creates the first key. The storage-only overload works. |

**Tenant-scoped stores.** On a store wrapped by the blob tenancy seam (`tenancy.Blobs(b => b.ScopeByTenant())`), the key ring stays one host-level ring at the physical container root, not in the prefix of whichever tenant first touched data protection. See [Tenant-Scoped Blobs and Caches](../multi-tenancy/blobs-and-caches.md#tenant-scoped-blobs-and-caches).

**Key-ring validation.** `ValidateKeyRing(Action<DataProtectionKeyRingValidationOptions>? configure = null)` registers an opt-in warm-up named `DataProtectionKeyRing` (see [Warm-up](../utilities.md#warm-up)). It runs in the background after the host starts and never delays the start. It writes nothing and never generates a key, whatever `AutoGenerateKeys` says.

- It checks that the container exists through the `IBlobContainerManager`, when one is wired, then reads the keys through `IKeyManager.GetAllKeys()`. A missing container or an empty ring fails with a message naming `resources provision -k DataProtectionKeys`.
- Unlike the startup `verify`, it loads the ring the way Data Protection does, so it also catches a key blob that does not parse.
- It does not detect lost write permission. A key rotation fails then. Add `AddDataProtectionKeyRing(probeStyle: KeyRingProbeStyle.WriteProbe)` to watch for that.
- `Check` selects `KeyRingCheck.GateReadiness` (default) or `KeyRingCheck.LogOnly`. `GateReadiness` keeps the `warmup` readiness check `Unhealthy`, with a message that names the key container, the remediation, and the backend's innermost error, and retries with a jittered 1 s to 30 s back-off until it passes. The host keeps running and liveness is unaffected. `LogOnly` runs once, logs a failure at `Critical`, does not gate readiness, and does not retry. With `LogOnly`, also set the `DataProtectionKeys` startup check to `None` if a missing key ring must not gate readiness either.
- A stop request cancels the validation without logging a failure. A second `ValidateKeyRing` call registers nothing new, but its `configure` still applies.

**Key-ring health check.** The startup checks run once. They cannot see a container deleted or a permission revoked after they pass. `AddDataProtectionKeyRing(this IHealthChecksBuilder, string name = "dataprotection-keyring", HealthStatus? failureStatus = null, IEnumerable<string>? tags = null, KeyRingProbeStyle probeStyle = KeyRingProbeStyle.ContainerExistence)` re-checks on every probe:

- `KeyRingProbeStyle.ContainerExistence` (default) only reads. With an `IBlobContainerManager` wired, it checks that the container exists. Without one (pre-provisioned mode), it lists the container and reports the failure status when no key blob is in it. It does not verify write access.
- `KeyRingProbeStyle.WriteProbe` uploads and deletes the sentinel blob `startup-write-probe.xml` through the same retry path as key writes, so `Healthy` means the key ring can be persisted. Each probe writes and deletes a blob, so choose the probe interval with that in mind. Key-ring loading always ignores the sentinel.
- Statuses: `Healthy` when the probe succeeded. `Degraded` when `KeyManagementOptions.XmlRepository` is not the blob-backed repository (a wiring mistake, not an outage). `Unhealthy` (or your `failureStatus`) when the container is missing or empty, a probe call threw, or the sentinel write failed, with the exception attached.
- The check does no caching or throttling of its own.

**Write failures.** Key writes retry transient failures. A terminal write failure throws `InvalidOperationException` naming the key container and `resources provision -k DataProtectionKeys`, with the backend exception as the inner exception. A missing container is one cause: the repository never creates it.

### Runtime behavior

- Sets `KeyManagementOptions.XmlRepository` to the blob-backed repository.
- Registers the `DataProtectionKeys` provisioner source and, with the first resource registration, the startup validator and the `Resources` readiness warm-up.
- `ValidateKeyRing()` registers a warm-up and, with the first warm-up, the warm-up runner and the `warmup` readiness check.
- `AddDataProtectionKeyRing()` registers a health check named `dataprotection-keyring` by default.
