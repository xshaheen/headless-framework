---
domain: Feature Management
packages: Features.Abstractions, Features, Features.Storage.EntityFramework, Features.Storage.PostgreSql, Features.Storage.SqlServer
---

# Feature Management

> Feature flags and feature values per tenant and edition, resolved Tenant > Edition > Default, cached, and stored through EF Core, PostgreSQL, or SQL Server.

## Orientation

Install `Headless.Features.Abstractions`, `Headless.Features`, and exactly one storage provider:

| Package | Role |
| --- | --- |
| `Headless.Features.Abstractions` | `Feature<T>`, `IFeatureManager`, `IFeatureDefinitionProvider`, `IFeatureDefinitionManager`, `unit.Features` |
| `Headless.Features` | The implementation, caching, value providers, the definitions seeder, and the HTTP gate (`[RequiresFeature]`) |
| `Headless.Features.Storage.EntityFramework` | Storage in your own `DbContext`, tables created by EF migrations |
| `Headless.Features.Storage.PostgreSql` | Raw ADO.NET storage for PostgreSQL, tables created by `resources provision` |
| `Headless.Features.Storage.SqlServer` | Raw ADO.NET storage for SQL Server, tables created by `resources provision` |

`Headless.Features` references only the host-agnostic `Microsoft.AspNetCore.Authorization` package, so console and worker hosts run every package above without the ASP.NET Core runtime.

Default registration:

```csharp
// Required: a cache, a distributed lock, TimeProvider, and IGuidGenerator.
builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

// The project declares it once, in namespace MyApp: public sealed partial class AppModule : IModule;
builder.Services.AddModule<MyApp.AppModule>(); // using Headless.Hosting; registers MyFeatureDefinitionProvider
builder.Services.AddHeadlessFeatures(setup => setup.UseEntityFramework<AppDbContext>());
```

**Verify:** the host starts. A missing cache fails the start with `MissingRequiredServiceException`. A `DbContext` without the feature entities fails it with `InvalidOperationException` naming `modelBuilder.ConfigureHeadlessFeatures(this)`. In a test, `await features.GetAsync(AppFeatures.MaxUsers)` returns the definition's default.

## Agent Rules

- Inject `IFeatureManager` to read and write feature values. Do not use `Microsoft.FeatureManagement`. It is a separate system with a different model.
- Declare a feature as `public static readonly Feature<bool> Reports = new("Reports");`. The start checks only a key that a static field or property holds with a constant name. A key made anywhere else goes unchecked, and nothing reports it. For a name that exists only at run time, call `Feature.FromRuntimeName<T>(name)`. See [Feature keys](#feature-keys).
- Define features in an `IFeatureDefinitionProvider` with `context.AddGroup(...)` and `group.AddChild(key, defaultValue)`. Do not register it by hand: the [generated module](core.md#generated-module) of its project does. Call `services.AddFeatureDefinitionProvider<T>()` only in a project that has no module.
- Call `AddHeadlessFeatures(setup => ...)` once with one storage provider (`UseEntityFramework`, `UsePostgreSql`, or `UseSqlServer`). A second, different storage provider throws at startup. Calling `AddHeadlessFeatures` again with the same provider is safe.
- Register `ICache`, `IDistributedLock`, `IGuidGenerator`, and `TimeProvider`. The start fails with `MissingRequiredServiceException` when the cache is missing. Registration order does not matter.
- Use the hybrid cache (`UseHybrid`) in production. Every feature gate reads the value cache. On `UseRedis` alone, each feature check is one network round trip, and a second check of the same name in the same request repeats it. [Permissions](permissions.md#grant-store-and-caching) gives the round-trip count of a whole tenant-scoped request.
- Tune options inside the `AddHeadlessFeatures` block: `setup.ConfigureOptions(...)` for `FeatureManagementOptions` (parameterless `ConfigureOptions()` binds `Headless:Features`, plus `IConfiguration` and delegate overloads) and `setup.ConfigureStorage(...)` for schema and table names (parameterless `ConfigureStorage()` binds `Headless:Features:Storage`, plus `IConfiguration` and delegate overloads). `services.Configure<FeatureManagementOptions>(...)` also works in any order.
- For EF storage, register a singleton `IDbContextFactory<TContext>` and call `modelBuilder.ConfigureHeadlessFeatures(this)` in `OnModelCreating`. `AddDbContextFactory`, `AddPooledDbContextFactory`, `AddHeadlessDbContext`, and `AddHeadlessDbContextPool` all register a singleton factory. A scoped or transient factory fails the start with `InvalidServiceLifetimeException`.
- For PostgreSQL or SQL Server storage, run `resources provision` (or `deploy`) at deploy time. The host start never creates tables. It verifies them and fails when a step is missing. See [Resource provisioning](utilities.md#resource-provisioning).
- Run the `seed` verb to save definitions to the database. Do not call `IDynamicFeatureDefinitionStore.SaveAsync` yourself. See [Definition seeding](#definition-seeding).
- Write through `IFeatureManager` or `unit.Features`. Both update the value cache. A write through raw SQL, a direct `DbContext`, or the PostgreSQL or SQL Server repository leaves the cache stale until it expires.
- To commit a feature value with your other writes, write on the unit you hold: `unit.Features.SetForTenantAsync(...)`. The injected `IFeatureManager` never joins a unit. See [Writing feature values inside a unit of work](#writing-feature-values-inside-a-unit-of-work).
- A write stores the value you pass, also when it equals the inherited one, and the scope then stops following later changes to the inherited value. To make a tenant or an edition inherit, call `UnsetForTenantAndCommitAsync` or `UnsetForEditionAndCommitAsync`, or write `null` in a dictionary. Do not write a copy of the inherited value. See [Writing values](#writing-values).
- To write several features atomically, call `SetAndCommitAsync(values, providerName, providerKey)` with an `IReadOnlyDictionary<string, string?>`. See [Writing values](#writing-values).
- For an edit form that must not overwrite another admin's save, read with `GetVersionedAsync(keys, providerName, providerKey)` and save with `SetVersionedAndCommitAsync(values, providerName, providerKey, version)`. A stale save throws `VersionMismatchException` (a subclass of `ConflictException`) with `g:feature_version_mismatch` (`FeatureErrors.Codes.FeatureVersionMismatch`, namespace `Headless.Features.Resources`). Over HTTP, the Headless API exception handler maps it to 412 `g:precondition_failed` when the endpoint accepted an `If-Match` tag, and to 409 `g:feature_version_mismatch` otherwise. See [Editing a group with optimistic concurrency](#editing-a-group-with-optimistic-concurrency).
- `DeleteAndCommitAsync(providerName, providerKey)` removes every value each writable provider stores for one provider key in a single batch (including values whose definition no longer exists), for example every override of a deleted tenant. It skips read-only providers. For a name no provider is registered under, the values left in the feature store are deleted, so you can clean up after a provider you removed. Always pass the key: `null` throws `ArgumentNullException` and never means the current tenant or edition. A key with leading or trailing white space, a NUL character, or an unpaired UTF-16 surrogate throws `ArgumentException`.
- `FeatureDefinition.Providers` limits which providers may hold a value. An empty list allows all. A write through another provider throws `ConflictException` with error code `g:feature_provider_not_allowed` (`FeatureErrors.Codes.FeatureProviderNotAllowed`), and reads ignore a value another provider holds. A feature limited to `Edition` cannot be overridden by a tenant value. The list covers the default too: add `DefaultValue` to it, or a typed read with nothing stored throws `InvalidOperationException` (a nullable type reads `null`, and `IsEnabledAsync` reads `false`).
- Gate HTTP endpoints with `[RequiresFeature("Name")]`, `.WithMetadata(new RequiresFeatureAttribute("Name"))`, or `.RequireAuthorization(policy => policy.RequireFeatures(AppFeatures.Reports))`. The attribute takes the name, because an attribute argument must be a constant. A disabled feature returns 403 (401 for an anonymous caller). `IFeatureManager.EnsureEnabledAsync` in application code throws `ConflictException` instead, returned as 409. See [Gating HTTP endpoints](#gating-http-endpoints).
- Never combine `[AllowAnonymous]` with a feature gate. `[AllowAnonymous]` skips all authorization, feature requirements included.
- Keep feature names, provider names, and provider keys free of leading or trailing white space, NUL characters, and lone UTF-16 surrogates. Every read and write throws `ArgumentException` for such a key instead of trimming it, because SQL Server ignores trailing spaces when it compares keys and would merge `"acme "` with `"acme"`. Normalize keys at your own boundary.

## Core Concepts

### Feature keys

A `Feature<T>` names one feature and fixes its value type. Declare it once and use the field everywhere, so a wrong value type does not compile. An on/off feature is a `Feature<bool>`, and only that type fits `IsEnabledAsync`, `GrantToTenantAndCommitAsync`, and `RequireFeatures`:

```csharp
public static class AppFeatures
{
    public const string ReportsName = "Reports"; // [RequiresFeature(AppFeatures.ReportsName)]

    public static readonly Feature<bool> Reports = new(ReportsName);
    public static readonly Feature<bool> ReportsExport = new("Reports.Export");
    public static readonly Feature<int> MaxExports = new("Reports.MaxExports");
    public static readonly Feature<int> MaxUsers = new("MaxUsers");
}
```

- **Name.** `Name` is what the store, the cache, and `FeatureChangedMessage` use. Changing it orphans the stored values. An empty or white-space name throws `ArgumentException`.
- **Run-time names.** `Feature.FromRuntimeName<T>(name)` makes a key for a name that is only known at run time, such as one an administrator picked. `Feature.FromRuntimeName<string?>(name)` reads and writes the stored text of any feature. Nothing checks such a name before it is used.
- **Define every declared key.** The host does not start while no provider defines one of them. See [Keys that nothing defines](core.md#keys-that-nothing-defines).
- **Attributes keep names.** `[RequiresFeature]` takes a string because an attribute cannot take a field. Declare the name as a `const string` and build the field from it.
- **One key type per name.** The library does not compare the types of two keys with one name. Declare each name once.

### Definitions and values

A *feature definition* is a feature's metadata: name, default value, display text, client visibility, allowed providers, and child features. You declare definitions in code through `IFeatureDefinitionProvider`. The `FeatureDefinitions` seeder can also save them to the database. A *feature value* is the stored value for one subject, such as a tenant id or an edition id.

```csharp
public sealed class MyFeatureDefinitionProvider : IFeatureDefinitionProvider
{
    public void Define(IFeatureDefinitionContext context)
    {
        var group = context.AddGroup("App.Features");

        group.AddChild(AppFeatures.MaxUsers, 10);

        // Nested child features
        var reports = group.AddChild(AppFeatures.Reports, false, new() { DisplayName = "Reports" });
        reports.AddChild(AppFeatures.ReportsExport, false);
        reports.AddChild(AppFeatures.MaxExports, 100);
    }
}
```

`AddChild` requires a default value, so a read of a defined feature always has one, unless `Providers` leaves out `DefaultValue`. For a feature that may have none, use a nullable type and pass `null`. `AddGroup` takes a name. You cannot construct a `FeatureGroupDefinition` yourself.

### Resolution order

Three built-in providers resolve a value, from lowest to highest priority: `DefaultValue` (the definition's `DefaultValue`), `Edition`, and `Tenant`. With no provider named, `GetAsync` asks the highest-priority provider first and returns the first non-null value. The constants are on `FeatureValueProviderNames`.

Place a custom provider with one of two calls. Both work whether they run before or after `AddHeadlessFeatures`:

- `services.AddFeatureValueProvider<T>()` adds `T` above `Tenant`, so it has the highest priority of all. Among several such calls, the last one wins.
- `services.AddFeatureValueProviderBelow<T, THigher>()` adds `T` directly below `THigher`. A read at `THigher` falls back to `T`, and a read at `T` falls back to the providers below it. For example, `AddFeatureValueProviderBelow<PlanFeatureValueProvider, TenantFeatureValueProvider>()` gives `Tenant`, `Plan`, `Edition`, `DefaultValue`. It resolves chained placements regardless of registration order, moves a provider already in the chain, and throws `InvalidOperationException` when the feature options are first resolved if `THigher` is not in the chain or the placements form a cycle.

`Tenant` and `Edition` resolve their key as the explicit provider key when you pass one (`GetForTenantAsync(key, tenantId)`), else the ambient tenant or its edition. Reads with no resolved key return `null` (or empty) without querying storage and fall back. Writes, clears, and deletes with no resolved key throw `MissingTenantContextException` (`Tenant`) or `InvalidOperationException` (`Edition`).

### Edition resolution outside a request

The `Edition` provider reads the edition of the ambient tenant. It takes the edition claim (`UserClaimTypes.EditionId`) from an authenticated identity on the current principal only when that identity belongs to the tenant: its `tenant_id` claim matches `ICurrentTenant.Id` or is absent (which also lets a host-only or single-tenant app carry per-user editions without a tenant), and the manager has not switched to another tenant for the call. Unauthenticated identities are ignored.

Otherwise, and whenever no principal exists (a job or a message consumer restores the tenant, not the principal, and a worker host registers no `ICurrentPrincipalAccessor`), the provider calls your `ITenantEditionResolver`, if you registered one:

```csharp
builder.Services.AddSingleton<ITenantEditionResolver, MyEditionResolver>();
```

`ITenantEditionResolver.GetEditionIdAsync(tenantId, cancellationToken)` maps a tenant id to its edition id. Without a resolver, those reads see no edition value. The framework calls the resolver when a requested feature still needs an edition value. Cache its answer if resolving the edition requires I/O. A write to `Edition` without a provider key goes to the active edition. When none is active, it throws `InvalidOperationException`: pass the edition id instead.

`GetForTenantAsync(key, tenantId)` and `GetAllForTenantAsync(tenantId)` read the edition of `tenantId`, not the caller's. A write for a named tenant stores the value it receives and never asks for that tenant's edition.

### Static and dynamic definition stores

By default, definitions come only from code, built once and held in memory.

Set `IsDynamicFeatureStoreEnabled = true` only when definitions must change at runtime without a redeploy. The dynamic store then reads definitions from the database and caches them in process for `DynamicDefinitionsMemoryCacheExpiration` (default 30 seconds; `TimeSpan.Zero` re-checks the stamp on every read, and a negative value is refused at startup), coordinating instances through a distributed cache stamp and a distributed lock. The `FeatureDefinitions` [warm-up](utilities.md#warm-up) loads it after the host starts. The `warmup` readiness check reports `Unhealthy` until that load succeeds, and a failed load retries in the background. With the dynamic store off, the warm-up does nothing and does not hold readiness.

### Value caching

Resolved values are cached in the registered `ICache`, or in the named cache `FeatureManagementOptions.FeatureValueCacheName` selects. You do not invalidate anything yourself:

- `IFeatureManager` writes and deletes update the affected cache entries. A distributed or hybrid cache propagates the change to other nodes through `CacheInvalidationMessage`, so the window between nodes is the cache backplane's.
- A write through `unit.Features` updates the cache only after its unit commits. A rolled-back unit leaves the cache unchanged.
- When a `unit.Features` write, a `SetVersionedAndCommitAsync` save, a delete's extra provider scopes, or a direct EF `IFeatureValueRecordRepository` write cannot update the cache after the commit, the written entries are removed, so the next read loads the committed value from storage. It logs the fault as warning `FailedToInvalidateFeatureCacheAfterCommit` and never throws, because the write is durable. When the removal fails too, it logs error `FailedToRemoveFeatureCacheAfterFailedSync`, and the old value stays cached until the entry expires (5 hours).
- When any other `IFeatureManager` write (a set without a version, or a delete's requested provider scope) cannot update the cache, the call throws the cache or storage fault, although the value is already stored. The written entries are removed first, so the next read loads the stored value. A delete that throws this way has already published its `FeatureChangedMessage`. When the removal fails too, it logs error `FailedToRemoveFeatureCacheAfterFailedSync`, and the old value stays cached until the entry expires or until a retry clears it.
- Retry a delete that threw until it succeeds. The retry clears the deleted values the first call left cached, also when another writer has added a value to the scope in between, and `DeleteAndCommitAsync(providerName, providerKey)` announces the names it cleared. It keeps throwing while the shared tier of a hybrid cache cannot be reached. The one exception is a scope delete on another instance: it trusts each name its local tier already holds as empty and does not check that name's shared entry, so retry on the instance that threw. When a fault hides the entries from a scope delete, or another caller reads the scope while the delete runs, it also announces defined names that may have held no value. Repeating `unit.Features.DeleteAsync` does the same repair after its commit, and logs a fault as warning `FailedToCheckFeatureCacheAfterDelete` instead of throwing it.
- A retried `DeleteAndCommitAsync(providerName, providerKey)` clears only names that still have a definition. A deleted value whose definition is gone stays cached until the entry expires. It is served only if the definition returns before then, or to a direct `IFeatureValueStore` read. Clear it with `IFeatureValueStore.DeleteAsync(name, providerName, providerKey)`. The first call's `FeatureChangedMessage` lists the names.
- A direct write to the EF `IFeatureValueRecordRepository` also updates the cache.
- A write through raw SQL, a direct `DbContext`, or the PostgreSQL or SQL Server repository leaves the cache stale.
- Concurrent writers and readers leave the last committed value cached. Each store write costs one extra repository read to guarantee this.

### Reacting to a change

`IFeatureManager` publishes one `FeatureChangedMessage` over `IBus` after each successful `SetAndCommitAsync` or `DeleteAndCommitAsync`, and after a `DeleteAndCommitAsync` that removed values and then threw. It lists every feature name the call changed, with `ProviderName` and `ProviderKey` for the scope. Use it to refresh state you copied out of the feature manager instead of polling.

- **Consume on every instance.** The state lives in each process, so use an [every-instance consumer](messaging/consumers.md#every-instance-bus-delivery). Delivery is at most once, so also reload in `OnSubscriptionEstablishedAsync`.
- **Wire contract.** The message name is `headless.features.changed` on `MessageLanes.Bus`, contract version `1` (`FeatureTopics.Changed`). `AddHeadlessFeatures` declares it, so your consumer needs neither a topic nor a contract of its own. Only `MessagingOptions.MessageNamePrefix` applies.
- **Names only.** The message never carries values. Re-read on receipt. A re-read is idempotent and does not depend on delivery order.
- **The writer re-reads too.** `OriginHostName` names the writing host for logs and telemetry. Do not filter on it.
- **Messaging is optional.** Without a Bus, writes still work. With a Queue-only default such as Kafka, the host skips `FeatureChangedMessage`. It publishes nothing for these changes and creates no queue, even with a named Bus. Explicit Bus-only declarations and Bus consumers on the default transport still require Bus support. A failed publish is logged and the write stays committed. Refresh periodically to recover from missed changes.
- **Ordering with commits.** An `IFeatureManager` write commits before it returns, even inside your own `RunAsync(db, …)`, and the message goes out after that commit. A `unit.Features` write publishes from the unit's post-commit callback, under the tenant that wrote it. A rolled-back unit publishes nothing. A crash between the commit and the publish loses the message.
- **Race with cache invalidation.** `FeatureChangedMessage` and `CacheInvalidationMessage` travel on separate subscriptions with no ordering. On a hybrid cache, a peer can re-read before its local tier is evicted and get the old value. When the first re-read shows no change, re-read again a few seconds later, or rely on a periodic refresh.

```csharp
[BusConsumer("app.reload-tenant-features", EveryInstance = true)]
public sealed class ReloadTenantFeatures(TenantFeatureCache cache) : IConsume<FeatureChangedMessage>, IOnSubscriptionEstablished
{
    public async ValueTask ConsumeAsync(ConsumeContext<FeatureChangedMessage> context, CancellationToken ct)
    {
        var message = context.Message;

        // Scope matters: another tenant's or edition's write must not invalidate this tenant's snapshot. Its own
        // edition's write must: a feature the tenant does not override resolves from the edition.
        var concernsThisTenant = message.ProviderName switch
        {
            FeatureValueProviderNames.Tenant =>
                string.Equals(message.ProviderKey, cache.TenantId, StringComparison.Ordinal),
            FeatureValueProviderNames.Edition =>
                string.Equals(message.ProviderKey, cache.EditionId, StringComparison.Ordinal),
            _ => false,
        };

        if (!concernsThisTenant)
        {
            return;
        }

        if (message.FeatureNames.Any(cache.Tracks))
        {
            await cache.ReloadAsync(ct);
        }
    }

    // Announcements published while this process was not subscribed never arrive. That includes the first
    // establishment: anything loaded at startup was read before the subscription went live.
    public async ValueTask OnSubscriptionEstablishedAsync(SubscriptionEstablishedContext context, CancellationToken ct)
    {
        await cache.ReloadAsync(ct);
    }
}
```

**Verify:** in an integration test with messaging, call `SetForTenantAndCommitAsync` for a tracked feature and assert the consumer reloaded.

### Writing values

`SetAndCommitAsync(key, value, providerName, providerKey)` writes one value. `SetAndCommitAsync(values, providerName, providerKey)` writes a batch from an `IReadOnlyDictionary<string, string?>` of stored texts keyed by feature name. The one-key call is the one-entry batch.

- A write stores the value it receives, also when the value equals what the scope inherits. The scope then keeps that value when the default or its edition changes. An empty string is a value and does not clear. With `SetAndCommitAsync`, write only the values a user changed, because writing back every value a form displayed fixes all of them at that scope. A versioned save takes every name you read, with `null` for a name the scope does not set ([Editing a group with optimistic concurrency](#editing-a-group-with-optimistic-concurrency)).
- **Stored text.** A typed write stores a string as it is and every other type as JSON: `gold`, `30`, `true`. To put a value that is not a string in a dictionary, serialize it with `JsonSerializer.Serialize(value, StorageJson.For(featureManager))`.
- **Reading the text back.** A `bool` accepts any letter case, and blank text reads `false`. For other types, blank text and the JSON text `null` hold no value, so the read returns the definition's default. Text that is not a value of the type throws `InvalidOperationException` naming the feature and never the text.
- **A string stored with quotation marks.** A string that was stored as JSON (`"gold"`, with the quotation marks) reads back with them, because a string feature is raw text. Write such a value again.
- A `null` value, or an `Unset*` call, makes the scope inherit again: it clears that feature's row under the exact provider key the provider resolves. It does not clear the feature under other keys.
- Every name, the provider, and its writability are checked before anything is written. An undefined name or a read-only provider rejects the whole batch with `ConflictException` and changes nothing.
- The built-in stores write the batch in one transaction. A failed write leaves every value unchanged. A successful one publishes a single `FeatureChangedMessage` listing every name.
- An empty dictionary writes and publishes nothing.
- Atomicity holds per provider. When several registered providers share `providerName`, each writes the batch in its own transaction.
- The stores open their own connection and transaction. An `IFeatureManager` write does not join a unit of work you have open, and rolling that unit back does not undo it. Use `unit.Features` for that.
- When a concurrent writer inserts or deletes one of the batch's rows between the store's read and its save, or the save loses a deadlock, the store reads again and retries, up to three attempts. The last writer wins.

### Editing a group with optimistic concurrency

An edit form reads a group of features for one scope (an edition or a tenant), lets an admin change them, and saves them back. `GetVersionedAsync` returns the values and the group's version. `SetVersionedAndCommitAsync` saves only while the group still has that version. Otherwise it throws `VersionMismatchException` (a subclass of `ConflictException`) with the error code `g:feature_version_mismatch` and writes nothing. Over HTTP, the version is the `ETag`, and the save takes it in `If-Match` through `.RequireIfMatch()` (or `[RequireIfMatch]` on MVC). When the endpoint's `If-Match` check accepted the tag, the Headless API exception handler answers a stale save with 412 `g:precondition_failed`; without an accepted `If-Match` tag (for example when the version travels in the request body), it answers 409 with `g:feature_version_mismatch`.

```csharp
Feature[] reporting = [AppFeatures.Reports, AppFeatures.MaxExports];

app.MapGet("/editions/{editionId}/features/reporting", async (string editionId, IFeatureManager features, HttpResponse response, CancellationToken ct) =>
{
    var group = await features.GetVersionedAsync(reporting, FeatureValueProviderNames.Edition, editionId, cancellationToken: ct);
    response.Headers.ETag = EntityTag.CreateStrong(group.Version).HeaderValue;

    return Results.Ok(group.Values.ToDictionary(x => x.Name, x => x.Value));
});

app.MapPut("/editions/{editionId}/features/reporting", async (string editionId, Dictionary<string, string?> body, IIfMatchContext ifMatch, HttpResponse response, IFeatureManager features, CancellationToken ct) =>
{
    var version = ifMatch.GetRequiredEntityTag().OpaqueValue;

    // Every name of the group, so an omitted name clears its value instead of failing the version check.
    var values = reporting.ToDictionary(key => key.Name, key => body.GetValueOrDefault(key.Name), StringComparer.Ordinal);
    var savedVersion = await features.SetVersionedAndCommitAsync(values, FeatureValueProviderNames.Edition, editionId, version, ct);
    response.Headers.ETag = EntityTag.CreateStrong(savedVersion).HeaderValue;

    return Results.NoContent();
})
.RequireIfMatch();
```

**Verify:** in a test, call `GetVersionedAsync`, write one of the names with `SetForEditionAndCommitAsync`, then call `SetVersionedAndCommitAsync` with the version you read. It throws `VersionMismatchException` (assignable to `ConflictException`) whose `Error.Code` is `g:feature_version_mismatch`, and the other write's value is still stored. Over HTTP, a stale save on a `.RequireIfMatch()` endpoint answers 412 `g:precondition_failed`; on an endpoint without `RequireIfMatch`, it answers 409 `g:feature_version_mismatch`.

- **The group.** The version covers the names you pass, in one provider scope (`providerName` and the key the provider resolves). A save of one form does not change the version of a form over other names. The two saves still run one after the other, because [every write locks its scope](#concurrent-writes-to-one-scope).
- **Same names on save.** Save exactly the names you read. Another name set has another version, so a save with fewer or more names throws `g:feature_version_mismatch`.
- **Stored representation.** The version covers the current local rows, not write history. An unchanged save changes no stored row of the group and returns the same token. An absent → set → cleared sequence can reuse its original token.
- **Scope-local editing.** `GetVersionedAsync` defaults to `fallback: false`, so it returns only what the scope stores. A save stores every non-null value it receives, also one that equals the inherited value. Do not pass `fallback: true` for an edit form: a form that saves an inherited value back unchanged stores it as a local override, and the scope stops following the inherited value. The version never covers inherited values, so no version mismatch reports it. If you display inherited values, read them separately and never submit them as local values.
- **Read from storage.** `GetVersionedAsync` reads the scope's values from the database, not the cache.
- **Atomicity.** The check and the write run in one transaction that first locks the provider scope, so every other write to it waits until this one ends. Of two saves that change the same group from one version, at most one succeeds. The other sees the committed rows and throws `VersionMismatchException`. A deadlock, serialization, or unique-violation failure, including one reported at commit, triggers a fresh storage read and another attempt, up to three attempts. When the third attempt also conflicts, the save throws the same `VersionMismatchException`, so the client re-reads and retries instead of receiving a 500. A lost commit reply never triggers replay. If storage confirms the intended representation, the save returns its version. Otherwise, the original failure propagates.
- **Returned version.** `SetVersionedAndCommitAsync` returns the resulting token computed inside its transaction. Return that token as the PUT response's ETag, rather than issuing a later GET that could observe another writer. A cache-maintenance failure after a confirmed commit does not reject the save. The store removes the affected entries and logs the fault, as [Value caching](#value-caching) describes.
- **After the commit.** Every write, versioned or not, refreshes the cache and announces the change to other hosts even when the caller's cancellation token fires after the commit. A client that disconnects mid-save therefore cannot leave hosts serving the old value.
- **On its own connection.** `IFeatureManager.SetVersionedAndCommitAsync` commits on its own connection. Do not wrap it in your own transaction or `TransactionScope`: it would not join it, and a rollback of yours would not undo it. To commit the save with your own writes, call `unit.Features.SetVersionedAsync`.
- **Supported stores.** The EF Core, PostgreSQL, and SQL Server storage support it. A custom `IFeatureValueProvider` must implement `GetAllVersionedAsync` and `SetAllVersionedAsync`, and a custom `IFeatureValueRecordRepository` must implement `SaveIfVersionAsync` and compute the version with `FeatureValueVersion.Compute`. The defaults of these three members throw `NotSupportedException`. `IEnlistableFeatureValueProvider.SetAllVersionedEnlistedAsync`, `IFeatureValueStore.SetAllVersionedEnlistedAsync`, `IFeatureValueRecordRepository.SaveIfVersionEnlistedAsync`, and `IUnitOfWorkFeatures.SetVersionedAsync` have no default, so each implementation declares them, test doubles included. One that cannot save inside a unit throws `NotSupportedException`. More than one provider registered under the same name also throws `NotSupportedException`.

#### Saving a versioned group with your own writes

`unit.Features.SetVersionedAsync` checks the version and saves the group in the unit's transaction, so the feature values commit or roll back with your entities, audit rows, and jobs:

```csharp
var savedVersion = await factory.RunAsync(db, async (unit, ct) =>
{
    db.EditionChanges.Add(new EditionChange { EditionId = editionId });
    await db.SaveChangesAsync(ct);

    return await unit.Features.SetVersionedAsync(values, FeatureValueProviderNames.Edition, editionId, version, ct);
}, ct);
```

**Verify:** in a test, read a version, change one of the names with `SetForEditionAndCommitAsync`, then run the block with the version you read. It throws `VersionMismatchException`, and neither your row nor the feature values changed.

- **Version.** Read it with `IFeatureManager.GetVersionedAsync` and pass every name of the group, as for the injected save. Send the returned version as the new `ETag` only after the unit commits.
- **Concurrent writes.** The save locks the provider scope until the unit ends, as [every write does](#concurrent-writes-to-one-scope). An unchanged save locks it too. Of two saves that change the group from one version, one succeeds and the other throws `VersionMismatchException`. When the first unit rolls back, the waiting save can succeed.
- **Isolation.** It works at the isolation level the unit already has. Above read committed, a write to another name of the same scope that commits after your unit's first read can also fail the save, with `VersionMismatchException` or, at the commit of a PostgreSQL `Serializable` unit, with a serialization failure (`40001`) that reaches you unchanged.
- **After a mismatch, let the unit roll back.** Do not catch `VersionMismatchException` inside the block and keep writing: the database may have ended the transaction. The save makes one attempt, and any deadlock, serialization failure, or duplicate key it hits also becomes `VersionMismatchException`. A retrying execution strategy does not replay it. Read the group again.
- **After the commit.** The cache changes and `FeatureChangedMessage` goes out only after the unit commits.

### Concurrent writes to one scope

Every write locks its scope until its transaction ends: one provider name and provider key. Two writes to one scope run one after the other, also when they touch different names. Writes to different scopes do not wait for each other's lock, and reads do not take it.

- **Keep a unit short after its first write.** Other writes to the scope wait until the unit commits or rolls back.
- **Use one path per unit.** After `unit.Features` wrote a scope, do not await `IFeatureManager` for that scope inside the same unit. The injected manager uses its own connection, so it waits for your unit while your unit waits for it, until the command times out.
- **No `TransactionScope` with EF Core storage.** Every write on the injected services opens its own transaction, so one inside your `TransactionScope` throws `InvalidOperationException`. To commit a write with your own, use `unit.Features`.
- **Lock order.** Two units that write the same scopes in opposite orders can deadlock. The database ends one of them. Write the scopes in one fixed order.
- **Lock rows stay.** The lock is a row in the `feature_value_scopes` table (`FeatureValueScopes` outside PostgreSQL). It stays after the scope's values are deleted, and it holds the provider key, which can be a user ID. Do not delete lock rows while hosts run. Include the table when you erase a user's data, and delete the row in a maintenance window.
- **First writes on SQL Server.** The first write to a scope creates its lock row and also locks the gap beside it. First writes to neighboring scopes can wait for it until its transaction ends. Later writes lock only their own row.
- **SQL Server row locks still count.** With `READ_COMMITTED_SNAPSHOT` off, a read can wait for an uncommitted row of the same table. When the table is small enough that SQL Server scans it, that row can belong to another scope. Turn `READ_COMMITTED_SNAPSHOT` on so that reads do not wait.
- **Raw SQL takes no lock.** A script that changes values directly is not serialized with these writes. A versioned save can then miss its change.

**Verify:** in a test, write a scope through `unit.Features` in an open unit, then start an `IFeatureManager` write to the same scope on another connection. It completes only after the unit ends.

### Writing feature values inside a unit of work

`unit.Features` is the write that joins your unit. `Headless.Features.Abstractions` adds it to `IUnitOfWork` (namespace `Headless.UnitOfWork`). It has each manager write under the same name without `AndCommit`: `SetAsync` (one key or a dictionary batch), `UnsetAsync`, `SetVersionedAsync` ([a group with optimistic concurrency](#saving-a-versioned-group-with-your-own-writes)), `DeleteAsync(providerName, providerKey)`, and `SetForTenantAsync`, `UnsetForTenantAsync`, `SetAllForTenantAsync`, `GrantToTenantAsync` and `RevokeFromTenantAsync` (one key or several), and `DeleteForTenantAsync`, with the same six for `Edition`. A null tenant or edition ID throws `ArgumentNullException`; it never means the current one. Each call runs on the unit's connection and transaction, so the value commits or rolls back with your other writes:

```csharp
await factory.RunAsync(db, async (unit, ct) =>
{
    var subscription = new Subscription { TenantId = tenantId }; // inside, because the block can run again
    db.Subscriptions.Add(subscription);
    await db.SaveChangesAsync(ct);
    await unit.Features.GrantToTenantAsync(AppFeatures.Reports, subscription.TenantId, ct);
}, ct);
```

A manager write inside a unit still commits alone, and [HF2010](diagnostics.md#hf2010) warns about it. See [Names of writes that commit alone](unit-of-work.md#names-of-writes-that-commit-alone).

- **Which unit joins.** Any unit with a live relational transaction on the database the storage uses: an EF unit (`RunAsync(db, …)`) or a raw ADO.NET unit (`RunAsync(connection, …)`), on all three stores. A unit on another database, a unit with no resource, or a completed unit throws `InvalidOperationException` before any write, and the unit stays usable. `unit.Features` also throws `InvalidOperationException` when `AddHeadlessFeatures` was not called.
- **EF with a retrying execution strategy.** A context with `EnableRetryOnFailure` joins only from inside `RunAsync(db, …)`. From a raw ADO.NET unit it throws `InvalidOperationException` naming `RunAsync(db, …)`.
- **Deleting a scope.** `unit.Features.DeleteAsync` deletes every value each writable provider stores for the key, including values whose definition no longer exists. It treats the key and an unregistered provider name as `IFeatureManager.DeleteAndCommitAsync` does.
- **One attempt.** An enlisted batch is not retried on a concurrent-writer collision. The failed statement aborts the unit's transaction, and the unit's owner decides whether to run the unit again.
- **After commit.** The cache update and `FeatureChangedMessage` run after the unit commits. A rolled-back unit does neither.
- **Replay.** Inside an owned `RunAsync` block, the writes replay with the block. Inside an observed unit (a domain-event handler in the `HeadlessDbContext` save pipeline), the first write calls `IUnitOfWork.PreventRetry()`.
- **Custom providers.** `unit.Features` refuses an `IFeatureValueProvider` that does not also implement `IEnlistableFeatureValueProvider`. See [Custom value providers](#custom-value-providers).
- **Replacing `IFeatureManager`.** `unit.Features` keeps using the framework's implementation.

**Verify:** in a test, throw after `unit.Features.SetForTenantAsync(...)` inside `RunAsync` and assert `GetForTenantAsync` still returns the old value.

### Definition validation

A zero-I/O startup validator builds the static definitions during host startup and `dotnet app.dll check`, failing fast on a duplicate feature or group name, or on a [declared key that no provider defines](core.md#keys-that-nothing-defines).

### Definition seeding

`AddHeadlessFeatures` registers a seeder named `FeatureDefinitions`. When `SaveStaticFeaturesToDatabase` is true (the default), it saves the code definitions to the database under a distributed lock.

- The host start does not seed. In production, run the `seed` verb in the deployment (`dotnet app.dll seed`). In development, call `services.AddDeployStepsOnStartup(o => o.Resources = ResourceStartupAction.None)`. `HeadlessTestServer` seeds by default. See [Database Seeders](utilities.md#database-seeders).
- A failed save retries up to 10 times with jittered exponential back-off, capped at 30 seconds, on the system clock. A `FakeTimeProvider` does not speed the retries up. Cancellation, `ArgumentException`, and `NotSupportedException` fail at once. A failed seed fails the `seed` verb, or the host start under `AddDeployStepsOnStartup`.
- Re-seeding unchanged definitions leaves the database untouched. When a previous attempt committed the rows before updating the common cache stamp, the next attempt updates that stamp.
- A definition's `ExtraProperties` keep their key case. Values read back as `string`, `bool`, `long`, `decimal`, or `JsonElement`. Read them with `GetProperty<T>(name)`.
- A definition value too long for its column throws `ArgumentOutOfRangeException` when definitions are saved. See [Column lengths](#column-lengths).

A host that never seeds still serves its code definitions from memory. But definitions listed in `DeletedFeatures` or `DeletedFeatureGroups` stay in the database, and other applications sharing the database keep serving stale definitions.

**Verify:** `dotnet app.dll seed verify` reports the store current after a seed run.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
|---|---|---|---|
| `Headless.Features.Storage.EntityFramework` | You use EF Core and manage schema with EF migrations | You want no EF dependency | Works on any EF-supported database. The start fails when a feature entity is missing from the model |
| `Headless.Features.Storage.PostgreSql` | You use PostgreSQL without EF Core | You run SQL Server or want EF migrations | `resources provision` creates the tables. Table names are checked against PostgreSQL identifier rules |
| `Headless.Features.Storage.SqlServer` | You use SQL Server without EF Core | You run PostgreSQL or want EF migrations | `resources provision` creates the tables. Table names are checked against SQL Server identifier rules |

---

## Headless.Features.Abstractions

The contracts application code calls. It references no ASP.NET Core package.

### Setup

```bash
dotnet add package Headless.Features.Abstractions
```

```csharp
public sealed class ReportService(IFeatureManager features)
{
    public async Task ProcessAsync(string tenantId, CancellationToken ct)
    {
        // The current tenant's value
        if (await features.IsEnabledAsync(AppFeatures.Reports, ct))
        {
            // report logic
        }

        // A named tenant's value, as an int
        var maxUsers = await features.GetForTenantAsync(AppFeatures.MaxUsers, tenantId, ct);
    }
}

public sealed class TenantOnboardingService(IFeatureManager features)
{
    public Task GrantReportsAsync(string tenantId) => features.GrantToTenantAndCommitAsync(AppFeatures.Reports, tenantId);

    public Task RevokeReportsAsync(string tenantId) => features.RevokeFromTenantAndCommitAsync(AppFeatures.Reports, tenantId);

    public Task SetSeatsAsync(string tenantId, int seats) => features.SetForTenantAndCommitAsync(AppFeatures.MaxUsers, seats, tenantId);
}
```

**Verify:** in a test with no stored value, `IsEnabledAsync(AppFeatures.Reports)` returns `false` and `GetAsync(AppFeatures.MaxUsers)` returns `10`, the definition defaults.

### API and behavior

- `GetAsync(key)` returns the typed value, resolved through the whole chain. `IFeatureManager.GetValueAsync(key, providerName, providerKey, fallback)` returns a `FeatureValue` with the stored text and the `FeatureValueProvider` that supplied it. Both throw `ConflictException` for an undefined feature.
- `GetAllAsync(keys)` takes an `IReadOnlyCollection<Feature>`, resolves it through the full chain in one call, and returns a `Dictionary<string, FeatureValue>`. A feature with no value maps to a `FeatureValue` whose `Value` is `null`. Undefined names are omitted. Each provider is asked once for the whole set, so prefer it over a loop of `GetAsync`.
- `GetAllAsync(providerName, …)`, `GetAllAsync(keys, providerName, …)`, `GetAllForTenantAsync`, and `GetAllForEditionAsync` read one provider's values (all definitions or a named batch) and return `IReadOnlyList<FeatureValue>`.
- Other extension members on `IFeatureManager`: `IsEnabledAsync`, `EnsureEnabledAsync`, `SetAndCommitAsync`, `UnsetAndCommitAsync`. `IsEnabledAsync(requiresAll, keys)` and `EnsureEnabledAsync(requiresAll, keys)` read every key in one `GetAllAsync` call. An undefined feature in such a set throws `ConflictException`, unless an earlier key already decided the answer.
- `EnsureEnabledAsync` throws `ConflictException` for a disabled feature. The Headless exception handler returns it as 409 with error code `g:feature_currently_not_available` (`FeatureErrors.Codes.FeatureCurrentlyNotAvailable`).
- Tenant members: `GetForTenantAsync`, `GetAllForTenantAsync` (all or named batch), `SetForTenantAndCommitAsync`, `UnsetForTenantAndCommitAsync`, `SetAllForTenantAndCommitAsync`, `GrantToTenantAndCommitAsync` (one key or several), `RevokeFromTenantAndCommitAsync` (one key or several), `DeleteForTenantAndCommitAsync`. Edition members have the same names with `Edition` in place of `Tenant`. Every explicit-key helper (`*ForTenant*`, `*ToTenant*`, `*FromTenant*`, `*ForEdition*`, `*ToEdition*`, `*FromEdition*`, and the corresponding `unit.Features` helpers) rejects a `null` identifier with `ArgumentNullException` instead of falling back to the ambient tenant or edition.
- `FeatureValueProviderNames` holds the constants `Tenant`, `Edition`, and `DefaultValue`.
- `FeatureGroupDefinition.GetFlatFeatures()` lists a group's features depth first.

---

## Headless.Features

The implementation, the registration, and the HTTP gate.

### Setup

```bash
dotnet add package Headless.Features
```

Register the required services, then `AddHeadlessFeatures` with a storage provider:

```csharp
var builder = WebApplication.CreateBuilder(args);

// Required dependencies
builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

// Add the project's module, which registers its feature definitions
// The project declares it once, in namespace MyApp: public sealed partial class AppModule : IModule;
builder.Services.AddModule<MyApp.AppModule>(); // using Headless.Hosting;

// Register the management core + storage in one call
builder.Services.AddHeadlessFeatures(setup => setup.UseEntityFramework<AppDbContext>());
```

To add a custom value provider:

```csharp
// T must implement IFeatureValueReadProvider (read-only) or IFeatureValueProvider (read-write)
builder.Services.AddFeatureValueProvider<MyCustomFeatureValueProvider>();
```

**Verify:** the host starts. Without a cache registration, the start fails with `MissingRequiredServiceException`. After `dotnet app.dll seed`, `dotnet app.dll seed verify` reports the `FeatureDefinitions` seeder current.

### Configuration

#### FeatureManagementOptions

Set through `setup.ConfigureOptions(...)` (an `(options, IServiceProvider)` overload exists) or `services.Configure<FeatureManagementOptions>(...)`:

```csharp
services.AddHeadlessFeatures(setup =>
{
    setup.ConfigureOptions(options =>
    {
        // Distributed lock key coordinating cross-instance definition saves (default: "features:common_update_lock")
        options.CrossApplicationsCommonLockKey = "features:common_update_lock";

        // Route feature-value cache to a named ICache instance; null/empty uses the default ICache
        options.FeatureValueCacheName = null;

        // Persist static definitions to the DB when the host seeds (default: true)
        options.SaveStaticFeaturesToDatabase = true;

        // Enable the dynamic definition store (default: false)
        options.IsDynamicFeatureStoreEnabled = false;

        // How long dynamic definitions stay in the in-process cache before the distributed stamp is re-checked (default: 30 seconds; TimeSpan.Zero re-checks on every read, negative refused at startup)
        options.DynamicDefinitionsMemoryCacheExpiration = TimeSpan.FromSeconds(30);
    });
    setup.UseEntityFramework<AppDbContext>();
});
```

The validator rejects an empty lock key, a negative `DynamicDefinitionsMemoryCacheExpiration`, a zero or negative value for every other expiry, and a white-space-only `FeatureValueCacheName`.

#### FeaturesStorageOptions

Set schema and table names through `setup.ConfigureStorage(...)`, or bind them from `Headless:Features:Storage` with `setup.ConfigureStorage()` (or its `IConfiguration` overload). Bind `FeatureManagementOptions` from `Headless:Features` with `setup.ConfigureOptions()` (or its `IConfiguration` overload):

```csharp
services.AddHeadlessFeatures(setup =>
{
    setup.ConfigureStorage(o =>
    {
        o.Schema = "headless"; // default, shared by every Headless feature
        o.FeatureValuesTableName = null; // default: feature_values on PostgreSQL, FeatureValues elsewhere
        o.FeatureValueScopesTableName = null; // default: feature_value_scopes / FeatureValueScopes
        o.FeatureDefinitionsTableName = null; // default: feature_definitions / FeatureDefinitions
        o.FeatureGroupDefinitionsTableName = null; // default: feature_group_definitions / FeatureGroupDefinitions
    });
    setup.UseEntityFramework<AppDbContext>();
});
```

- On PostgreSQL, tables, columns, keys, and indexes are snake_case (`feature_values`, `provider_key`, `pk_feature_values`, `ix_feature_values_provider_name_provider_key`). On SQL Server and other databases they are PascalCase (`FeatureValues`, `ProviderKey`, `PK_FeatureValues`, `IX_FeatureValues_ProviderName_ProviderKey`). The raw providers and the EF mapping produce the same names on the same database.
- A table name you set is used verbatim, and its key and index names derive from it (`pk_MyValues`).
- PostgreSQL truncates identifiers longer than 63 bytes, so every provider refuses a table name whose longest derived key or index name would exceed that: at most 23 characters for the values table, 49 for definitions, 55 for groups, and 60 for scopes. Set custom names at the first install. Changing a name later makes `resources provision` run every schema step again, which creates new empty tables for the names you changed and, on SQL Server, rebuilds indexes, so do it in a maintenance window.

##### Column lengths

Each string column's maximum length is an option on `FeaturesStorageOptions`:

| Option | Column | Default |
| --- | --- | --- |
| `FeatureValuesNameMaxLength` | values `Name` | 128 |
| `FeatureValuesValueMaxLength` | values `Value` | 128 |
| `FeatureValuesProviderNameMaxLength` | values and scopes `ProviderName` | 64 |
| `FeatureValuesProviderKeyMaxLength` | values and scopes `ProviderKey` | 64 |
| `FeatureDefinitionsNameMaxLength` | definitions `Name` and `ParentName` | 128 |
| `FeatureDefinitionsDisplayNameMaxLength` | definitions `DisplayName` | 256 |
| `FeatureDefinitionsDescriptionMaxLength` | definitions `Description` | 256 |
| `FeatureDefinitionsDefaultValueMaxLength` | definitions `DefaultValue` | 256 |
| `FeatureDefinitionsProvidersMaxLength` | definitions `Providers` | 256 |
| `FeatureGroupDefinitionsNameMaxLength` | group definitions `Name` and definitions `GroupName` | 128 |
| `FeatureGroupDefinitionsDisplayNameMaxLength` | group definitions `DisplayName` | 256 |

```csharp
setup.ConfigureStorage(o => o.FeatureValuesProviderKeyMaxLength = 128);
```

- Each value must be between 1 and 4000. The registration refuses anything else when the options are first read.
- One option sets the EF Core model, the raw providers' `CREATE TABLE`, and their parameter sizes. Set it before the tables are created.
- A provider key or provider name that does not fit throws `ArgumentException` before the write, and the message names the option to raise. The check runs on every database, so EF Core on SQLite refuses the key too, although SQLite would store it. SQL Server counts an emoji as two characters, so its database, not this check, refuses a key that is too long only by that count. Reading or deleting such a key finds nothing and does not throw.
- A definition value that does not fit throws `ArgumentOutOfRangeException` when definitions are saved.
- The values table's unique indexes cover `Name`, `ProviderName`, and `ProviderKey`; the definitions table indexes `Name` and `GroupName`, and the group definitions table `Name`. SQL Server limits a nonclustered index key to 1,700 bytes (850 `nvarchar` characters), so the three values lengths together, and each indexed name length, must total at most 850. The registration refuses a wider configuration when the options are first read, on every provider, so one configuration stays valid on each database. `Value` is not indexed.

**Changing a length after the tables exist needs a migration in your application.** The option does not alter an existing column, and `resources provision` never re-runs an applied step. Change the option and the column in the same release:

- **EF Core storage**: change the option, then add a migration (`dotnet ef migrations add WidenFeatureValueProviderKeyColumn`). It contains the `AlterColumn`.
- **Raw PostgreSQL or SQL Server storage**: run the `ALTER` with the tool that owns your schema, then deploy the option.

  ```sql
  -- PostgreSQL: widening a varchar changes metadata only and keeps its indexes
  ALTER TABLE headless.feature_values ALTER COLUMN provider_key TYPE character varying(128);
  ALTER TABLE headless.feature_value_scopes ALTER COLUMN provider_key TYPE character varying(128);

  -- SQL Server: drop the unique indexes that filter on the column, or the ALTER fails. Restate the collation and the
  -- nullability, or the column takes the database and session defaults.
  DROP INDEX [IX_FeatureValues_Name_ProviderName_ProviderKey] ON [headless].[FeatureValues];
  DROP INDEX [IX_FeatureValues_Name_ProviderName_NullProviderKey] ON [headless].[FeatureValues];
  ALTER TABLE [headless].[FeatureValues] ALTER COLUMN [ProviderKey] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
  CREATE UNIQUE NONCLUSTERED INDEX [IX_FeatureValues_Name_ProviderName_ProviderKey] ON [headless].[FeatureValues] ([Name], [ProviderName], [ProviderKey]) WHERE [ProviderKey] IS NOT NULL;
  CREATE UNIQUE NONCLUSTERED INDEX [IX_FeatureValues_Name_ProviderName_NullProviderKey] ON [headless].[FeatureValues] ([Name], [ProviderName]) WHERE [ProviderKey] IS NULL;
  ALTER TABLE [headless].[FeatureValueScopes] DROP CONSTRAINT [PK_FeatureValueScopes];
  ALTER TABLE [headless].[FeatureValueScopes] ALTER COLUMN [ProviderKey] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL;
  ALTER TABLE [headless].[FeatureValueScopes] ADD CONSTRAINT [PK_FeatureValueScopes] PRIMARY KEY NONCLUSTERED ([ProviderName], [ProviderKey]);
  ```

The lock table repeats `ProviderName` and `ProviderKey`. Widen both tables together: a write whose value does not fit the lock table fails. Stop the hosts while the SQL Server lock table has no primary key. Widen the column before, or with, the code that writes longer values. Narrowing a column that holds longer values fails on both databases, so shorten the data first.

### Runtime behavior

- `IFeatureManager` is a singleton. A replacement must be singleton-safe, because the feature authorization handler holds it.
- `AddHeadlessFeatures` registers an `AsyncLocal` `ICurrentTenant` fallback. A real tenancy registration replaces it.
- `AddHeadlessFeatures` calls `AddUnitOfWork()`, so `IUnitOfWorkFactory` resolves.
- The `FeatureDefinitions` warm-up adds the `warmup` readiness check. It loads and holds readiness only when `IsDynamicFeatureStoreEnabled` is true. After the load it logs a warning (`UndefinedFeatureKeys`) for each declared key that neither store defines.

### Custom value providers

Implement `IFeatureValueReadProvider` (read-only) or `IFeatureValueProvider` (read-write) and register it with `services.AddFeatureValueProvider<T>()` (highest priority) or `services.AddFeatureValueProviderBelow<T, THigher>()` (directly below `THigher`), as [Resolution order](#resolution-order) describes. `AddFeatureValueProvider<T>()` is idempotent by type.

- Implement `IFeatureValueReadProvider.GetAllAsync`. Every multi-name read (`GetAllAsync(featureNames)`, `GetAllAsync(providerName, …)`, and multi-name `IsEnabledAsync` and `EnsureEnabledAsync`) asks each provider once with the whole batch through it. Without it, the provider's features disappear from bulk results.
- `IFeatureValueProvider.SetAllAsync` defaults to one `SetAsync` or `ClearAsync` per entry; override it when your source can apply a batch atomically. Implement `IFeatureValueProvider.DeleteAllAsync` to delete every value stored under a provider key in one operation.
- To join a unit of work, also implement `IEnlistableFeatureValueProvider` (`SetAllEnlistedAsync` and `DeleteAllEnlistedAsync`). `StoreFeatureValueProvider` already does. Without it, a write or delete through `unit.Features` throws `NotSupportedException` naming the provider and the interface, and writes nothing in the unit. `GetAllEnlistedAsync` and `GetOrDefaultEnlistedAsync` are optional reads on a unit's transaction, and default to the ordinary reads. A write does not call them, so override them only for your own callers. A custom `IFeatureValueRecordRepository` likewise implements `GetListEnlistedAsync` and `SaveEnlistedAsync`.

### Client-visible features

`IClientVisibleFeaturesReader.GetAsync(PrincipalContext, …)` returns the effective value of every feature whose definition sets `IsVisibleToClients`, keyed by name. Use it to build the configuration your front end receives. Headless ships no endpoint. See the client-config recipe in [Permissions](permissions.md).

It resolves for the principal and tenant in the `PrincipalContext`, not the ambient ones, and restores the ambient ones afterwards. Pass `TenantId: null` for the host. That makes it safe in a login or token-refresh response, where the new principal is not yet ambient. In a host without an `ICurrentPrincipalAccessor`, the principal's edition claim is not read, and the edition comes from your `ITenantEditionResolver`.

### Gating HTTP endpoints

A feature gate is an ASP.NET Core authorization requirement. `AddHeadlessFeatures` plus the host's ordinary `AddAuthorization()` and `UseAuthorization()` enforce it. No other registration exists.

- **Declare a gate.** Use `[RequiresFeature]` on a controller, an action, or a Minimal API handler. Use `.WithMetadata(new RequiresFeatureAttribute(...))` on an endpoint, a route group, or `MapControllers()`. Or use a policy: `.RequireAuthorization(policy => policy.RequireFeatures(...))`, or `options.AddPolicy("Reports", policy => policy.RequireFeatures(AppFeatures.Reports))`.
- **Several names.** `RequiresFeatureAttribute` passes when any listed feature is on. Set `IsAnd = true` to require all. `RequireFeatures(requiresAll: true, ...)` does the same for a policy. An attribute with no names adds no requirement. A `FeatureRequirement` with no features throws `ArgumentException` (`ArgumentNullException` for a null collection or element).
- **Stacking.** Each attribute or policy adds its own requirement. A controller gate and an action gate, or a group gate and an endpoint gate, must both pass.
- **Opt out.** `[DisableFeatureCheck]` on an action or handler, or `.WithMetadata(new DisableFeatureCheckAttribute())`, skips every feature requirement on that endpoint, however it was declared. Other policies still apply.
- **Which shape.** The attribute and metadata shapes keep the default and fallback policies in force on the endpoint. `RequireAuthorization(policy => ...)` gives the endpoint a policy of its own, so neither applies there, not even under a group's `RequireAuthorization()`. Prefer the metadata shape when one of them holds a requirement such as `TenantRequirement`.
- **Composition.** The feature requirement joins the endpoint's other authorization data in one policy. `[Authorize("Reports.View")]` and `[RequiresFeature("Reports")]` both apply. A feature gate adds no authenticated-user requirement of its own.
- **Anonymous callers.** The gate applies to anonymous callers too. With the feature off, they get a 401 challenge. With it on, they pass unless another policy requires a user. `[AllowAnonymous]` skips all authorization, feature requirements included, so never combine it with a feature gate.
- **Failure.** A disabled feature fails authorization with the localized "feature currently unavailable" text, in the request culture, so call `UseRequestLocalization()` before `UseAuthorization()`. An authenticated caller gets 403. With `Headless.Api`'s status-codes rewriter (wired by `AddHeadless()` and `UseHeadless()`), the 403 is the standard forbidden problem with the failure reasons as `detail`. Without `Headless.Api`, the caller gets ASP.NET Core's bare 403.
- **403 at the endpoint, 409 in code.** The endpoint gate fails like any authorization requirement. `IFeatureManager.EnsureEnabledAsync` in application code is a business rule: it throws `ConflictException`, returned as 409 with `g:feature_currently_not_available`.
- **Fail-closed wiring.** When the host never calls `UseAuthorization()`, `WebApplication` adds the authorization middleware itself. A host that never calls `AddAuthorization()` fails at startup instead of serving gated endpoints unchecked. `AddControllers()` calls `AddAuthorization()` for you.
- **Middleware order.** Call `UseAuthorization()` after `UseRouting()`, and `UseStatusCodesRewriter()` before it. A host that calls `UseRouting()` without `UseAuthorization()`, or with the implicit middleware ahead of routing, skips feature requirements.
- **Outside HTTP.** An interceptor or a job checks the same attributes through `IMethodInvocationFeatureCheckerService.CheckAsync(context, cancellationToken)`, which reads the `[RequiresFeature]` attributes of a method and, for a public method with a declaring type, its declaring type. On an override chain, an attribute declared directly on the method wins over one it inherits from a base method. Or call `IFeatureManager.EnsureEnabledAsync` directly.
- **Cost.** One request reads every feature its requirements name in one `GetAllAsync` call.

```csharp
builder.AddHeadless();
builder.Services.AddHeadlessFeatures(setup => setup.UsePostgreSql());
builder.Services.AddControllers();

var app = builder.Build();
app.UseHeadless(); // includes UseStatusCodesRewriter()
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

var reports = app.MapGroup("/api/reports")
    .RequireAuthorization("Reports.View")
    .RequireAuthorization(policy => policy.RequireFeatures(AppFeatures.Reports));
reports.MapGet("/", () => Results.Ok());
reports.MapGet("/export", () => Results.Ok())
    .RequireAuthorization(policy => policy.RequireFeatures(requiresAll: true, AppFeatures.Reports, AppFeatures.ReportsExport));
app.MapGet("/api/catalog", () => Results.Ok()).WithMetadata(new RequiresFeatureAttribute(AppFeatures.ReportsName)); // keeps the default and fallback policies
reports.MapGet("/status", () => Results.Ok()).WithMetadata(new DisableFeatureCheckAttribute()); // reachable while "Reports" is off

[ApiController]
[Route("reports")]
[RequiresFeature("Reports")]
public sealed class ReportsController : ControllerBase
{
    [HttpGet]
    public IActionResult List() => Ok();

    [HttpGet("export")]
    [RequiresFeature("Reports.Export")] // checked in addition to "Reports"
    public IActionResult Export() => Ok();

    [HttpGet("status")]
    [DisableFeatureCheck] // reachable while "Reports" is off
    public IActionResult Status() => Ok();
}
```

**Verify:** in a `HeadlessTestServer` test, revoke the feature for the tenant and assert the gated endpoint returns 403 for an authenticated caller and 401 for an anonymous one, then grant it and assert 200.

---

## Headless.Features.Storage.EntityFramework

Feature storage in your own `DbContext`. The package ships no `DbContext` of its own.

### Setup

```bash
dotnet add package Headless.Features.Storage.EntityFramework
```

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        // Resolves FeaturesStorageOptions from the context's service provider —
        // no need to inject IOptions<FeaturesStorageOptions> into the constructor.
        modelBuilder.ConfigureHeadlessFeatures(this);
    }
}

builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseNpgsql(connectionString)
);

// AddHeadlessFeatures registers the management core automatically.
builder.Services.AddHeadlessFeatures(setup =>
{
    setup.ConfigureStorage(storage => storage.Schema = "app_features");
    setup.UseEntityFramework<AppDbContext>();
});
```

Then add an EF migration for the feature tables. The EF provider writes no DDL. The model includes the [scope lock table](#concurrent-writes-to-one-scope), so an existing database needs a migration that creates it.

If you use `HeadlessDbContext`, register a dispatcher with `builder.Services.AddHeadlessDbContextServices().AddDomainEvents();` so the save pipeline can dispatch lifecycle events for feature definitions and values. Without one, a host that defines features does not start, because saving their definitions in the `seed` step would throw. A host that defines none, or sets `FeatureManagementOptions.SaveStaticFeaturesToDatabase` to `false`, may only read, so it starts, and its first write throws instead. A plain EF `DbContext` needs no dispatcher.

**Verify:** the host starts. A context that does not map the feature entities fails the start with `InvalidOperationException`: "the registered DbContext ... does not contain ... Call `modelBuilder.ConfigureHeadlessFeatures(this)`".

### Configuration

- `ConfigureHeadlessFeatures(this)` reads `FeaturesStorageOptions` from the context's service provider and picks the naming style from the database provider: snake_case on Npgsql, PascalCase on every other provider.
- `ConfigureHeadlessFeatures(FeaturesStorageOptions options, StorageNamingStyle style)` takes options you already hold. Pass `HeadlessStorageNaming.ForProvider(Database.ProviderName)` (namespace `Headless.Hosting`) so the style matches the database.
- On SQL Server, `ConfigureHeadlessFeatures(this)` sets `Latin1_General_100_BIN2` on `FeatureValueRecord.Name`, `FeatureValueRecord.ProviderName`, `FeatureValueRecord.ProviderKey`, `FeatureDefinitionRecord.GroupName`, `FeatureDefinitionRecord.Name`, and `FeatureGroupDefinitionRecord.Name` so names and keys that differ in case or accent stay distinct. It sets the same collation on `FeatureValueScope.ProviderName` and `FeatureValueScope.ProviderKey`, so those scopes also have separate lock rows. If you pass `FeaturesStorageOptions` directly or map the entities yourself, set those column collations with `UseCollation("Latin1_General_100_BIN2")`. Startup does not check the lock-row columns. Without the collation on the lock table, writes to scopes that differ only in case wait for each other.
- Startup throws `InvalidOperationException` if the SQL Server model gives any of those value or definition columns a different or unspecified collation. The validator also accepts a model default of `Latin1_General_100_BIN2` when the columns inherit it. The check reads EF metadata, so apply the migration to bring the database into line with the model.
- For an existing EF-managed SQL Server database, generate and apply a collation migration. In both migration directions, drop the index filtered by `ProviderKey IS NULL` before altering `ProviderKey`. Recreate the index afterward. EF Core only rebuilds indexes that list `ProviderKey` as a key or included column.
- `FeaturesStorageOptions` defaults: `Schema = "headless"`, the schema every Headless feature shares (see [Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features)). Table names default to `feature_values`, `feature_value_scopes`, `feature_definitions`, and `feature_group_definitions` on PostgreSQL, and `FeatureValues`, `FeatureValueScopes`, `FeatureDefinitions`, and `FeatureGroupDefinitions` elsewhere. See [Column lengths](#column-lengths).
- Identifier names are validated against SQL Server rules, the stricter set.

### Runtime behavior

- Reads use a fresh context from `IDbContextFactory<TContext>` with `AsNoTracking()`. Writes commit through their own context, so they do not enlist in your outer transaction. Use `unit.Features` for that.
- **`EnableRetryOnFailure`.** The store retries a transient fault as your context's strategy says, except a command that ran past its timeout: that exception reaches you after one attempt, although Npgsql calls it transient. Raise the command timeout if a feature read or write needs longer. Your own queries on the same context keep EF Core's behavior.
- **SQLite.** Run `PRAGMA journal_mode=WAL;` once on the database file. Without it, every write, including the definitions `seed` saves, waits for the reads in progress on the file. See [SQLite in the kit](sql.md#sqlite-in-the-kit).
- `CreatedAt` and `UpdatedAt` on each value row are stamped by the Headless audit save-processor on `HeadlessDbContext`, or from `TimeProvider` on a plain `DbContext`; detached updates preserve the stored `CreatedAt` on both.
- Value uniqueness uses two filtered unique indexes, `(Name, ProviderName, ProviderKey)` where `ProviderKey` is not null and `(Name, ProviderName)` where it is null, so values without a key stay unique on databases that treat NULLs as distinct (PostgreSQL, SQLite).

---

## Headless.Features.Storage.PostgreSql

Raw ADO.NET feature storage for PostgreSQL.

### Setup

```bash
dotnet add package Headless.Features.Storage.PostgreSql
```

```csharp
builder.Services.AddPostgreSqlSql(connectionString);
builder.Services.AddHeadlessFeatures(setup => setup.UsePostgreSql());

// Or give this feature its own connection and schema:
builder.Services.AddHeadlessFeatures(setup =>
{
    setup.ConfigureStorage(storage => storage.Schema = "app_features");
    setup.UsePostgreSql(connectionString);
});
```

Or with full option control:

```csharp
builder.Services.AddHeadlessFeatures(setup =>
{
    setup.UsePostgreSql(options =>
    {
        options.ConnectionString = connectionString;
        options.CommandTimeout = TimeSpan.FromSeconds(60);
    });
});
```

`UsePostgreSql()` with no argument binds `Headless:Features:Storage:PostgreSql` when present and falls back to the connection from `AddPostgreSqlSql`; see [Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features). The other overloads take a connection string, an `IConfiguration` section bound to `PostgreSqlFeaturesOptions`, an `Action<PostgreSqlFeaturesOptions>`, or an `Action<PostgreSqlFeaturesOptions, IServiceProvider>`.

**Verify:** `dotnet app.dll resources provision` creates the tables, and `dotnet app.dll resources verify` then succeeds. A host started before provisioning fails at startup because the schema step is missing.

### Configuration

`PostgreSqlFeaturesOptions`:

| Option | Default | Description |
|---|---|---|
| `ConnectionString` | `""` | PostgreSQL connection string (required unless `DataSource` is set). |
| `DataSource` | `null` | Caller-owned `NpgsqlDataSource` (not disposed by Headless). Takes precedence over `ConnectionString`; inherited by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source. |
| `CommandTimeout` | 30 seconds | Timeout for each command, rounded up to whole seconds. |

Set schema and table names through `setup.ConfigureStorage(...)`.

### Runtime behavior

- `resources provision` applies three schema steps through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts): `Features/1` (tables), `Features/2` (indexes), and `Features/3` (scope lock table). Names are snake_case.
- The host start only verifies the steps. See [Resource provisioning](utilities.md#resource-provisioning).

---

## Headless.Features.Storage.SqlServer

Raw ADO.NET feature storage for SQL Server.

### Setup

```bash
dotnet add package Headless.Features.Storage.SqlServer
```

```csharp
builder.Services.AddSqlServerSql(connectionString);
builder.Services.AddHeadlessFeatures(setup => setup.UseSqlServer());

// Or give this feature its own connection and schema:
builder.Services.AddHeadlessFeatures(setup =>
{
    setup.ConfigureStorage(storage => storage.Schema = "app_features");
    setup.UseSqlServer(connectionString);
});
```

Or with full option control:

```csharp
builder.Services.AddHeadlessFeatures(setup =>
{
    setup.UseSqlServer(options =>
    {
        options.ConnectionString = connectionString;
        options.CommandTimeout = TimeSpan.FromSeconds(60);
    });
});
```

`UseSqlServer()` with no argument binds `Headless:Features:Storage:SqlServer` when present and falls back to the connection from `AddSqlServerSql`; see [Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features). The other overloads take a connection string, an `IConfiguration` section bound to `SqlServerFeaturesOptions`, an `Action<SqlServerFeaturesOptions>`, or an `Action<SqlServerFeaturesOptions, IServiceProvider>`.

**Verify:** `dotnet app.dll resources provision` creates the tables, and `dotnet app.dll resources verify` then succeeds. A host started before provisioning fails at startup because the schema step is missing.

### Configuration

`SqlServerFeaturesOptions`:

| Option | Default | Description |
|---|---|---|
| `ConnectionString` | `""` | SQL Server connection string (required). |
| `CommandTimeout` | 30 seconds | Timeout for each command, rounded up to whole seconds. |

Set schema and table names through `setup.ConfigureStorage(...)`.

### Runtime behavior

- `resources provision` applies four schema steps through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts): `Features/1` (tables, indexes, and table types), `Features/2` (ordinal provider key collation, which rebuilds the value indexes), `Features/3` (scope lock table), and `Features/4` (ordinal feature, group, and provider names, which rebuilds the indexes and the scope table's primary key). Names are PascalCase.
- The host start only verifies the steps. See [Resource provisioning](utilities.md#resource-provisioning).
