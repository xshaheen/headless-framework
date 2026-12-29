---
domain: Encryption
packages: Encryption.Abstractions, Encryption, Encryption.AzureKeyVault, Encryption.EntityFramework, Encryption.PostgreSql, Encryption.SqlServer
---

# Encryption

> Field-level envelope encryption for personal data. Each value is AES-256-GCM ciphertext under a per-tenant data key. The data keys are stored wrapped by a key-encryption key (KEK) that never leaves its key service or host. Deleting a tenant's keys destroys its data (crypto-shredding).

## Orientation

Register once, with exactly one key store and exactly one key-encryption key:

```csharp
builder.Services.AddPostgreSqlSql(connectionString); // the keys live beside the data by default
builder.Services.AddHeadlessEncryption(setup =>
{
    setup.UsePostgreSql(); // binds Headless:Encryption:PostgreSql when present, falling back to AddPostgreSqlSql
    setup.UseLocalKey(); // binds Headless:Encryption:LocalKey
});
```

Then call `IFieldEncryptor` at the service boundary. The entity stores the ciphertext frame, never the plaintext:

```csharp
public sealed class Beneficiary
{
    public Guid Id { get; init; }
    public EncryptedValue NationalId { get; set; } // bytea or varbinary(max), mapped by Headless.Encryption.EntityFramework
}

var context = new FieldContext("Beneficiary.NationalId"); // scope = the current tenant
beneficiary.NationalId = await encryptor.EncryptAsync(nationalId, context, ct);

var decryption = await encryptor.DecryptAsync(beneficiary.NationalId, context, ct);
string plaintext = decryption.GetString();
```

**Verify:** run `dotnet app.dll resources provision`, then `dotnet app.dll resources status -k EncryptionKeys` shows a version for `data` and `lookup`. After start, the `warmup` readiness check turns `Healthy` once the `KeyEncryptionKey` warm-up unwraps the host key. A test that encrypts and then decrypts with the same `FieldContext` gets the plaintext back.

Packages:

- **`Headless.Encryption.Abstractions`**: `IFieldEncryptor`, `FieldContext`, `EncryptedValue`, `FieldDecryption`, `FieldDecryptionException`, `IBlindIndexer`, `BlindIndexContext`, `BlindIndex`, `IDataKeyManager`, `LookupKeyRetirementTooEarlyException`, `ILookupKeyRetirementGuard`, `LookupKeyInUseException`, and the provider interfaces `IKeyEncryptionKeyProvider` and `IDataKeyStore`.
- **`Headless.Encryption`**: `AddHeadlessEncryption`, the cipher, the blind indexer, the in-process key cache, `IDataKeyManager`, the `EncryptionKeys` resource, the KEK warm-up, and the local KEK (`UseLocalKey`).
- **`Headless.Encryption.AzureKeyVault`**: a KEK held in Azure Key Vault: an RSA key in any vault (`UseAzureKeyVault`), or an AES-256 key in a Premium vault or a Managed HSM (`UseAzureKeyVaultAesKey`).
- **`Headless.Encryption.EntityFramework`**: maps `EncryptedValue` properties to binary columns (`configurationBuilder.AddEncryptedValueConversions()`) and never decrypts.
- **`Headless.Encryption.PostgreSql`**, **`Headless.Encryption.SqlServer`**: the wrapped-key tables.

`Headless.Settings` stores the values of encrypted setting definitions through `IFieldEncryptor`: a tenant's values under that tenant's key, everything else under the host key. See [Encrypted settings](settings.md#encrypted-settings).

## Agent Rules

- Encrypt and decrypt explicitly through `IFieldEncryptor`. No EF Core value converter decrypts. A decrypting converter would run synchronously against an async key unwrap, would see only the ambient tenant, would put plaintext in the change tracker and audit capture, and would make equality queries silently match nothing.
- Never query an encrypted column for equality. Each encryption of one value gives different bytes. To find rows by a value, store a blind index from `IBlindIndexer` in its own column next to the ciphertext. See [Blind indexes](#blind-indexes).
- Decrypt with the same `FieldContext` the value was encrypted with: the same `Purpose`, scope, and `Binding`. The frame does not store the context, which stops a value from moving between columns, tenants, or rows. A different context throws `FieldDecryptionException` with `Failure = AuthenticationFailed`.
- Keep `Purpose` stable. It selects the column's subkey, so renaming it makes every stored value unreadable. Use the entity and property name (`Beneficiary.NationalId`). `FieldContext` and `BlindIndexContext` throw `ArgumentException` for a blank purpose or one with a lone surrogate, because UTF-8 cannot encode it and two such purposes would share a key.
- A `FieldContext` with no `Scope` uses `ICurrentTenant.Id`. With no current tenant it throws `MissingTenantContextException`. It never falls back to the host key, because a value under the host key would survive the tenant's shredding. For host-level data, use `FieldContext.Host(purpose)`.
- Use a tenant id or a per-subject scope (`{tenant}/{beneficiaryId}`) of at most 200 characters. Scopes compare ordinally. A scope with leading or trailing white space, or a NUL character, is refused.
- With EF Core, declare the column as `EncryptedValue` (or `EncryptedValue?` when optional) and call `configurationBuilder.AddEncryptedValueConversions()` in `ConfigureConventions`. Without EF Core, store `EncryptedValue.ToArray()` in a `bytea` or `varbinary(max)` column, or `ToBase64Url()` in a text column. Read it back with `EncryptedValue.FromBytes` or `EncryptedValue.Parse`. Both throw `FormatException` for bytes that are not a frame.
- Treat `FieldDecryptionException` with `Failure = KeyNotFound` as "this tenant's data was shredded", not as corruption.
- A shred is final. Encrypting for a shredded scope throws `DataKeyScopeShreddedException` and creates no key. To reopen the scope, call `IDataKeyManager.EnsureAsync`. It creates new keys, and the values from before the shred stay unreadable.
- To switch key-encryption-key providers (for example from `UseLocalKey` to `UseAzureKeyVault`), keep the old one registered with `KeepPreviousKeyEncryptionKey` until `RewrapAsync` returns 0. Removing it earlier leaves every key it wrapped unreadable.
- On Azure, choose `UseAzureKeyVaultAesKey` when the key can live in a Premium vault or a Managed HSM. With `UseAzureKeyVault`, anyone who can read the RSA public key and write the key table can plant a data key that hosts then encrypt new values with. With an AES key, a planted key fails to unwrap.
- Keep KEK material out of the database and out of source control. With `UseLocalKey`, whoever reads the configured key reads every value. Prefer a key service in production when one is available.
- Before you retire a lookup version, register an `ILookupKeyRetirementGuard` that counts the rows still hashed under it, and retire through `keys retire` or `RetireAsync`. Never delete a key row by hand: nothing then checks that no row still needs it.
- Run `resources provision` (or `deploy`) on every release. It creates the key tables and the host-scope keys. A starting host only verifies them.

## Core Concepts

### Key hierarchy

```text
KEK (key service, HSM, or a local 32-byte key; never stored by Headless)
 └─ wraps → data key per (scope, kind, version): 32 random bytes, stored wrapped
      ├─ kind Data   → per-purpose subkey → AES-256-GCM per value
      └─ kind Lookup → per-purpose subkey → HMAC-SHA256 per blind index
```

A data key is random and stored, not derived, so deleting its row destroys it. Each purpose (column) gets its own subkey under the data key.

### Scopes, tenants, and binding

| `FieldContext` | Encrypts under | Use for |
| --- | --- | --- |
| `new FieldContext(purpose)` | the current tenant's key | tenant data in a request |
| `new FieldContext(purpose) { Scope = tenantId }` | that tenant's key | jobs and admin work outside a tenant context |
| `FieldContext.Host(purpose)` | the host key (scope `""`) | data that belongs to no tenant |
| `… { Binding = rowIdBytes }` | the same key, also bound to the row | columns where two rows of one tenant must not swap values |

`Binding` is off by default, because an id the database generates is unknown when the value is encrypted.

`AddHeadlessEncryption` registers an AsyncLocal-backed `ICurrentTenant` unless the host registered its own, so `ICurrentTenant.Change(tenantId)` scopes encryption.

### Blind indexes

A blind index is a deterministic keyed hash of a value, stored next to its `EncryptedValue`. It lets the application find rows by exact match without storing or querying the plaintext. The hash key is the scope's Lookup data key, so the database, its indexes, and its query logs see only hashes. A tenant shred destroys the tenant's hash key with its data key.

```csharp
using Microsoft.EntityFrameworkCore;

private static readonly BlindIndexContext _NationalIdIndex = new("Beneficiary.NationalId");

// Write: encrypt the value and hash it under the current tenant's keys.
var nationalId = NationalIds.Normalize(input); // the app's own normalization
beneficiary.NationalId = await encryptor.EncryptAsync(nationalId, new FieldContext("Beneficiary.NationalId"), ct);
var index = await blindIndexer.ComputeAsync(_NationalIdIndex, nationalId, ct);
beneficiary.NationalIdHash = index.Hash; // bytea or varbinary(32), indexed
beneficiary.NationalIdHashVersion = index.KeyVersion; // smallint, not indexed

// Query: one candidate per stored lookup-key version, newest first.
var candidates = await blindIndexer.ComputeCandidatesAsync(_NationalIdIndex, nationalId, ct);
var hashes = candidates.Select(c => c.Hash).ToList();
var match = await db.Beneficiaries.Where(b => hashes.Contains(b.NationalIdHash)).FirstOrDefaultAsync(ct);
```

| `BlindIndexContext` | Hashes under | Same value in two tenants |
| --- | --- | --- |
| `new BlindIndexContext(purpose)` | the current tenant's Lookup key. Throws `MissingTenantContextException` with no tenant | different hashes |
| `new BlindIndexContext(purpose) { Scope = tenantId }` | that tenant's Lookup key | different hashes |
| `BlindIndexContext.Host(purpose)` | the host Lookup key (scope `""`) | the same hash, for deliberate cross-tenant matching, such as one person registered by two tenants |
| `… { Length = 16 }` | the same key, hash truncated to 8–32 bytes (default 32) | — |

- **Normalize first.** The hash covers the exact UTF-8 bytes, so two spellings of one value (spaces, digit scripts, case) hash differently. Normalize and validate before hashing, with the same normalization for writes and queries.
- **One context per column.** Keep each column's `BlindIndexContext` in one place. Writes and queries that disagree on purpose, scope, or length match nothing. Renaming the purpose makes every stored hash unmatchable.
- **Hash length.** A shorter hash leaks less about how often a value repeats, and matches more unrelated rows. Below 32 bytes, confirm every match by decrypting the value.
- **Input text.** Hashing uses strict UTF-8 and throws `ArgumentException` on a lone surrogate before reading or creating any key, including on uninitialized, retired, current-version, or shredded scopes.
- **Writes.** `ComputeAsync` hashes under the scope's active Lookup key and creates it on first use, like encryption. On a shredded scope it throws `DataKeyScopeShreddedException`.
- **Queries.** `ComputeCandidatesAsync` hashes under every stored version, newest first, and never creates a key. A scope with no Lookup key, or a shredded scope, returns no candidates, so the query matches nothing. It reads the scope's version list from the store on every call, so a rotation, retirement, or shred on another host shows at once.
- **Active version.** `await blindIndexer.GetActiveKeyVersionAsync(context, ct)` reads the latest Lookup version directly from the store without creating or unwrapping a key. It returns `null` for a new or shredded scope. A host with a cached write key can still write an older version. `blindIndexer.TryGetCachedActiveKeyVersion(context)` reads only the process-local key cache without hitting the store, creating a key, or hashing; it returns `null` when not cached, expired, cleared, or shredded, and immediately reflects local `RotateAsync` calls.
- **Known version.** To verify a stored index, call `await blindIndexer.ComputeForVersionAsync(context, value, stored.KeyVersion, ct)` and compare the result with `stored`. It checks the store on every call and hashes under that version alone. A missing, retired or shredded version returns `null`. A version below one throws `ArgumentOutOfRangeException`. Custom `IBlindIndexer` implementations must provide all three version methods.
- **Batches.** `ComputeAllAsync(context, values)` and `ComputeAllCandidatesAsync(context, values)` are the list forms, for a bulk import or a duplicate check over many values. Each returns one result per input value, in input order, duplicates included, and each result equals the single call's for that value. `ComputeAllAsync` leases the active key once, so the whole batch uses one version, and like `ComputeAsync` it never reopens a shredded scope. `ComputeAllCandidatesAsync` reads the scope's version list once per call instead of once per value, so a lookup over N values costs one store read rather than N; for a shredded scope or one with no Lookup key, every entry is empty. Both check every value (null, lone surrogate) before reading or creating a key, and an empty list returns empty without reading the store. A consumer holding a prepared batch tagged with `preparedKeyVersion` can invalidate it per row whenever `blindIndexer.TryGetCachedActiveKeyVersion(context) != preparedKeyVersion` without adding a store read.
- **Rotation.** `RotateAsync(scope, DataKeyKind.Lookup)` adds a version. `ComputeAsync` uses it once each host's cached active key expires. Meanwhile `ComputeCandidatesAsync` returns both versions, so no row stops matching. A rehash job decrypts each row's value and calls `RehashAsync(context, value, storedKeyVersion)`. It returns the hash to store under the active version, or `null` when the row is already current. It also returns `null` when the stored version is above this host's cached active version, so a host that has not seen the rotation never moves a row back. When the job has finished, `EncryptionOptions.KeyCacheDuration` has elapsed since the superseding rotation, and no row still carries the old version, call `RetireAsync(scope, DataKeyKind.Lookup, oldVersion)`. [Re-encrypting and rehashing after a rotation](#re-encrypting-and-rehashing-after-a-rotation) gives the job and the order of its steps. Queries then stop hashing a candidate for that version. `RetireAsync` refuses Data keys, the active version, and any version whose superseding rotation is younger than `KeyCacheDuration` (throwing `LookupKeyRetirementTooEarlyException` with `EarliestRetryAt`). Register an [`ILookupKeyRetirementGuard`](#refuse-a-retirement-while-rows-use-the-version) so it also refuses while rows still carry the version.
- **Shredding.** A blind index cannot be recomputed after its tenant is shredded, but the hashes left in the rows still link that tenant's rows to each other. Clear the hash columns when you erase the tenant's data. Host-scope hashes are unaffected by a tenant shred.
- **Not supported.** Prefix, partial, and range matching. Automatic hashing in an EF Core converter: compute the hash explicitly next to `EncryptAsync`.
- **Logging.** The lookup key, the derived hash key, and the input value are never logged or put in an exception message.

### The frame

`EncryptedValue` is one binary frame, 46 bytes longer than the plaintext:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | format version, `0x01` |
| 1 | 1 | algorithm, `0x01` = AES-256-GCM under a per-purpose subkey |
| 2 | 16 | data-key id (big-endian UUID) |
| 18 | 12 | random nonce |
| 30 | n | ciphertext |
| 30+n | 16 | GCM tag |

Decryption looks up the key by the id in the frame. It never tries keys in turn. The header, scope, purpose, and binding are authenticated, so a changed header byte or a moved value fails the tag.

### Key lifecycle

- **Creation.** The first encryption for a scope with no data key creates version 1, with one KEK wrap. Two hosts racing on a new tenant agree on one key. To fail onboarding early when the KEK is unreachable, call `IDataKeyManager.EnsureAsync(tenantId)`: it creates the tenant's Data and Lookup keys up front.
- **Rotation.** `RotateAsync(scope, DataKeyKind.Data)` adds the next version, which encrypts every new value. Older versions keep decrypting. `FieldDecryption.KeyIsCurrent` is `false` for a value under an older version, so a re-encryption job decrypts and encrypts it again. See [Re-encrypting and rehashing after a rotation](#re-encrypting-and-rehashing-after-a-rotation). Other hosts switch to the new version when their cached active key expires.
- **KEK rotation.** Make a new KEK version current (for the local key: add a key and point `ActiveKeyId` at it), then run `RewrapAsync()`. It re-wraps every data key the current KEK version did not wrap and returns how many it changed. No encrypted value changes. Keep the old KEK version enabled until a run returns 0.
- **Switching providers.** Register the new provider with its `Use…` member and keep the old one with `setup.KeepPreviousKeyEncryptionKey(previous => previous.UseLocalKey(...))`. The new provider wraps new data keys. The provider named in each key's row unwraps old keys. `RewrapAsync()` moves every old key to the new provider. Once it returns 0, remove the previous provider. A previous provider must have a different name from the active one. To rotate keys within one provider, use its own key versions.
- **Shredding.** `ShredAsync(scope)` deletes every key of the scope, marks the scope shredded, and returns how many keys it deleted. This host forgets them at once. Another host forgets them when its cached copy expires (`EncryptionOptions.KeyCacheDuration`, 1 hour by default). After that, every value of the scope fails with `KeyNotFound`. Call `IsScopeShreddedAsync(scope)` to check one scope or `ListShreddedScopesAsync()` to list every currently shredded scope; both read directly from the key store without caching, so another host's shred or reopen shows at once.
- **Retiring a lookup version.** `RetireAsync(scope, DataKeyKind.Lookup, version)` deletes an old blind-index key version after the rehash job. See [Blind indexes](#blind-indexes). Data keys never retire, because a value needs its key for as long as it is stored.
- **A shred is final.** A later encryption for the scope throws `DataKeyScopeShreddedException`, and so does `RotateAsync`. Nothing creates a key for the scope implicitly. An encryption racing the shred on any host either commits its key first, which the shred then deletes, or is refused. `EnsureAsync(scope)` is the only way back: it clears the shredded marker and creates new keys. The values from before the shred stay unreadable.

**Backup limit.** A database backup taken before a shred still holds the wrapped keys, and restoring it while the shared KEK exists recovers the data. Shredding is immediate on live systems and complete once backup retention passes. A guarantee against backups needs a per-tenant KEK deleted in the key service. The stored KEK id per key allows that without a schema change.

A per-tenant KEK adds only that backup guarantee. It does not shred faster, because key services delay deletion on purpose. AWS KMS waits 7 to 30 days (30 by default) before deleting a key. Azure Key Vault keeps a deleted key recoverable for 7 to 90 days (90 by default), with soft-delete that cannot be turned off and, under purge protection, no early purge. Deleting the data-key rows is faster: immediate on this host, and on every host within `KeyCacheDuration`.

### Re-encrypting and rehashing after a rotation

A rotation changes only new writes. Existing rows keep their old frames and hashes until your application rewrites them. Headless ships no rewrite helper, because the paging, the tables, and the columns are the application's. Write one job per entity, and run the steps in this order for each scope:

1. **Rotate.** Call `RotateAsync(scope, DataKeyKind.Data)`, `RotateAsync(scope, DataKeyKind.Lookup)`, or both.
2. **Wait `KeyCacheDuration`.** Until every host's cached active key expires, a host can still write a new row under the old version. Schedule the rewrite for at least `EncryptionOptions.KeyCacheDuration` after the rotation, for example as a one-off job.
3. **Rewrite.** Page through the entity, decrypt each value, encrypt it again when `KeyIsCurrent` is `false`, rehash it with `RehashAsync`, and save each page in one unit of work.
4. **Guard.** Register an `ILookupKeyRetirementGuard` that counts the rows of the scope still hashed under a version. The Lookup key is per scope, not per column, so count every blind-index column the scope hashes, in every table. See [Refuse a retirement while rows use the version](#refuse-a-retirement-while-rows-use-the-version).
5. **Retire.** Run `keys retire --scope <scope> --version <old>`, or call `RetireAsync(scope, DataKeyKind.Lookup, oldVersion)`. Before `KeyCacheDuration` has elapsed since the superseding version was created, measured by the key store's clock, it throws `LookupKeyRetirementTooEarlyException` (`Scope`, `Version`, `EarliestRetryAt`) and deletes nothing; the wait alone cannot exclude writes already in flight when the window ends. Once the window has elapsed, it throws `LookupKeyInUseException` and deletes nothing while a guard counts rows. A retired version is gone, so a row still hashed under it stops matching every query.

Data keys never retire. After step 3, no value of the scope needs the old Data version, but the version stays stored. Run the rewrite after a Data rotation when the scope must stop depending on the old version, or when a column approaches the [values-per-key limit](#limits).

The job below rewrites one tenant's `Beneficiary.NationalId` column and its blind index:

```csharp
using System.Data;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

public sealed class Beneficiary
{
    public long Id { get; init; }
    public required string TenantId { get; init; }
    public EncryptedValue NationalId { get; set; }
    public byte[] NationalIdHash { get; set; } = [];
    public int NationalIdHashVersion { get; set; }
    public uint Version { get; set; } // a concurrency token (xmin on PostgreSQL), so the job never overwrites a concurrent edit
}

public sealed class BeneficiaryKeyRotationJob(
    IDbContextFactory<AppDbContext> dbFactory,
    IUnitOfWorkFactory unitOfWorkFactory,
    IFieldEncryptor encryptor,
    IBlindIndexer blindIndexer
)
{
    private const string _Purpose = "Beneficiary.NationalId";
    private const int _PageSize = 500;

    // Step 3. Run it at least KeyCacheDuration after the rotation.
    public async Task RewriteAsync(string tenantId, CancellationToken ct)
    {
        var field = new FieldContext(_Purpose) { Scope = tenantId };
        var index = new BlindIndexContext(_Purpose) { Scope = tenantId };
        long afterId = 0;

        while (true)
        {
            // A fresh context per page keeps the change tracker small and lets the page replay.
            await using var db = await dbFactory.CreateDbContextAsync(ct);

            long? lastId = await unitOfWorkFactory.RunAsync(
                db,
                async (_, token) =>
                {
                    var page = await db.Set<Beneficiary>()
                        .Where(b => b.TenantId == tenantId && b.Id > afterId)
                        .OrderBy(b => b.Id)
                        .Take(_PageSize)
                        .ToListAsync(token);

                    foreach (var row in page)
                    {
                        var decryption = await encryptor.DecryptAsync(row.NationalId, field, token);

                        if (!decryption.KeyIsCurrent)
                        {
                            row.NationalId = await encryptor.EncryptAsync(decryption.Plaintext, field, token);
                        }

                        // The stored value was normalized before it was hashed, so it rehashes as it is.
                        var rehashed = await blindIndexer.RehashAsync(
                            index,
                            decryption.GetString(),
                            row.NationalIdHashVersion,
                            token
                        );

                        if (rehashed is { } current)
                        {
                            row.NationalIdHash = current.Hash;
                            row.NationalIdHashVersion = current.KeyVersion;
                        }

                        CryptographicOperations.ZeroMemory(decryption.Plaintext);
                    }

                    await db.SaveChangesAsync(token); // saves only the rows that changed
                    return page.Count == 0 ? (long?)null : page[^1].Id;
                },
                IsolationLevel.ReadCommitted,
                retry: EntityFrameworkConflictRetry.Create(), // re-reads the page when a concurrent edit wins
                ct
            );

            if (lastId is not { } next)
            {
                return;
            }

            afterId = next;
        }
    }
}

// Step 4. Registered with services.AddLookupKeyRetirementGuard<BeneficiaryLookupKeyGuard>().
public sealed class BeneficiaryLookupKeyGuard(AppDbContext db) : ILookupKeyRetirementGuard
{
    // Count every blind-index column this scope hashes, not only this one.
    public Task<int> CountBlockingAsync(string scope, int version, CancellationToken ct) =>
        db.Set<Beneficiary>().CountAsync(b => b.TenantId == scope && b.NationalIdHashVersion == version, ct);

    // The rewrite already moved every row, so nothing still points at the retired version.
    public Task RetiredAsync(string scope, int version, CancellationToken ct) => Task.CompletedTask;
}
```

- **Paging.** Page by an indexed, ordered key and resume after the last key seen, as `RewriteAsync` does. An offset (`Skip`) skips rows when rows are deleted while the job runs.
- **One unit per page.** `RunAsync(db, …)` commits each page atomically, so a crash loses at most the page in flight. A run that stops can start again from the beginning: rows already current return `KeyIsCurrent = true` and a `null` rehash, and the job does not save them again.
- **Concurrent edits.** Without a concurrency token, an application edit between the page read and the save is overwritten by the job's copy of the old value. Map a concurrency token (`xmin` on PostgreSQL, a `rowversion` column on SQL Server), and pass `EntityFrameworkConflictRetry.Create()` so the page re-reads and runs again.
- **A host that has not seen the rotation.** `RehashAsync` returns `null` while this host's cached active lookup version is still the old one, so a rewrite started too early leaves those rows unchanged. Step 4 then finds them, and the version is not retired. Wait `KeyCacheDuration` and run the rewrite again.
- **Shredded scope.** Skip shredded scopes before scheduling per-tenant work with `ListShreddedScopesAsync()`. A tenant shredded while a job runs throws `FieldDecryptionException` with `Failure = KeyNotFound` or `DataKeyScopeShreddedException`; call `IsScopeShreddedAsync(tenantId)` to distinguish a mid-run shred (stop the job cleanly) from a missing key in an active tenant.

**Verify:** after `RewriteAsync`, a second run saves no row, decrypting any row returns `KeyIsCurrent = true`, and `RehashAsync` returns `null` for every row. `keys list --scope <scope>` then prints `Unused; can be retired.` beside the old lookup version. After `keys retire`, `ComputeCandidatesAsync` returns one candidate per version still stored, and the log shows event 4303 `DataKeyRetired`.

### Refuse a retirement while rows use the version

The key store knows a scope's versions, not which rows were hashed under them, so `RetireAsync` cannot tell on its own whether a retirement breaks lookups. Register an `ILookupKeyRetirementGuard` for each set of blind-index columns, and it refuses for you:

1. Implement `CountBlockingAsync(scope, version, ct)`. Return the number of rows of `scope` whose hash is on `version`, plus the rows whose version is unknown. `FieldContext.HostScope` (the empty string) is the host scope.
2. Implement `RetiredAsync(scope, version, ct)`. It runs after the version is deleted. Clear anything that still points at it, such as an index you kept under the old version while a rehash ran. Make it idempotent: the version is already gone when it runs.
3. Register it with `services.AddLookupKeyRetirementGuard<TGuard>()`. Registering one type twice keeps one. Each retirement resolves the guards from a new scope, so a guard may take a scoped `DbContext`.

- **Refusal.** `RetireAsync` sums `CountBlockingAsync` over every guard. Above zero, it throws `LookupKeyInUseException` (`Scope`, `Version`, `BlockingCount`) and deletes nothing. A guard that returns a negative count fails the retirement with `InvalidOperationException`.
- **Cleanup failure.** When a `RetiredAsync` throws, the other guards still run. `RetireAsync` then throws an `AggregateException` of the failures. The version stays deleted, so run the failed cleanup again yourself.
- **Cleanup is not cancellable.** `RetiredAsync` receives `CancellationToken.None`, because the version is already deleted when it runs. Cancelling `RetireAsync` after the delete still lets every guard finish.
- **Another host's view.** `ComputeCandidatesAsync` reads the version list from the store on every call, so a value you pick from it (such as the oldest version, for an index kept under the old version during a rehash) never names a retired version. A list you cached yourself can: re-read it, or treat a stored value on a version the candidates no longer return as empty.
- **Not asked.** The guards are not called when `RetireAsync` refuses a Data key, the active version, or a version whose `KeyCacheDuration` window since the superseding rotation has not yet elapsed on the store's clock (`LookupKeyRetirementTooEarlyException`), or returns `false` for a version the scope does not have. If the store's atomic delete still reports `TooEarly` after the pre-check (for example after a store clock step-back), `RetireAsync` throws `LookupKeyRetirementTooEarlyException` without deleting the version or calling `RetiredAsync`.

**Verify:** with rows still on the old version, `keys retire` exits 1 and prints `still used by N stored blind index(es)`, and `keys list` shows the version as `Old`. A test retires a version that a stubbed guard counts and expects `LookupKeyInUseException`.

### Operate keys from the command line

`AddHeadlessEncryption` adds the `keys` verb to `RunHeadlessAsync`. Run it from the host's own entry point, as a deploy step or by hand:

| Command | What it does | Exit code |
| --- | --- | --- |
| `keys list (--host \| --scope <scope>)` | Prints each key version: kind, version, `Active` or `Old`, creation time, and for an old lookup version what the guards count and when its cache window ends | 0 |
| `keys rotate (--host \| --scope <scope>) --kind <lookup\|data>` | Calls `RotateAsync` and prints the new active version | 0 |
| `keys retire (--host \| --scope <scope>) --version <version> [--force]` | Calls `RetireAsync` for that lookup version | 0 when retired, 1 when the cache window is still open, a guard refuses, or the version was not there to retire, 2 when refused for want of a guard |

- **Host scope.** Pass `--host` for `FieldContext.HostScope`. A shell cannot pass an empty `--scope` reliably.
- **No guard, no retirement outside development.** With no `ILookupKeyRetirementGuard` registered, nothing checks that rows no longer use the version, and a retirement cannot be undone. Outside `ResourceProvisioningOptions.DestructiveEnvironments` (Development and Test by default), `keys retire` then refuses and exits 2 unless you pass `--force`. With a guard registered, it needs no `--force`.
- **Usage errors** exit 2 and print the usage to standard error: an unknown subcommand, an option the subcommand does not take, a repeated option, a missing value, or a `--scope` the key store would reject (too long, or with leading or trailing white space). They are checked before startup validation, so `keys --help` and `keys <subcommand> --help` print the usage and exit 0 even when the configuration does not validate. A failure the verb does not expect, such as a guard's cleanup failing, exits 1 with `keys failed: <message>`, and the message names each guard's failure.
- **Retire after `KeyCacheDuration`.** `RetireAsync` and `keys retire` do not sleep until the window ends: before `EncryptionOptions.KeyCacheDuration` has elapsed since the superseding rotation, they refuse (exit 1 on the CLI) and report `EarliestRetryAt`. The wait alone cannot exclude writes already in flight when the window ends, so keep your retirement guards registered.

### Deploy and startup

| What | Created by | A starting host |
| --- | --- | --- |
| The KEK | the operator or infrastructure-as-code. Headless never creates one | does nothing |
| The key tables | `resources provision` (kind `Schema`) | fails the start when they are missing, naming `resources provision` |
| The host-scope keys | `resources provision -k EncryptionKeys` (kind `SetupEncryption.KeysResourceKind`) | makes one read. Until it passes, readiness reports the resource missing |
| Tenant keys | `EnsureAsync` during onboarding, or the first encryption | does nothing |
| KEK reachability | — | the `KeyEncryptionKey` warm-up unwraps the host Data key once after start. The `warmup` readiness check stays `Unhealthy` until it succeeds. The start never waits on the key service |

The `EncryptionKeys` resource refuses `resources purge` and `resources delete`, because removing keys destroys data. Only `ShredAsync` deletes keys. `resources status -k EncryptionKeys` prints the host scope's newest `data` and `lookup` versions, or `missing`.

### Key service load

A host calls the KEK about once per data key per `KeyCacheDuration`: an unwrap when a key is first used or its cache entry expires, and a wrap when a key is created. Concurrent misses for one key share one unwrap. Expect a burst of roughly hosts × active tenants unwraps after a deployment, when every cache starts empty, then a steady trickle as entries expire.

Size the key service for that burst. Azure Key Vault allows 2,000 RSA-2048, AES (`oct-HSM`), or 500 RSA-3072 operations per 10 seconds per vault for HSM-protected keys (twice that for RSA software keys), but only 250 for RSA-4096. Prefer a 2048-bit or 3072-bit KEK. AWS KMS shares 10,000 to 100,000 symmetric-key requests per second per Region across operations. A longer `KeyCacheDuration` lowers the load, at the cost of slower shredding and rotation on other hosts.

### Limits

- **Values per key.** Each value gets a random 96-bit nonce, and NIST SP 800-38D allows at most 2³² such encryptions under one key. The subkey is per scope, purpose, and data-key version, so the budget is 2³² values per tenant, column, and version. Rotate the scope's Data key with `RotateAsync` well before a column approaches that. Rotation starts a fresh budget.
- **No key commitment.** AES-GCM is not key-committing. The scheme does not need it, because the frame names its key inside the authenticated data, and data keys are random keys the host generates, never keys a caller chooses.

### Threat model

It protects against:

- a leaked database dump or backup while the KEK stays outside the database;
- read-only SQL injection that exfiltrates rows;
- casual database or support access;
- ciphertext copied across tenants or columns;
- tampering.

It does not protect against:

- a compromised application host, which holds the KEK permission and the key cache;
- an attacker with the application's KMS identity;
- an injection that returns decrypted data;
- same-tenant, same-column row swaps unless `Binding` is set;
- someone with database write access corrupting or deleting key rows. Moving a wrapped key to another row, or renumbering a key's version to make an older key active again, fails to unwrap instead;
- with `UseAzureKeyVault`, including while it is kept as a previous provider, someone with database write access and the RSA public key planting a data key they know. `UseLocalKey` and `UseAzureKeyVaultAesKey` refuse such a key.

### Testing

Use `UseLocalKey` with a fixed test key in tests. Cached keys expire on the registered `TimeProvider`, so a test can advance a fake clock past `KeyCacheDuration` to see another host's shred or rotation take effect.

## Choosing a Provider

| Key store | Use when | Trade-off |
| --- | --- | --- |
| `Headless.Encryption.PostgreSql` | The application's data is in PostgreSQL | Keys back up with the data |
| `Headless.Encryption.SqlServer` | The application's data is in SQL Server | Keys back up with the data |

| Key-encryption key | Use when | Trade-off |
| --- | --- | --- |
| `UseLocalKey` (in `Headless.Encryption`) | Development, tests, or a host whose secret store holds the key | The host process and its configuration hold the KEK itself |
| `UseAzureKeyVaultAesKey` (`Headless.Encryption.AzureKeyVault`) | Production on Azure with a Premium vault or a Managed HSM | One Key Vault call per data key per host per cache duration. The KEK never leaves the vault, and only an identity with its wrapKey permission can produce a key hosts accept |
| `UseAzureKeyVault` (`Headless.Encryption.AzureKeyVault`) | Production on Azure with a Standard vault | The same call rate. Anyone who holds the RSA public key can wrap a key hosts accept, so database write access becomes a way to plant a data key |

Keep the key tables in the application's database (the default), so tenant creation and backups stay consistent. A separate connection string is allowed.

---

## Headless.Encryption.Abstractions

The contracts that application and domain code reference.

```bash
dotnet add package Headless.Encryption.Abstractions
```

**Verify:** none in this package. The registration in [Headless.Encryption](#headlessencryption) supplies the implementation.

### Design and runtime behavior

- `IFieldEncryptor.EncryptAsync(ReadOnlyMemory<byte>, FieldContext, CancellationToken)` returns an `EncryptedValue`. `DecryptAsync(EncryptedValue, FieldContext, CancellationToken)` returns a `FieldDecryption` (`Plaintext`, `KeyIsCurrent`, `GetString()`).
- `FieldEncryptorExtensions` adds `EncryptAsync(string, …)` and `DecryptStringAsync(…)`, which use strict UTF-8: a string with a lone surrogate throws `ArgumentException` instead of being rewritten to U+FFFD. For a text column it adds `EncryptToTextAsync(string, …)` and `DecryptTextAsync(string, …)`, which store the frame as `ToBase64Url()` text and read it through `EncryptedValue.Parse`, so unreadable text throws `FormatException`.
- `FieldDecryptionException.Failure` is `KeyNotFound` (the scope was shredded, or the frame names a key from another store), `AuthenticationFailed` (a different context, or a changed frame), or `UnsupportedAlgorithm`. No path returns partial plaintext.
- `EncryptedValue` equality compares frame bytes. `default(EncryptedValue)` holds no frame (`IsDefault`), and decrypting it throws `ArgumentException`.
- `IBlindIndexer.ComputeAsync(BlindIndexContext, string, CancellationToken)` returns a `BlindIndex` (`KeyVersion`, `Hash`). `GetActiveKeyVersionAsync(BlindIndexContext, CancellationToken)` reads the active lookup version from the store, while `TryGetCachedActiveKeyVersion(BlindIndexContext)` returns the active lookup version cached in process memory (`null` when uncached, expired, cleared, or shredded) without reading the store. `RehashAsync(BlindIndexContext, string, int storedKeyVersion, CancellationToken)` returns a `BlindIndex?`: the hash under the active version, or `null` when the stored version is not older. `ComputeCandidatesAsync` returns one `BlindIndex` per stored lookup-key version, newest first. `ComputeAllAsync(BlindIndexContext, IReadOnlyList<string>, CancellationToken)` returns `IReadOnlyList<BlindIndex>` and `ComputeAllCandidatesAsync(BlindIndexContext, IReadOnlyList<string>, CancellationToken)` returns `IReadOnlyList<IReadOnlyList<BlindIndex>>`, one entry per input value in input order.
- `BlindIndex.Hash` is a `byte[]` of `BlindIndexContext.Length` bytes. Compare hashes by content. `BlindIndexContext.MinLength` is 8 and `MaxLength` (the default) is 32. Another length throws `ArgumentOutOfRangeException`.
- For a lookup column that must stay text, `BlindIndex.ToBase64Url()` writes unpadded base64url of the key version (4 bytes, big-endian) followed by the hash. `BlindIndex.Parse` and `TryParse` read it back and reject non-positive key versions (`TryParse` returns `false`, `Parse` throws `FormatException`). To find stale rows, keep the version in its own column or extract it from the text on [PostgreSQL](#headlessencryptionpostgresql).
- `IDataKeyManager`: `EnsureAsync(scope)`, `RotateAsync(scope, kind)` (returns the active key id), `RewrapAsync()` (returns the count re-wrapped), `RetireAsync(scope, DataKeyKind.Lookup, version)` (returns whether it deleted the version; throws `LookupKeyRetirementTooEarlyException` carrying `EarliestRetryAt` before `EncryptionOptions.KeyCacheDuration` has elapsed since the superseding rotation, and throws `LookupKeyInUseException` when an `ILookupKeyRetirementGuard` counts rows on it), `ShredAsync(scope)` (returns the count deleted), `IsScopeShreddedAsync(scope)` (reads authoritative shredded state directly from the store), and `ListShreddedScopesAsync()` (reads all currently shredded scopes directly from the store).
- `ILookupKeyRetirementGuard`: `CountBlockingAsync(scope, version, ct)` before a retirement, `RetiredAsync(scope, version, ct)` after it. See [Refuse a retirement while rows use the version](#refuse-a-retirement-while-rows-use-the-version).

### Custom key providers

To add a KEK provider or a key store, implement `IKeyEncryptionKeyProvider` (`Name`, `WrapAsync`, `UnwrapAsync`) or `IDataKeyStore`. Register it from a `Use…` extension member through `HeadlessEncryptionSetupBuilder.RegisterKeyEncryptionKeyProvider` or `RegisterKeyStore`, with an `IEncryptionProviderOptionsExtension`.

- A KEK provider binds the wrapped key to `KeyWrapContext` (scope, key id, kind, version) where its key service supports it, so a row moved or renumbered in the key table fails to unwrap with `CryptographicException`. It returns a `WrappedDataKey.KekId` that names the exact KEK version, so `UnwrapAsync` never depends on which version is current.
- A key store serializes `TryInsertAsync` and `ShredScopeAsync` per scope. An insert racing a shred either commits first or returns `DataKeyInsertResult.ScopeShredded`. Only an insert with `reopenShreddedScope: true` clears the shredded marker. `IsScopeShreddedAsync(scope, ct)` compares scopes ordinally and returns `false` for unknown, live, or reopened scopes; `ListShreddedScopesAsync(ct)` returns every currently shredded scope with no duplicates. `GetUtcNowAsync(ct)` returns the store's own UTC clock (the same clock that stamps `StoredDataKey.CreatedAt`). `DeleteSupersededVersionAsync(scope, kind, version, minimumSupersededAge, ct)` atomically deletes a version only while a newer version of the same scope and kind exists and has aged by at least `minimumSupersededAge` on the store's clock, returning `DataKeyDeleteSupersededStatus.TooEarly` with `EarliestRetryAt` otherwise.
- `IDataKeyStore.GetVersionAsync(scope, kind, version, ct)` defaults to filtering `ListScopeAsync`. Override it to read a single row, as the PostgreSQL and SQL Server stores do. Return `null` when the exact version is absent.

---

## Headless.Encryption

Registration, the cipher, key management, and the local key-encryption key.

```bash
dotnet add package Headless.Encryption
```

```csharp
builder.Services.AddHeadlessEncryption(setup =>
{
    setup.UseSqlServer(connectionString);
    setup.UseLocalKey(options =>
    {
        options.Keys["2026-10"] = builder.Configuration["Secrets:EncryptionKey"]!; // 32 bytes, base64
        options.ActiveKeyId = "2026-10";
    });
    setup.ConfigureOptions(options => options.KeyCacheDuration = TimeSpan.FromMinutes(15));
});
```

`UseLocalKey` has a parameterless overload (binding `Headless:Encryption:LocalKey`), plus `IConfiguration`, `Action<LocalKeyEncryptionKeyOptions>`, and `Action<LocalKeyEncryptionKeyOptions, IServiceProvider>` overloads. `ConfigureOptions` likewise supports parameterless binding (`Headless:Encryption`), `IConfiguration`, and delegates. The configuration shape:

```json
{
  "Headless": {
    "Encryption": {
      "LocalKey": {
        "ActiveKeyId": "2026-10",
        "Keys": { "2026-10": "<base64 of 32 random bytes>" }
      }
    }
  }
}
```

**Verify:** `dotnet app.dll check` fails when `Keys` is empty, a key is not 32 bytes, or `ActiveKeyId` names no key. After `resources provision`, the `warmup` readiness check reports `Healthy`. Creating a tenant's key logs event 4300 `DataKeyCreated`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `EncryptionOptions.KeyCacheDuration` | 1 hour | How long an unwrapped key and a scope's active key id stay cached. It bounds how long another host keeps using a shredded key, or writing under the previous active version after a rotation. Candidate lookups read the version list from the store on every call, so this setting never delays them. At most 1 day |
| `EncryptionOptions.KeyCacheSize` | 10,000 | The most unwrapped keys cached. Past it, the earliest-cached keys are dropped and unwrapped again on next use |
| `LocalKeyEncryptionKeyOptions.Keys` | required | Key id → base64 of exactly 32 bytes. Keep retired keys until `RewrapAsync` returns 0 |
| `LocalKeyEncryptionKeyOptions.ActiveKeyId` | required | Must name one of `Keys`. Wraps new data keys |

### Design and runtime behavior

- `AddHeadlessEncryption` throws `InvalidOperationException` with no key store or several, no key-encryption key or several, or on a second call.
- `AddHeadlessEncryption` adds the [`keys` verb](#operate-keys-from-the-command-line) to `RunHeadlessAsync`. `AddLookupKeyRetirementGuard<TGuard>()` registers an `ILookupKeyRetirementGuard`.
- Unwrapped data keys live only in process memory, never in a distributed cache. An evicted key is zeroed once no running operation uses it. Concurrent misses for one key share one unwrap.
- Cached keys expire on the registered `TimeProvider`.
- To force fresh reads on this host, inject `IDataKeyCacheInvalidator` and call `Clear()`. It evicts unwrapped keys and active key ids for every scope. Existing operations can finish with their keys. Other hosts and stored keys are unaffected.
- On PostgreSQL and SQL Server, `resources purge` and host-aware test resets preserve the configured key and scope tables by default. If a test intentionally resets them, stop concurrent work, reset the database, call `Clear()` on each surviving host and run `EnsureAsync(FieldContext.HostScope)` before reusing it. Clearing alone leaves the stored versions intact.
- The local KEK wraps with AES-256-GCM under the active key, bound to the data key's scope, id, kind, and version. Its provider name is `Local`.
- A data key wrapped by another provider (the stored `KekProvider` differs from the configured one) fails with `InvalidOperationException` naming that provider, unless it is kept with `KeepPreviousKeyEncryptionKey`.
- Log events: 4300 `DataKeyCreated`, 4301 `DataKeysShredded` (warning), 4302 `DataKeysRewrapped`, and 4303 `DataKeyRetired`.

---

## Headless.Encryption.AzureKeyVault

Wraps data keys with a key held in Azure Key Vault: an RSA key with `UseAzureKeyVault`, or an AES-256 key in a Premium vault or a Managed HSM with `UseAzureKeyVaultAesKey`.

```bash
dotnet add package Headless.Encryption.AzureKeyVault
```

```csharp no-compile
using Azure.Identity;
using Azure.Security.KeyVault.Keys;

builder.Services.AddSingleton(new KeyClient(new Uri("https://pii-kv.vault.azure.net/"), new DefaultAzureCredential()));
builder.Services.AddHeadlessEncryption(setup =>
{
    setup.UsePostgreSql();
    setup.UseAzureKeyVault(); // binds Headless:Encryption:AzureKeyVault ({ "KeyName": "pii-kek" })
});
```

`UseAzureKeyVault` has a parameterless overload (binding `Headless:Encryption:AzureKeyVault` and resolving `KeyClient` from DI), plus `IConfiguration`, `Action<AzureKeyVaultKeyEncryptionKeyOptions>`, and `Action<AzureKeyVaultKeyEncryptionKeyOptions, IServiceProvider>` overloads, each with an optional `clientFactory` (`Func<IServiceProvider, KeyClient>`). Without one, it uses the `KeyClient` registered in DI.

**Verify:** after `resources provision -k EncryptionKeys`, the `KeyEncryptionKey` warm-up unwraps the host key through the vault and the `warmup` readiness check reports `Healthy`. A missing permission or a wrong key name keeps it `Unhealthy`.

### Use an AES key in a Premium vault or a Managed HSM

Create an AES-256 key (`oct-HSM`) with the wrapKey and unwrapKey operations, for example `az keyvault key create --vault-name pii-kv --name pii-aes --kty oct-HSM --size 256 --ops wrapKey unwrapKey` (for a Managed HSM, pass `--hsm-name` instead of `--vault-name`). Then point the `KeyClient` at that vault or Managed HSM and call `UseAzureKeyVaultAesKey`:

```csharp no-compile
using Azure.Identity;
using Azure.Security.KeyVault.Keys;

builder.Services.AddSingleton(new KeyClient(new Uri("https://pii-hsm.managedhsm.azure.net/"), new DefaultAzureCredential()));
builder.Services.AddHeadlessEncryption(setup =>
{
    setup.UsePostgreSql();
    setup.UseAzureKeyVaultAesKey(); // binds Headless:Encryption:AzureKeyVaultAes ({ "KeyName": "pii-aes" })
});
```

`UseAzureKeyVaultAesKey` has the same overloads as `UseAzureKeyVault` (including parameterless binding from `Headless:Encryption:AzureKeyVaultAes`), over `AzureKeyVaultAesKeyOptions`.

To move from an RSA key or the local key, register the AES key as the active provider and keep the old one with `KeepPreviousKeyEncryptionKey` until `RewrapAsync` returns 0. While `UseAzureKeyVault` stays registered as a previous provider, a key wrapped with its public key still unwraps, so run `RewrapAsync` right after the deploy and remove the previous provider as soon as it returns 0. Pass a `clientFactory` to the previous provider when it lives in another vault:

```csharp no-compile
setup.UseAzureKeyVaultAesKey(o => o.KeyName = "pii-aes")
    .KeepPreviousKeyEncryptionKey(previous =>
        previous.UseAzureKeyVault(o => o.KeyName = "pii-kek", _ => new KeyClient(oldVaultUri, credential))
    );
```

**Verify:** the `warmup` readiness check reports `Healthy` as for the RSA key, and after `RewrapAsync` returns 0 every key row stores the provider name `AzureKeyVaultAes`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `AzureKeyVaultKeyEncryptionKeyOptions.KeyName` | required | An RSA key (2048 or 3072 bits) in the vault the `KeyClient` reaches, with the wrapKey and unwrapKey operations |
| `AzureKeyVaultAesKeyOptions.KeyName` | required | An AES-256 key (`oct-HSM`) in the Premium vault or Managed HSM the `KeyClient` reaches, with the wrapKey and unwrapKey operations |

### Design and runtime behavior

- `UseAzureKeyVault` wraps new data keys with RSA-OAEP-256 and `UseAzureKeyVaultAesKey` with AES key wrap (`A256KW`), under the key's current version. Each key row stores the versioned key identifier, and unwrap uses exactly that version. Rotating the key (a new version) never breaks old keys. Keep old versions enabled until `RewrapAsync` returns 0: Key Vault refuses an unwrap under a disabled version as forbidden (403), which surfaces as `RequestFailedException`, not `CryptographicException`.
- A wrapped key moved to another row, or whose version was renumbered, fails to unwrap with `CryptographicException`.
- With `UseAzureKeyVault`, wrapping needs only the public key, so anyone who holds it can wrap a key they chose. With `UseAzureKeyVaultAesKey`, only an identity with the key's wrapKey permission can.
- Each provider unwraps only versions of its configured `KeyName`. A stored key that names another key, in the same vault or not, fails with `CryptographicException`. Rotate by adding a new version of the same key, never by changing `KeyName`, which leaves every key wrapped under the old name unreadable.
- Unwrapping a key wrapped in another vault than the `KeyClient` reaches, or under an identifier without a version, throws `CryptographicException` naming the vault.
- When Key Vault refuses an unwrap because the ciphertext or key type does not match (400) or the key or version is gone (404), both providers throw `CryptographicException` with the `RequestFailedException` as its inner exception. Access, throttling, and outage failures stay `RequestFailedException`.
- The identity needs only wrapKey and unwrapKey on the key: "Key Vault Crypto User" in a vault, "Managed HSM Crypto User" in a Managed HSM. Headless never creates or deletes vault keys. The provider name stored with each key is `AzureKeyVault` for the RSA key and `AzureKeyVaultAes` for the AES key, so the two can be registered together while keys move.
- AES keys in a Premium vault entered public preview on 2026-07-30. Check their current status on Azure's key types page before you rely on one in production.
- Size the vault for the unwraps described in [Key service load](#key-service-load).

---

## Headless.Encryption.EntityFramework

Maps `EncryptedValue` properties to binary columns in EF Core. It stores the frame and never decrypts.

```bash
dotnet add package Headless.Encryption.EntityFramework
```

```csharp
using Microsoft.EntityFrameworkCore;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.AddEncryptedValueConversions();
    }
}

public sealed class Beneficiary
{
    public Guid Id { get; init; }
    public EncryptedValue NationalId { get; set; } // required column
    public EncryptedValue? Phone { get; set; } // optional column
}
```

**Verify:** the EF migration for the entity shows `bytea` (PostgreSQL) or `varbinary(max)` (SQL Server) for each `EncryptedValue` column. A test that saves and reloads the entity gets an equal `EncryptedValue`.

### Design and runtime behavior

- `AddEncryptedValueConversions()` applies `EncryptedValueConverter` to every `EncryptedValue` and `EncryptedValue?` property: `bytea` on PostgreSQL, `varbinary(max)` on SQL Server. For one property, use `HasConversion<EncryptedValueConverter>()`. The converter shares the frame's array instead of copying it, so a caller of `ConvertFromProvider` must not change the array it passes in.
- `BlindIndexConverter` stores a `BlindIndex` as its `ToBase64Url()` text. Apply it per property with `HasConversion<BlindIndexConverter>()`, or to every `BlindIndex` and `BlindIndex?` property with `configurationBuilder.AddBlindIndexConversions()` in `ConfigureConventions`. Nothing applies it by default, because a hash column is usually binary. Call the convention only when the model's lookup columns are text.
- Saving the default `EncryptedValue` throws `InvalidOperationException`, because it holds no frame. Encrypt before saving, or map the column as `EncryptedValue?`, which stores null. Saving the default `BlindIndex` throws the same way. Map an optional hash column as `BlindIndex?`.
- Reading bytes that are not a frame throws `FormatException` when the entity is materialized.
- Equality on an encrypted column compares ciphertext, so never query it for a value. Search through a blind index.

---

## Headless.Encryption.PostgreSql

PostgreSQL storage for the wrapped data keys.

```bash
dotnet add package Headless.Encryption.PostgreSql
```

```csharp
builder.Services.AddHeadlessEncryption(setup =>
{
    setup.UsePostgreSql(); // binds Headless:Encryption:PostgreSql when present, falling back to AddPostgreSqlSql
    setup.UseLocalKey(); // binds Headless:Encryption:LocalKey
});
```

**Verify:** `dotnet app.dll resources provision` creates the tables and the host keys, and `resources verify` then passes. A host started without it fails, naming `resources provision`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | required unless `DataSource` is set | The application's database by default. A separate database is allowed |
| `DataSource` | `null` | Caller-owned `NpgsqlDataSource` (not disposed by Headless). Takes precedence over `ConnectionString`; inherited by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source |
| `CommandTimeout` | 30 seconds | |
| `Schema` / `TableName` / `ScopesTableName` | `headless` / `encryption_keys` / `encryption_scopes` | Validated as PostgreSQL identifiers, with `uq_<TableName>_version` and `pk_<ScopesTableName>` within 63 UTF-8 bytes. The two table names must differ |

### Design and runtime behavior

- The key table holds `key_id uuid` (primary key), `scope varchar(200) COLLATE "C"`, `kind smallint`, `version integer`, `kek_provider varchar(64)`, `kek_id varchar(1000)`, `wrapped_key bytea`, and `created_at timestamptz`, unique on (`scope`, `kind`, `version`). The scopes table holds `scope` (primary key), `shredded_at timestamptz` (null unless shredded), and `created_at timestamptz`.
- For a retirement guard over a text column, insert the expression from `Headless.Encryption.PostgreSql.PostgreSqlBlindIndex.KeyVersionSql("national_id_index")` into the predicate `WHERE tenant_id = @scope AND <expression> = @version`. Bind both values as parameters. Pass one unquoted column name. The helper quotes it as one identifier and returns SQL for an integer, with SQL null for a null column. Use it on valid `BlindIndex.ToBase64Url()` text only. It reads the version prefix without validating the hash.
- Each write opens its own connection and a short READ COMMITTED transaction, so it never joins the caller's transaction. A transient fault raised before the commit is retried. Each read is one statement on its own connection.
- The tables are one schema step that `resources provision` applies through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts). It is recorded in `headless_schema_history` as `Encryption/1`, with the configured table names appended when they differ from the defaults. A table dropped by hand is not recreated until that history row is deleted too.

---

## Headless.Encryption.SqlServer

SQL Server storage for the wrapped data keys.

```bash
dotnet add package Headless.Encryption.SqlServer
```

```csharp
builder.Services.AddHeadlessEncryption(setup =>
{
    setup.UseSqlServer(); // binds Headless:Encryption:SqlServer when present, falling back to AddSqlServerSql
    setup.UseLocalKey(); // binds Headless:Encryption:LocalKey
});
```

**Verify:** `dotnet app.dll resources provision` creates the tables and the host keys, and `resources verify` then passes. A host started without it fails, naming `resources provision`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | required | The application's database by default. A separate database is allowed |
| `CommandTimeout` | 30 seconds | |
| `Schema` / `TableName` / `ScopesTableName` | `headless` / `EncryptionKeys` / `EncryptionScopes` | Validated as SQL Server identifiers, with `uq_<TableName>_version` and `pk_<ScopesTableName>` within PostgreSQL's 63-byte cross-provider limit. The two table names must differ |

### Design and runtime behavior

- The key table holds `KeyId uniqueidentifier` (nonclustered primary key), `Scope nvarchar(200) COLLATE Latin1_General_100_BIN2`, `Kind smallint`, `Version int`, `KekProvider nvarchar(64)`, `KekId nvarchar(1000)`, `WrappedKey varbinary(max)`, and `CreatedAt datetimeoffset(7)`, with a clustered unique index on (`Scope`, `Kind`, `Version`). The scopes table holds `Scope` (clustered primary key), `ShreddedAt datetimeoffset(7)` (null unless shredded), and `CreatedAt datetimeoffset(7)`.
- Each write opens its own connection and a short transaction, so it never joins the caller's transaction. A transient fault raised before the commit is retried. Each read is one statement on its own connection.
- The tables are one schema step recorded as `Encryption/1`, as on PostgreSQL.
