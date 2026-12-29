---
domain: Permissions
packages: Permissions.Abstractions, Permissions, Permissions.Storage.EntityFramework, Permissions.Storage.PostgreSql, Permissions.Storage.SqlServer, Permissions.Testing
---

# Permissions

> Dynamic permission grants for users and roles, with explicit deny, caching, ASP.NET Core policy integration, and storage on EF Core, PostgreSQL, or SQL Server.

## Orientation

- `Headless.Permissions.Abstractions`: the contracts for domain and application code. `IPermissionManager`, `IPermissionDefinitionProvider`, the definition model, and `unit.Permissions`.
- `Headless.Permissions`: the runtime. Grant resolution, the grant cache, the definitions seeder, and the ASP.NET Core authorization integration.
- One storage provider: `Headless.Permissions.Storage.EntityFramework` (schema through your EF migrations), `Headless.Permissions.Storage.PostgreSql`, or `Headless.Permissions.Storage.SqlServer` (schema through `resources provision`).
- `Headless.Permissions.Testing`: always-allow doubles for integration tests, an assertion that every endpoint declares a permission, and `SeedPermissionGrantsAsync`, which seeds a subject's grants in one statement.

Register the prerequisites, the definitions, and the runtime with one storage provider:

```csharp
// Prerequisites: TimeProvider, IGuidGenerator, a caching provider, and a distributed lock.
builder.Services.AddHeadlessCaching(setup => setup.UseInMemory()); // production: the hybrid cache, see Caching
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

// The generated module registers OrderPermissionProvider. Then the runtime and its storage in one call.
// The project declares it once, in namespace MyApp: public sealed partial class AppModule : IModule;
builder.Services.AddModule<MyApp.AppModule>(); // using Headless.Hosting;
builder.Services.AddHeadlessPermissions(setup => setup.UseEntityFramework<AppDbContext>());
```

Read a grant with `IPermissionManager.GetAsync` or `IsGrantedAsync`. Protect a Minimal API endpoint with `.RequirePermission(OrderPermissions.Edit)` and an MVC action with the permission name as the policy name: `[Authorize("Orders.Edit")]`.

**Verify:** `dotnet app.dll check` runs the startup validators and exits 1 with `check failed: …` when a prerequisite is missing (`MissingRequiredServiceException`), the EF model lacks the permission entities, the static permission definitions contain a duplicate name, unknown `DependsOn` target, or dependency cycle, or no provider defines a [declared key](core.md#keys-that-nothing-defines). After the deployment runs `seed`, `dotnet app.dll seed verify` prints `Current` for `PermissionDefinitions`.

## Agent Rules

- Inject `IPermissionManager` to read or write grants. Do not write your own permission checks.
- Declare a permission as `public static readonly Permission Edit = new("Orders.Edit");`. The start checks only a key that a static field or property holds with a constant name. A key made anywhere else goes unchecked, and nothing reports it. For a name that exists only at run time, such as one an administrator grants from a list, call `Permission.FromRuntimeName(name)`. See [Permission keys](#permission-keys).
- Check one permission with `GetAsync(key, currentUser)` and read `result.IsGranted`, or call `IsGrantedAsync(currentUser, key)` for a `bool`. An undefined or disabled permission returns not granted. It does not throw.
- Define permissions in an `IPermissionDefinitionProvider` with `context.AddGroup("Orders").AddChild(OrderPermissions.Edit)`. The method is `AddChild`. There is no `AddPermission`.
- Treat `Parent` / `AddChild` as display and structural grouping only, and treat `DependsOn` and `IsSecurityCritical` as advisory metadata for role editors, audits, and tests. `IPermissionManager` evaluates each permission flat and independently: neither `Parent` nor `DependsOn` implies a grant, denies a child, or blocks `SetAndCommitAsync`.
- Declare advisory prerequisites with `AddDependency` or `AddDependencies` and mark high-risk permissions with `WithSecurityCritical()` (or `IsSecurityCritical = true`). Static definitions fail host startup and `dotnet app.dll check` if any `DependsOn` name is undefined or forms a cycle; multi-parent DAGs and diamonds are allowed.
- Do not register a definition provider by hand. The [generated module](core.md#generated-module) of its project registers it. Call `services.AddPermissionDefinitionProvider<T>()` only in a project that has no module.
- Grant with `GrantToUserAndCommitAsync` or `GrantToRoleAndCommitAsync`. Deny explicitly with `RevokeFromUserAndCommitAsync` or `RevokeFromRoleAndCommitAsync`. Remove every record of a user or role with `DeleteAndCommitAsync(providerName, providerKey)`, several subjects in one batch with `DeleteAndCommitAsync(providerName, providerKeys)`, or every composite key sharing a literal prefix (such as `"{workspaceId}:"`) with `DeleteByProviderKeyPrefixAndCommitAsync(providerName, providerKeyPrefix)`.
- Pass `PermissionGrantProviderNames.User` or `PermissionGrantProviderNames.Role` as `providerName`, not a string literal.
- To make a grant, revoke, or delete atomic with your other writes, call it on the unit you hold: `unit.Permissions.GrantToRoleAsync(...)`. An injected `IPermissionManager` write never joins a unit. It commits before it returns. See [Writing grants inside a unit of work](#writing-grants-inside-a-unit-of-work).
- An explicit prohibition from any provider denies, whatever the other providers grant. With no record anywhere, the answer is deny.
- Protect an MVC action with the permission name itself, `[Authorize("Orders.Edit")]`, and a Minimal API endpoint with `.RequirePermission(OrderPermissions.Edit)` from `Headless.Api.MinimalApi`. You need no `AddPolicy` call. There is no `[HasPermission]` attribute. Register a `PermissionsRequirement` policy only for an any-of (OR) set or a named all-of set.
- Pass `[Authorize]` only policy names from code, never from user input. An undefined name throws "policy not found", and permission names match case-sensitively.
- A permission says whether this caller may act. A feature flag says whether the capability is on for the tenant. Gate a feature with `[RequiresFeature]` or `.RequireAuthorization(policy => policy.RequireFeatures(...))` ([Gating HTTP endpoints](features.md#gating-http-endpoints)). Put both on an endpoint that needs both. They combine into one policy, and both fail with 403, or 401 for an anonymous caller.
- A reason passed to `Fail(new AuthorizationFailureReason(...))` reaches the caller in the 403 `detail`. Keep internal detail out of it.
- `SetAndCommitAsync` throws `ConflictException` when the permission is undefined or disabled, when its `Providers` excludes `providerName`, or when no grant provider has that name. Catch it for user-facing validation.
- To clean up after you retire a permission (remove it from your `IPermissionDefinitionProvider`), call `UnsetAndCommitAsync`, `UnsetForUserAndCommitAsync`, or `UnsetForRoleAndCommitAsync` with `Permission.FromRuntimeName("<old name>")`. Unset accepts a name that is no longer defined and removes its stored grant or prohibition; a name with no grant does nothing. It still throws `ConflictException` for an unregistered provider, or for a permission that is defined but disabled or excludes `providerName`. Do not call `SetAndCommitAsync` for the old name: it throws.
- A batch `SetAndCommitAsync(IReadOnlyCollection<Permission>, ...)` is all-or-nothing: one invalid name rejects the whole batch.
- For a role or user edit form that must not overwrite another admin's save, read with `GetVersionedAsync(keys, providerName, providerKey)` and save with `SetVersionedAndCommitAsync(grants, providerName, providerKey, version)`. A stale save throws `VersionMismatchException` (a subclass of `ConflictException`) with `g:permission_version_mismatch` (`PermissionErrors.Codes.PermissionVersionMismatch`, namespace `Headless.Permissions.Resources`). Over HTTP, the Headless API exception handler maps it to 412 `g:precondition_failed` when the endpoint accepted an `If-Match` tag, and to 409 `g:permission_version_mismatch` otherwise. See [Editing grants with optimistic concurrency](#editing-grants-with-optimistic-concurrency).
- Do not call `IDynamicPermissionDefinitionStore.SaveAsync`. The `PermissionDefinitions` seeder saves definitions when the deployment runs `seed`. See [Definition Seeding](#definition-seeding).
- Write grants only through `IPermissionManager`, `unit.Permissions`, or the EF `IPermissionGrantRepository`. Raw SQL, a direct `DbContext` write, or a direct call to the PostgreSQL or SQL Server repository leaves the grant cache stale for up to `GrantCacheExpiration` (5 hours).
- Use the hybrid cache ([`UseHybrid`](caching/hybrid.md#headlesscachinghybrid)) in production. Every authorized request reads the grant cache. See [Grant Store and Caching](#grant-store-and-caching).
- In integration tests that do not test authorization, call `services.AddAlwaysAllowAuthorization()` from `Headless.Permissions.Testing`.
- To give a test role many real grants, call `db.SeedPermissionGrantsAsync(...)` from `Headless.Permissions.Testing`, not raw SQL against the grants table and not one `PermissionGrantRecord` per permission through `SaveChangesAsync`. Never call it in production code, because it skips the audit log and the tenant write guard.
- To catch an endpoint that ships without a permission name, call `EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(factory.Services, options => options.RequirePermissionName = true)` in one test. Mark an endpoint that any signed-in user may call with `[ExemptFromPermissions("<reason>")]` beside its `[Authorize]`. See [Asserting every endpoint declares a permission](#asserting-every-endpoint-declares-a-permission).

## Core Concepts

### Permission keys

A `Permission` names one permission. Declare it once and use the field everywhere:

```csharp
public static class OrderPermissions
{
    public const string EditName = "Orders.Edit"; // [Authorize(OrderPermissions.EditName)]

    public static readonly Permission View = new("Orders.View");
    public static readonly Permission ViewDetail = new("Orders.View.Detail");
    public static readonly Permission Create = new("Orders.Create");
    public static readonly Permission Edit = new(EditName);
    public static readonly Permission Delete = new("Orders.Delete");
}
```

- **Name.** `Name` is what grants are stored under and what a policy name matches. Changing it orphans the stored grants. An empty or white-space name throws `ArgumentException`.
- **Run-time names.** `Permission.FromRuntimeName(name)` makes a key for a name that is only known at run time. Nothing checks such a name before it is used: a check of an undefined one is not granted.
- **Define every declared key.** The host does not start while no provider defines one of them. See [Keys that nothing defines](core.md#keys-that-nothing-defines).
- **Attributes keep names.** `[Authorize]` takes a string because an attribute cannot take a field. Declare the name as a `const string` and build the field from it.

### Permission Definitions and Groups

A permission definition has a unique `Name`, an optional `DisplayName`, `IsEnabled` (a disabled permission is never granted), `Providers` (the grant providers that may read or write it; empty allows all), advisory `DependsOn` prerequisite names, an advisory `IsSecurityCritical` flag (default `false`), and an `ExtraProperties` bag for your own metadata.

Groups and `AddChild` build a tree for display and structural grouping only. A group, created with `context.AddGroup(name, displayName)`, is the top-level container. `group.AddChild(OrderPermissions.View)` adds a root permission, and `permission.AddChild(OrderPermissions.ViewDetail)` nests a child under `Parent`. You cannot construct a group or a definition directly.

`IPermissionManager` evaluates every permission flat and independently. Nesting under `Parent` and declaring `DependsOn` never implicitly grant, deny, or reject a write in `IsGrantedAsync`, `GetAsync`, or `SetAndCommitAsync`. A child granted without its parent or dependencies still resolves granted, and an explicitly `Prohibited` child stays prohibited even when its parent or dependencies are granted.

Use `AddDependency`, `AddDependencies`, and `RemoveDependency` to record advisory workflow prerequisites for role editors and template-closure tests, and use `WithSecurityCritical()` (or `IsSecurityCritical = true`) to badge high-risk, PII, secret-bearing, or owner-equivalent permissions. When static definitions are built (at host startup, on `dotnet app.dll check`, or on first store access), the static definition store throws `InvalidOperationException` if any `DependsOn` target is undefined or if the `DependsOn` graph contains a cycle (self-cycle or multi-hop). Multi-parent DAGs and diamond shapes are valid.

```csharp
public sealed class OrderPermissionProvider : IPermissionDefinitionProvider
{
    public void Define(IPermissionDefinitionContext context)
    {
        var group = context.AddGroup("Orders", displayName: "Order Management");

        var view = group.AddChild(OrderPermissions.View);
        view.AddChild(OrderPermissions.ViewDetail); // display grouping only

        group.AddChild(OrderPermissions.Create).AddDependency(OrderPermissions.View);
        group.AddChild(OrderPermissions.Edit).AddDependency(OrderPermissions.View);
        group
            .AddChild(OrderPermissions.Delete)
            .AddDependencies(OrderPermissions.View, OrderPermissions.Edit)
            .WithSecurityCritical();
    }
}
```

### Grant Providers and Resolution Order

Two built-in grant providers resolve a permission:

1. **Role** (`PermissionGrantProviderNames.Role`) checks the grants of every role the current user holds, in one store read. A name any role prohibits is prohibited. Otherwise a name any role grants is granted. Role order never decides a conflict. A user with no roles gets `Undefined`.
2. **User** (`PermissionGrantProviderNames.User`) checks the grants on the user's id. An anonymous principal gets `Undefined`.

Every registered provider is asked, and order never decides the outcome: a prohibition from any provider denies, and otherwise a grant from any provider grants. A role prohibition therefore denies a user who holds a direct grant. A provider you add with `services.AddPermissionGrantProvider<T>()` joins on the same terms. Order only decides the order of `GrantedPermissionResult.Providers`.

### Custom Grant Providers

Implement `IPermissionGrantProvider` to resolve grants from a source of your own. `IPermissionManager` routes every write, unset, and delete for the provider's name through it.

- **Keep records in the grant store** by deriving from `StorePermissionGrantProvider`. You implement `Name` and the batch `CheckAsync`, and inherit every write and delete.
- **Keep records elsewhere** by implementing `SetAsync`, `UnsetAsync`, both `DeleteAllAsync` overloads, and `DeleteByProviderKeyPrefixAsync` yourself. Return the names you removed, because `PermissionGrantChangedMessage` lists them.
- **Delete a batch as one operation** in `DeleteAllAsync(providerKeys)` and `DeleteByProviderKeyPrefixAsync`. When the call throws, no `PermissionGrantChangedMessage` is sent, so a key you already deleted stays unannounced.
- To support `unit.Permissions`, also implement `IEnlistablePermissionGrantProvider`. `StorePermissionGrantProvider` already does. Without it, a write or delete through the unit throws `NotSupportedException` naming the interface.
- After you stop registering a provider, `DeleteAndCommitAsync` with its name still removes the records it left in the grant store. `UnsetAndCommitAsync` throws `ConflictException` for that name.

**Verify:** in a test, write a grant through your provider, call `IPermissionManager.DeleteAndCommitAsync(providerName, providerKey)`, and assert that your source no longer holds it.

### Grant States

Each provider returns one state per permission:

- **Granted**: a record exists with `IsGranted = true`.
- **Prohibited**: a record exists with `IsGranted = false`. A prohibition from any provider overrides grants from every other provider.
- **Undefined**: no record exists. When every provider returns `Undefined`, the permission is not granted.

`GrantedPermissionResult.IsGranted` is the merged decision. `GrantedPermissionResult.Providers` lists the providers, with their keys, that granted it. An explicit denial empties the list.

### Grant Store and Caching

The grant store caches each grant status in the registered `ICache`, or in the named cache `PermissionManagementOptions.PermissionGrantCacheName` selects, keyed by the current tenant id. A check for tenant A never returns a cached result for tenant B.

- **Writes update the cache.** `IPermissionManager.SetAndCommitAsync` writes the new status into the cache, and `DeleteAndCommitAsync` marks the deleted names undefined. A `unit.Permissions` write updates the cache only after its unit commits, under the tenant that made the write. A rolled-back unit leaves the cache as it was.
- **A failed cache update drops the entry.** When a write through the store, `unit.Permissions`, or the EF `IPermissionGrantRepository` cannot update the cache after its commit, the written entries are removed, under the tenant that made the write, so the next check loads the committed status from storage. It logs the fault as warning `FailedToInvalidateGrantCacheAfterCommit` and never throws, because the write is durable. When the removal fails too, it logs error `FailedToRemoveGrantCacheAfterFailedSync`, and the old status stays cached until `GrantCacheExpiration`. When a delete cannot load permission definitions to check for stale entries, it logs warning `FailedToCheckGrantCacheAfterDelete`, and those entries stay cached until `GrantCacheExpiration` or until the delete is repeated.
- **Concurrent writers.** When a concurrent writer inserts or deletes one of the batch's rows during a grant or revoke, or the write loses a deadlock, the store reads again and retries, up to three attempts. The last writer wins. A `unit.Permissions` write makes one attempt, because a failed statement can end the unit's transaction.
- **Retrying a write or delete.** Repeating a grant, revoke, unset, or delete repairs the cached statuses even when the database already holds the requested state. An unset repairs every name you pass, and `DeleteAsync` every defined permission of the users or roles you pass. The `unit.Permissions` forms do the same after their unit commits. `DeleteByProviderKeyPrefixAsync` repairs only the users or roles whose rows it still finds. After a cache outage during a prefix delete, call `IPermissionGrantStore.RefreshAsync(providerName, providerKey)` for each key that the delete removed; `IPermissionGrantStore.DeleteByProviderKeyPrefixAsync` returns those keys.
- **Races resolve to the last commit.** A check that read the rows before a concurrent write never overwrites the newer status. Two writes to one grant leave the last committed status cached. Each write costs one extra repository read to guarantee this.
- **Bypassing writes go stale.** A direct EF `IPermissionGrantRepository` write updates the cache too. Raw SQL, a direct `DbContext` write, or a direct PostgreSQL or SQL Server repository call does not, and the old status stays cached for `PermissionManagementOptions.GrantCacheExpiration` (default 5 hours).
- **Force a reload.** A long-lived consumer that must see such a write sooner, such as a streaming connection that checks a credential per event, calls `IPermissionGrantStore.RefreshAsync(providerName, providerKey)`. It reloads every grant of that user or role and replaces the cached statuses. When the reload fails or is cancelled, it removes those cached statuses and then throws the fault, so the next check loads from storage. When the removal fails too, it logs error `FailedToRemoveGrantCacheAfterFailedSync`.
- **Batched reads.** `IPermissionGrantStore.IsGrantedAsync(names, providerName, providerKeys)` returns every key's statuses for every name in one cache round trip and at most one repository read, so a check across N roles costs one call.

**Use the hybrid cache in production.** With `UseHybrid`, an in-process tier serves a warm check with no network trip. With a distributed-only cache (`UseRedis`), every read is a round trip on the request path, and nothing memoizes a result within a request. One tenant-scoped request that resolves its tenant through the catalog, checks a permission and a feature, and reads one setting waits on about five sequential round trips before the handler's own I/O: two for the tenant catalog, one for the permission check (one read covers the user and every role), one for the feature check, and one for the setting. A second check of the same name in the same request repeats its trip.

### Reacting to a change

`IPermissionManager` publishes `PermissionGrantChangedMessage` over `IBus` after each successful `SetAndCommitAsync` or `DeleteAndCommitAsync`. Consume it to refresh a grant decision you copied into state of your own, instead of polling. The grant cache does not need it: store writes already update the cache.

Consume it with an [every-instance consumer](messaging/consumers.md#every-instance-bus-delivery), so every process receives every announcement. Delivery is at most once, so also reload when the subscription is established. `AddHeadlessPermissions` declares the message as `headless.permissions.grant-changed` on `MessageLanes.Bus`, contract version `1` (`PermissionTopics.GrantChanged`), so you declare neither a topic nor a contract for it. Only `MessagingOptions.MessageNamePrefix` applies.

```csharp
[BusConsumer("app.reload-role-permissions", EveryInstance = true)]
public sealed class ReloadRolePermissions(MyPolicyCache cache) : IConsume<PermissionGrantChangedMessage>, IOnSubscriptionEstablished
{
    public async ValueTask ConsumeAsync(ConsumeContext<PermissionGrantChangedMessage> context, CancellationToken ct)
    {
        var message = context.Message;

        // Scope matters: another role's grant must not invalidate this role's policy.
        if (
            !string.Equals(message.ProviderName, PermissionGrantProviderNames.Role, StringComparison.Ordinal)
            || !string.Equals(message.ProviderKey, cache.RoleId, StringComparison.Ordinal)
        )
        {
            return;
        }

        if (message.PermissionNames.Any(cache.Tracks))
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

- **Names, not values.** The message carries `PermissionNames`, `ProviderName`, and `ProviderKey`, never grant values. Re-read the grant on receipt. A re-read is idempotent and does not depend on delivery order.
- **Do not filter on `OriginHostName`.** It names the writing host for logs. The writing process holds copies too, so it re-reads like every other instance.
- **After the commit.** An `IPermissionManager` write commits before the message goes out, even inside your own `RunAsync(db, …)`, so a re-read loads the new grant. A `unit.Permissions` write publishes after its unit commits. A rolled-back unit publishes nothing. A crash between the commit and the publish loses the announcement.
- **Messaging is optional.** Without a Bus, writes still work. With a Queue-only default such as Kafka, the host skips `PermissionGrantChangedMessage` and `DynamicPermissionDefinitionsChanged`. It publishes nothing for these changes and creates no queue, even with a named Bus. Explicit Bus-only declarations and Bus consumers on the default transport still require Bus support. The grant manager logs a failed publish and leaves the grant committed. Refresh periodically to recover from missed changes.
- **No ordering with cache invalidation.** With a hybrid cache, a peer can receive `PermissionGrantChangedMessage` before its own `CacheInvalidationMessage` and re-read the old grant from its local tier. When the first re-read shows no change, re-read again a few seconds later, and keep the periodic refresh short. A copied grant decision is only as current as its last re-read.

**Verify:** in a test, grant a permission through `IPermissionManager` and assert that the consumer reloaded.

### Editing grants with optimistic concurrency

An edit form reads what a group of permissions holds for one role or user, lets an admin change it, and saves it back. `GetVersionedAsync` returns each permission's state for that target and the group's version. `SetVersionedAndCommitAsync` saves only while the group still has that version. Otherwise it throws `VersionMismatchException` (a subclass of `ConflictException`) with the error code `g:permission_version_mismatch` and writes nothing. Over HTTP, the version is the `ETag`, and the save takes it in `If-Match` through `.RequireIfMatch()` (or `[RequireIfMatch]` on MVC). When the endpoint's `If-Match` check accepted the tag, the Headless API exception handler answers a stale save with 412 `g:precondition_failed`; without an accepted `If-Match` tag (for example when the version travels in the request body), it answers 409 with `g:permission_version_mismatch`.

Each state is a `bool?`: `true` grants, `false` explicitly prohibits, and `null` means the target holds no record. Saving `null` clears the target's record for that permission.

```csharp
Permission[] orders = [OrderPermissions.View, OrderPermissions.Edit, OrderPermissions.Delete];

app.MapGet("/roles/{role}/permissions/orders", async (string role, IPermissionManager permissions, HttpResponse response, CancellationToken ct) =>
{
    var group = await permissions.GetVersionedAsync(orders, PermissionGrantProviderNames.Role, role, ct);
    response.Headers.ETag = EntityTag.CreateStrong(group.Version).HeaderValue;

    return Results.Ok(group.Grants);
});

app.MapPut("/roles/{role}/permissions/orders", async (string role, Dictionary<string, bool?> body, IIfMatchContext ifMatch, HttpResponse response, IPermissionManager permissions, CancellationToken ct) =>
{
    var version = ifMatch.GetRequiredEntityTag().OpaqueValue;

    // Every name of the group, so an omitted name clears its record instead of failing the version check.
    var grants = orders.ToDictionary(key => key.Name, key => body.GetValueOrDefault(key.Name), StringComparer.Ordinal);
    var savedVersion = await permissions.SetVersionedAndCommitAsync(grants, PermissionGrantProviderNames.Role, role, version, ct);
    response.Headers.ETag = EntityTag.CreateStrong(savedVersion).HeaderValue;

    return Results.NoContent();
})
.RequireIfMatch();
```

**Verify:** in a test, call `GetVersionedAsync`, change one of the permissions with `GrantToRoleAndCommitAsync` or `RevokeFromRoleAndCommitAsync`, then call `SetVersionedAndCommitAsync` with the version you read. It throws `VersionMismatchException` (assignable to `ConflictException`) whose `Error.Code` is `g:permission_version_mismatch`, and `GetVersionedAsync` returns the other write's state. Over HTTP, a stale save on a `.RequireIfMatch()` endpoint answers 412 `g:precondition_failed`; on an endpoint without `RequireIfMatch`, it answers 409 `g:permission_version_mismatch`.

- **The group.** The version covers the names you pass, for one target (`providerName` and `providerKey`) in the current tenant. A save of one form does not change the version of a form over other names. The two saves still run one after the other, because [every write locks its target](#concurrent-writes-to-one-target). A version read in one tenant never authorizes a save in another.
- **Same names on save.** Save exactly the names you read. Another name set has another version, so a save with fewer or more names throws `g:permission_version_mismatch`.
- **Stored representation.** The version covers the current local rows, not write history. An unchanged save changes no stored row of the group and returns the same token. An absent → grant → cleared sequence can reuse its original token.
- **The target's own records.** The states are what the role or user itself holds, not a user's effective result across roles.
- **Read from storage.** `GetVersionedAsync` reads the records from the database, not the grant cache.
- **Atomicity.** The check and the write run in one transaction that first locks the target in its tenant, so every other write to that target waits until this one ends. Of two saves that change the same group from one version, at most one succeeds. The other sees the committed rows and throws `VersionMismatchException`. A deadlock, serialization, or unique-violation failure, including one reported at commit, triggers a fresh storage read and another attempt, up to three attempts. When the third attempt also conflicts, the save throws the same `VersionMismatchException`, so the client re-reads and retries instead of receiving a 500. A lost commit reply never triggers replay. If storage confirms the intended representation, the save returns its version. Otherwise, the original failure propagates.
- **Record identity.** A grant record is never updated in place: a grant that becomes a prohibition is deleted and inserted again. The version hashes the record IDs, so a stored grant that changed and changed back has a new version. Only a permission that ends with no record again can reuse a token.
- **Returned version.** `SetVersionedAndCommitAsync` returns the resulting token computed inside its transaction. Return that token as the PUT response's ETag, rather than issuing a later GET that could observe another writer. A cache-maintenance failure after a confirmed commit does not reject the save. The store removes the affected entries and logs the fault, as [Grant Store and Caching](#grant-store-and-caching) describes.
- **After the commit.** Every write, versioned or not, refreshes the grant cache and announces the change to other hosts even when the caller's cancellation token fires after the commit. A client that disconnects mid-save therefore cannot leave hosts granting a revoked permission.
- **On its own connection.** `IPermissionManager.SetVersionedAndCommitAsync` commits on its own connection. Do not wrap it in your own transaction or `TransactionScope`: it would not join it, and a rollback of yours would not undo it. To commit the save with your own writes, call `unit.Permissions.SetVersionedAsync`.
- **Supported stores.** The EF Core, PostgreSQL, and SQL Server storage support it. A custom `IPermissionGrantProvider` must implement `GetVersionedAsync` and `SetVersionedAsync`, and a custom `IPermissionGrantRepository` must implement `SaveIfVersionAsync` and compute the version with `PermissionGrantVersion.Compute`. The defaults of these three members throw `NotSupportedException`. `IEnlistablePermissionGrantProvider.SetVersionedEnlistedAsync`, `IPermissionGrantStore.SetVersionedEnlistedAsync`, `IPermissionGrantRepository.SaveIfVersionEnlistedAsync`, and `IUnitOfWorkPermissions.SetVersionedAsync` have no default, so each implementation declares them, test doubles included. One that cannot save inside a unit throws `NotSupportedException`.

#### Saving a versioned group with your own writes

`unit.Permissions.SetVersionedAsync` checks the version and saves the group in the unit's transaction, so the grants commit or roll back with your entities, audit rows, and jobs:

```csharp
var savedVersion = await factory.RunAsync(db, async (unit, ct) =>
{
    db.RoleChanges.Add(new RoleChange { Role = role });
    await db.SaveChangesAsync(ct);

    return await unit.Permissions.SetVersionedAsync(grants, PermissionGrantProviderNames.Role, role, version, ct);
}, ct);
```

**Verify:** in a test, read a version, change one of the permissions with `GrantToRoleAndCommitAsync`, then run the block with the version you read. It throws `VersionMismatchException`, and neither your row nor the grants changed.

- **States.** `null` clears the target's record, and `false` stores an explicit prohibition, as for the injected save. The save applies to the current tenant.
- **Version.** Read it with `IPermissionManager.GetVersionedAsync` and pass every name of the group, as for the injected save. Send the returned version as the new `ETag` only after the unit commits.
- **Concurrent writes.** The save locks the target in its tenant until the unit ends, as [every write does](#concurrent-writes-to-one-target). An unchanged save locks it too. Of two saves that change the group from one version, one succeeds and the other throws `VersionMismatchException`. When the first unit rolls back, the waiting save can succeed.
- **Isolation.** It works at the isolation level the unit already has. Above read committed, a write to another name of the same target that commits after your unit's first read can also fail the save, with `VersionMismatchException` or, at the commit of a PostgreSQL `Serializable` unit, with a serialization failure (`40001`) that reaches you unchanged.
- **After a mismatch, let the unit roll back.** Do not catch `VersionMismatchException` inside the block and keep writing: the database may have ended the transaction. The save makes one attempt, and any deadlock, serialization failure, or duplicate key it hits also becomes `VersionMismatchException`. A retrying execution strategy does not replay it. Read the group again.
- **After the commit.** The cache changes and `PermissionGrantChangedMessage` goes out only after the unit commits.

### Concurrent writes to one target

Every write locks its target until its transaction ends: one provider name and provider key in one tenant, or on the host. Two writes to one target run one after the other, also when they touch different permissions. Writes to different targets or tenants do not wait for each other's lock, and reads do not take it.

- **Keep a unit short after its first write.** Other writes to the target wait until the unit commits or rolls back.
- **Use one path per unit.** After `unit.Permissions` wrote a target, do not await `IPermissionManager` for that target inside the same unit. The injected manager uses its own connection, so it waits for your unit while your unit waits for it, until the command times out.
- **No `TransactionScope` with EF Core storage.** Every write on the injected services opens its own transaction, so one inside your `TransactionScope` throws `InvalidOperationException`. To commit a write with your own, use `unit.Permissions`.
- **Lock order.** Two units that write the same targets in opposite orders can deadlock. The database ends one of them. Write the targets in one fixed order. A bulk or prefix delete locks its targets in a fixed order of its own.
- **Lock rows stay.** The lock is a row in the `permission_grant_scopes` table (`PermissionGrantScopes` outside PostgreSQL). It stays after the target's grants are deleted, and it holds the provider key, which can be a user ID. Do not delete lock rows while hosts run. Include the table when you erase a user's data, and delete the row in a maintenance window.
- **First writes on SQL Server.** The first write to a target creates its lock row and also locks the gap beside it. First writes to neighboring targets can wait for it until its transaction ends. Later writes lock only their own row.
- **SQL Server row locks still count.** With `READ_COMMITTED_SNAPSHOT` off, a read can wait for an uncommitted row of the same table. When the table is small enough that SQL Server scans it, that row can belong to another target. Turn `READ_COMMITTED_SNAPSHOT` on so that reads do not wait.
- **Raw SQL takes no lock.** A script that changes grants directly is not serialized with these writes. A versioned save can then miss its change.

**Verify:** in a test, write a target through `unit.Permissions` in an open unit, then start an `IPermissionManager` write to the same target on another connection. It completes only after the unit ends.

### Writing grants inside a unit of work

`unit.Permissions` (namespace `Headless.UnitOfWork`) writes grants inside the unit you hold. It has each manager write under the same name without `AndCommit`, and takes the same `Permission` keys. A null user ID or role name throws `ArgumentNullException`. It offers `SetAsync` (single or batch), `SetVersionedAsync` ([a group with optimistic concurrency](#saving-a-versioned-group-with-your-own-writes)), `UnsetAsync` (single or batch — removes only the named local grant or prohibition records without touching other permissions on that target), `DeleteAsync(providerName, providerKey)`, `DeleteAsync(providerName, providerKeys)`, `DeleteByProviderKeyPrefixAsync(providerName, providerKeyPrefix)`, `GrantToUserAsync`, `RevokeFromUserAsync`, `UnsetForUserAsync`, `GrantToRoleAsync`, `RevokeFromRoleAsync`, and `UnsetForRoleAsync` (each accepts one key or an `IReadOnlyCollection<Permission>` batch). Each call runs on the unit's connection and transaction, so the grant commits or rolls back with your other writes:

```csharp
await factory.RunAsync(db, async (unit, ct) =>
{
    db.Users.Add(new User { Email = email });
    await db.SaveChangesAsync(ct);
    await unit.Permissions.GrantToRoleAsync(OrderPermissions.Edit, "editors", ct);
}, ct);
```

A manager write inside a unit still commits alone, and [HF2010](diagnostics.md#hf2010) warns about it. See [Names of writes that commit alone](unit-of-work.md#names-of-writes-that-commit-alone).

- **Which unit joins.** A unit with a live relational transaction on the database the storage uses: an EF unit (`RunAsync(db, …)`) or a raw-ADO unit (`RunAsync(connection, …)`), on any of the three stores. A unit on another database, a unit with no resource, or a completed unit throws `InvalidOperationException` before any write, and the unit stays usable. `unit.Permissions` also throws `InvalidOperationException` when `AddHeadlessPermissions` was not called.
- **After commit.** The cache entries and `PermissionGrantChangedMessage` follow the commit, under the tenant that made the write. A rolled-back unit does neither.
- **Validation is unchanged.** Definition, provider, and key checks throw `ConflictException` or `ArgumentException` before the unit is touched, as `IPermissionManager.SetAndCommitAsync` does. Like `IPermissionManager.UnsetAndCommitAsync`, an unset accepts a permission name that is no longer defined.
- **Replay.** Inside an owned `RunAsync` block the writes replay with the block. Inside a domain-event handler running in the `HeadlessDbContext` save pipeline, the first write calls `IUnitOfWork.PreventRetry()`, because that replay cannot restore rows written outside the change tracker.
- **EF with a retrying execution strategy.** A context with `EnableRetryOnFailure` joins only from inside `RunAsync(db, …)`. From a raw-ADO unit it throws `InvalidOperationException` naming `RunAsync(db, …)`.
- **Custom extensions.** An enlisted unset or delete goes through the provider registered under the name, as an enlisted grant does. A custom `IPermissionGrantProvider` joins a unit by also implementing `IEnlistablePermissionGrantProvider`, and a custom `IPermissionGrantRepository` by implementing its `*EnlistedAsync` members. Otherwise the write throws `NotSupportedException`. Replacing `IPermissionManager` does not disable `unit.Permissions`, which is registered separately.

**Verify:** in a test, throw inside the `RunAsync` block after the grant and assert that `IsGrantedAsync` still returns `false`.

### Static vs. Dynamic Definition Store

The static store builds and validates the catalog once from every registered `IPermissionDefinitionProvider`. A zero-I/O startup validator runs it during host startup and `dotnet app.dll check`, failing fast on duplicate names, unknown `DependsOn` targets, dependency cycles, or a [declared key that no provider defines](core.md#keys-that-nothing-defines).

The dynamic store reads definitions from the database. It is off by default (`IsDynamicPermissionStoreEnabled = false`). Turn it on only when definitions must change at runtime without a redeploy. It caches definitions in process for `DynamicDefinitionsMemoryCacheExpiration` (default 30 seconds), then checks a distributed stamp that other instances bump.

- With the dynamic store on, the `PermissionDefinitions` [warm-up](utilities.md#warm-up) loads it after the host starts. The `warmup` readiness check reports `Unhealthy` until that load succeeds, and a failed load retries in the background. After the load it logs a warning (`UndefinedPermissionKeys`) for each declared key that neither store defines. With it off, the warm-up does nothing.
- A save that adds or updates definitions publishes `DynamicPermissionDefinitionsChanged` over `IBus`, listing the names. Its wire name is `headless.permissions.definitions-changed`, contract version `1` (`DynamicPermissionDefinitionsChanged.MessageName`). Without messaging or when the default transport has no Bus, the announcement is skipped and other instances still refresh through the stamp on their next read.
- `IPermissionDefinitionManager` merges both stores. A static definition wins over a dynamic one with the same name.

### Definition Seeding

`AddHeadlessPermissions` registers a seeder named `PermissionDefinitions`. When `SaveStaticPermissionsToDatabase` is `true` (the default), it saves the static definitions to the database. The save is idempotent and runs under a distributed lock.

- **Run it on every release.** The host start does not seed. Run `dotnet app.dll seed` (or `deploy`) in the deployment. In development, call `services.AddDeployStepsOnStartup(o => o.Resources = ResourceStartupAction.None)`. `HeadlessTestServer` seeds by default. See [Database Seeders](utilities.md#database-seeders).
- **Retries.** A failed save retries up to 10 times with jittered exponential back-off capped at 30 seconds. Cancellation, `ArgumentException`, and `NotSupportedException` fail at once. The back-off waits real time, even under a `FakeTimeProvider`. A failed seed fails the `seed` verb, or the host start under `AddDeployStepsOnStartup`.
- **Announcement.** When the definition rows commit but `DynamicPermissionDefinitionsChanged` cannot be published, the attempt fails and the next one announces the same names. A broker that stays down fails the seed after its last retry, with the definitions already saved.
- **Cache refresh.** If the definition rows committed before the common cache stamp could be updated, the next seed attempt updates the stamp so warm peers can reload.
- **Extra properties.** `ExtraProperties` are stored as JSON. Keys keep their case, and values read back as `string`, `bool`, `long`, `decimal`, or `JsonElement`. Read them with `GetProperty<T>(name)`. Re-seeding unchanged definitions writes nothing.
- **Deleting definitions.** List removed names in `PermissionManagementProvidersOptions.DeletedPermissions` or `DeletedPermissionGroups` (`services.Configure<PermissionManagementProvidersOptions>(...)`). The next seed removes them.

A host that never seeds still serves its static definitions from memory. But deleted definitions stay in the database, other applications sharing the database keep stale definitions, and `DynamicPermissionDefinitionsChanged` is not published.

**Verify:** `dotnet app.dll seed verify` prints `Current` for `PermissionDefinitions`, and exits 1 when the store is `Stale`.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
|---|---|---|---|
| `Headless.Permissions.Storage.EntityFramework` | You already use EF Core and want the schema in your EF migrations | You want no EF Core dependency | Works on any EF Core database. A start fails when the EF model lacks the permission entities |
| `Headless.Permissions.Storage.PostgreSql` | You use PostgreSQL without EF Core | You run SQL Server or want EF migrations to own the schema | `resources provision` creates the tables. Table names follow PostgreSQL identifier rules |
| `Headless.Permissions.Storage.SqlServer` | You use SQL Server without EF Core | You run PostgreSQL or want EF migrations to own the schema | `resources provision` creates the tables. Table names follow SQL Server identifier rules |

---

## Headless.Permissions.Abstractions

The contracts that application and domain code reference.

### Install

```bash
dotnet add package Headless.Permissions.Abstractions
```

### API and behavior

- `IPermissionManager`: `GetAsync` (one key), `GetAllAsync` (all, or by keys), `SetAndCommitAsync` (grant or prohibit, one key or a batch), `UnsetAndCommitAsync` (remove one key or a batch of local records for a target without deleting its other records), `DeleteAndCommitAsync` (every record of one subject or a batch of subjects), and `DeleteByProviderKeyPrefixAndCommitAsync` (every record whose provider key starts with a literal prefix, escaping SQL `LIKE` wildcards). `GetAsync` and `GetAllAsync` take an optional `providerName` that limits resolution to one provider.
- `PermissionManagerExtensions`: `IsGrantedAsync` (one key returns `bool`, several return `MultiplePermissionGrantResult`), `GrantToUserAndCommitAsync`, `RevokeFromUserAndCommitAsync`, `GrantToRoleAndCommitAsync`, `RevokeFromRoleAndCommitAsync`, `UnsetForUserAndCommitAsync`, and `UnsetForRoleAndCommitAsync` (each accepts one key or an `IReadOnlyCollection<Permission>` batch). A null user ID or role name throws `ArgumentNullException`. When a flag decides between a grant and a prohibition, call `SetAndCommitAsync` with `isGranted`.
- `unit.Permissions`: the unit-bound writer. See [Writing grants inside a unit of work](#writing-grants-inside-a-unit-of-work).
- `IPermissionDefinitionProvider` and `IPermissionDefinitionContext`: `AddGroup(name, displayName)`, `GetGroup`, `GetGroupOrDefault`, `RemoveGroup`, and `GetPermissionOrDefault`. Create groups only through `AddGroup`.
- `PermissionGroupDefinition` and `PermissionDefinition`: both have `AddChild`. A definition also has `RemoveChild(name)`, `Providers`, `DependsOn` (`AddDependency`, `AddDependencies`, `RemoveDependency`), and `IsSecurityCritical` (`WithSecurityCritical`).
- `IPermissionDefinitionManager`: `FindAsync`, `GetPermissionsAsync`, and `GetGroupsAsync`.
- `PermissionRequirement(key)` and `PermissionsRequirement(keys, requiresAll)`: the ASP.NET Core authorization requirements. See [ASP.NET Core Authorization Integration](#aspnet-core-authorization-integration).
- `GrantedPermissionResult`: `Name`, `IsGranted`, and `Providers` (each a `GrantPermissionProvider` with `Name` and the `Keys`, user id or role names, that granted it).
- `MultiplePermissionGrantResult`: `Grants` (name to granted), an indexer by name, `AllGranted`, and `AllProhibited`.
- `PermissionGrantChangedMessage`: the change announcement. See [Reacting to a change](#reacting-to-a-change).
- `PermissionGrantProviderNames`: the constants `User` and `Role`.

### Setup and use

```csharp
public sealed class OrderService(IPermissionManager permissions, ICurrentUser currentUser)
{
    public async Task<Result> DeleteOrderAsync(Guid orderId, CancellationToken ct)
    {
        var result = await permissions.GetAsync(OrderPermissions.Delete, currentUser, cancellationToken: ct);

        if (!result.IsGranted)
            return Error.Forbidden("Orders.Delete is not granted."); // maps to 403

        // Delete order...
        return Result.Success;
    }
}

// Boolean shorthand
var canDelete = await permissions.IsGrantedAsync(currentUser, OrderPermissions.Delete, ct);

// Batch check
var grantMap = await permissions.IsGrantedAsync(
    currentUser,
    [OrderPermissions.View, OrderPermissions.Edit, OrderPermissions.Delete],
    ct
);
if (grantMap.AllGranted) { /* all allowed */ }
```

Define permissions as shown in [Permission Definitions and Groups](#permission-definitions-and-groups).

**Verify:** no startup signal of its own. The runtime registration in [Headless.Permissions](#headlesspermissions) carries the checks.

---

## Headless.Permissions

The runtime: grant resolution, the grant cache, the definitions seeder, and the ASP.NET Core authorization integration.

### Install

```bash
dotnet add package Headless.Permissions
```

### Setup and use

Register `TimeProvider`, `IGuidGenerator`, a caching provider (`AddHeadlessCaching` with `UseInMemory`, `UseRedis`, or `UseHybrid`), and an `IDistributedLock`. Then call `AddHeadlessPermissions` with one storage provider:

```csharp
var builder = WebApplication.CreateBuilder(args);

// 1. Add the project's module, which registers its definition providers
// The project declares it once, in namespace MyApp: public sealed partial class AppModule : IModule;
builder.Services.AddModule<MyApp.AppModule>(); // using Headless.Hosting;

// 2. Register management core + storage
builder.Services.AddHeadlessPermissions(setup => setup.UseEntityFramework<AppDbContext>());
```

- A host without a caching provider fails at start with `MissingRequiredServiceException`, not on the first check. Registration order does not matter.
- Calling `AddHeadlessPermissions` twice is safe: the runtime registers once. A second storage provider throws at host start.

**Verify:** `dotnet app.dll check` exits 0. A missing prerequisite makes it exit 1 with `check failed: …` naming the service.

#### ASP.NET Core Authorization Integration

`AddHeadlessPermissions` checks a permission on an MVC action and on a Minimal API endpoint, and you add no policy:

```csharp
// Controllers: the permission name is the policy name
[Authorize(OrderPermissions.EditName)]
public IActionResult Edit(int id) => Ok();

// Minimal APIs, from Headless.Api.MinimalApi
app.MapPut("/orders/{id}", (int id) => Results.Ok()).RequirePermission(OrderPermissions.Edit);
```

MVC has no typed counterpart, because an attribute argument must be a constant and a `Permission` is an object. `[Authorize]` and `.RequireAuthorization("Orders.Edit")` find the permission by name through a policy provider. `.RequirePermission(key)` puts the requirement on the endpoint itself, so it differs in three ways:

- **An undefined permission** refuses the caller with 403 (401 for an anonymous one). A policy name that resolves to nothing throws "policy not found", which is a 500.
- **`PolicyNamePrefix`** and `DisablePermissionNamePolicies()` do not affect it.
- **The default policy** applies too: the endpoint gets the app's default policy, which requires a signed-in user unless you changed it, and then the permission. An endpoint that names a policy, with `[Authorize("Staff")]` or `.RequireAuthorization("Staff")`, gets that policy and the permission, and not the default policy, so put a requirement every endpoint needs, such as a `TenantRequirement`, in both.

Stacked attributes, chained `RequirePermission(...)` calls, and several names in one `RequireAuthorization(...)` call are AND. For an any-of (OR) set, or an all-of set under one name, register a `PermissionsRequirement` policy:

```csharp
// Multi-permission policy (AND); requiresAll: false gives OR
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(
        "CanManageOrders",
        policy =>
            policy.Requirements.Add(new PermissionsRequirement([OrderPermissions.Create, OrderPermissions.Edit], requiresAll: true))
    );
});
```

Or check in code:

```csharp
var isGranted = await permissionManager.IsGrantedAsync(currentUser, OrderPermissions.Edit);
```

To make permission policies explicit, set a prefix. Only prefixed names then resolve, and the prefix is stripped before the lookup (`[Authorize("permission:Orders.Edit")]`):

```csharp
builder.Services.AddHeadlessPermissions(setup =>
{
    setup.ConfigureOptions(options => options.PolicyNamePrefix = "permission:");
    setup.UseEntityFramework<AppDbContext>();
});
```

To keep your own `IAuthorizationPolicyProvider` and turn off permission-name policies:

```csharp
builder.Services.AddHeadlessPermissions(setup =>
{
    setup.DisablePermissionNamePolicies();
    setup.UseEntityFramework<AppDbContext>();
});
```

How permission-name policies behave:

- **A registered policy wins.** A policy added with `AddPolicy` is looked up first, and ASP.NET Core matches it ignoring case, so a policy `orders.edit` shadows the permission `Orders.Edit`. Otherwise the name is looked up as a permission, ordinal and case-sensitive. A defined permission, enabled or disabled, resolves to a policy holding one `PermissionRequirement`. A disabled permission's policy denies everyone. Any other name throws ASP.NET Core's "policy not found" `InvalidOperationException`.
- **No default policy is merged.** A permission policy holds only the permission requirement. `RequireTenant()` and default authentication schemes on `DefaultPolicy` do not apply to `[Authorize("Orders.Edit")]`.
- **Failures.** A permission that is not granted stays unsatisfied, so ASP.NET Core returns 403, or 401 for an anonymous caller. Every permission requirement in one policy is read in one `GetAllAsync` call.
- **Your own policy provider.** `AddHeadlessPermissions` replaces ASP.NET Core's default provider whatever the call order. A provider you register before `AddHeadlessPermissions` stays, and permission names then do not resolve. To keep both, create `PermissionPolicyProvider` with `ActivatorUtilities.CreateInstance<PermissionPolicyProvider>(serviceProvider)` and call it on your provider's misses. A provider registered afterwards with `AddSingleton` replaces the permission provider. One registered with `TryAdd*` is ignored.
- **Caching.** A resolved name keeps its policy for the life of the process. A miss is not cached, so a permission added through the dynamic store resolves after `DynamicDefinitionsMemoryCacheExpiration` without a restart. A permission deleted after first use keeps its policy, which denies everyone.
- **Store outages.** A definition-store failure while resolving a policy surfaces as that exception, not as "policy not found". With the dynamic store on, a first lookup during an outage can wait up to `CrossApplicationsCommonLockAcquireTimeout`.
- **Workers.** `AddHeadlessPermissions` calls `AddAuthorizationCore()`, so `IAuthorizationService` resolves in a host that never called `AddAuthorization()`. Your own authorization registrations win.

`IAuthorizationPolicyCatalog` lists names:

- `GetRegisteredPolicyNamesAsync()`: the policies added to `AuthorizationOptions`. Policies a custom provider creates on demand are not listed. It reads a private ASP.NET Core field, so an ASP.NET Core release that renames it makes the call throw `MissingMethodException`.
- `GetPermissionNamesAsync()`: the defined permission names.
- `GetPolicyNamesAsync()`: every name that resolves to a policy, with any `PolicyNamePrefix` applied. Every name it returns is safe to pass to `IAuthorizationService`. Under `DisablePermissionNamePolicies()` or your own provider, it returns the registered policies only.

**Verify:** in an integration test, call the endpoint anonymously and assert 401, as a user without the grant and assert 403, then grant the permission and assert success.

#### Client Config for SPAs

A front end usually needs, at login and on refresh, the permissions and policies the user holds and the client-visible features and settings. Headless ships one reader per domain and no endpoint. Compose their results into your own response, such as a user-config endpoint or the login and refresh responses.

```csharp
public sealed class UserConfigFactory(
    IGrantedPoliciesReader grantedPolicies,
    IClientVisibleFeaturesReader features,
    IClientVisibleSettingsReader settings
)
{
    // The named policies the client is allowed to see; every defined permission is always included.
    private static readonly string[] _ExposedPolicies = ["Administrator", "Charity"];

    public async Task<UserConfig> BuildAsync(ClaimsPrincipal principal, string? tenantId, CancellationToken ct)
    {
        var context = new PrincipalContext(principal, tenantId);

        return new UserConfig
        {
            GrantedPolicies = await grantedPolicies.GetAsync(context, _ExposedPolicies, ct),
            Features = await features.GetAsync(context, ct),
            Settings = await settings.GetAsync(context, ct),
        };
    }
}
```

- **Pass the principal you return.** Each reader resolves for the `PrincipalContext` principal and tenant, not the ambient ones, and restores the ambient ones afterwards. At login the new principal is not ambient yet, so do not build the config from `ICurrentUser`. Pass `TenantId: null` for the host.
- **The set holds only granted names.** `IGrantedPoliciesReader.GetAsync` returns every granted permission name plus every listed policy the principal satisfies. A name that is not granted is absent. Project it to the shape the front end expects, such as `{ name: true }`.
- **Cost.** Every defined permission is read in one `GetAllAsync` call, and a listed name that resolves as a permission policy is decided from that read. Each other listed policy costs one `IAuthorizationService` evaluation. A registered policy that shadows a permission name is evaluated as a policy. If it fails, the name is absent even when the permission is granted.
- **Unknown names throw.** A listed name that is neither a registered policy nor a defined permission throws ASP.NET Core's "No policy found" `InvalidOperationException`. To expose every resolvable name, pass `await catalog.GetPolicyNamesAsync()` from `IAuthorizationPolicyCatalog`.

**Verify:** in a test, build the config for a principal holding one role grant and assert that the set contains that permission and omits an ungranted one.

#### Seeding Permissions at Startup

```csharp
// In a data seeder or IHostedService:
await seedHelper.GrantAllPermissionsToRoleAsync("admin", cancellationToken: ct);
```

`IGrantPermissionsSeedHelper.GrantAllPermissionsToRoleAsync` grants a role every permission that allows the `Role` provider. It leaves permissions that already have a grant or explicit denial record untouched, so a stored denial stays a denial and repeated runs are idempotent. A run also refreshes the role's cached grant statuses. When `tenantId` is `null`, it runs under the ambient tenant; a caller inside a tenant scope that wants to seed the host role calls it inside `currentTenant.Change(null)`. A blank `roleName` or `tenantId` throws `ArgumentException`. Concurrent writes to the same role are retried up to three attempts before throwing `DBConcurrencyException`.

**Verify:** after the seeder runs, `IsGrantedAsync` for a user in the role returns `true`.

### Configuration

#### PermissionManagementOptions

Configure with `setup.ConfigureOptions(...)` (also an `(options, IServiceProvider)` overload) or `services.Configure<PermissionManagementOptions>(...)`:

| Option | Default | Effect |
| --- | --- | --- |
| `GrantCacheExpiration` | 5 hours | How long a cached grant status lives. Bounds staleness after a write that bypasses the store |
| `PermissionGrantCacheName` | `null` | Named cache instance or role key that holds grant statuses. `null` or empty uses the default `ICache`, which stays required either way |
| `IsDynamicPermissionStoreEnabled` | `false` | Turns on the database-backed definition store |
| `DynamicDefinitionsMemoryCacheExpiration` | 30 seconds | How long dynamic definitions stay in process before the distributed stamp is re-checked. `TimeSpan.Zero` re-checks the stamp on every read; a negative value is refused at startup |
| `SaveStaticPermissionsToDatabase` | `true` | Whether the `PermissionDefinitions` seeder saves static definitions |
| `PolicyNamePrefix` | `null` | Only names with this prefix (ordinal) resolve as permissions. `null` resolves any defined name. Empty or white space fails validation |
| `CrossApplicationsCommonLockKey` | `permissions:common_update_lock` | Distributed-lock key for definition saves across applications |
| `CrossApplicationsCommonLockExpiration` | 10 minutes | How long that lock is held |
| `CrossApplicationsCommonLockAcquireTimeout` | 5 minutes | Longest wait for that lock |
| `ApplicationSaveLockExpiration` | 10 minutes | How long the per-application save lock is held |
| `ApplicationSaveLockAcquireTimeout` | 5 minutes | Longest wait for the per-application save lock |
| `PermissionsHashCacheExpiration` | 30 days | How long the hash of saved definitions is cached |
| `CommonPermissionsUpdatedStampCacheKey` | `permissions:updated_local_stamp` | Distributed-cache key of the cross-application update stamp |
| `CommonPermissionsUpdatedStampCacheExpiration` | 30 days | How long that stamp lives |

```csharp
builder.Services.AddHeadlessPermissions(setup =>
{
    setup.ConfigureOptions(options =>
    {
        options.IsDynamicPermissionStoreEnabled = true;
        options.PolicyNamePrefix = "permission:";

        // Keep grant statuses in a named cache; null/empty uses the default ICache
        options.PermissionGrantCacheName = null;
    });
    setup.UseEntityFramework<AppDbContext>();
});
```

#### PermissionsStorageOptions

Configure schema and table names with `setup.ConfigureStorage()` (binding `Headless:Permissions:Storage`), `setup.ConfigureStorage(...)`, or its `IConfiguration` overload. Bind `PermissionManagementOptions` from `Headless:Permissions` with `setup.ConfigureOptions()` or `setup.ConfigureOptions(IConfiguration)`:

```csharp
builder.Services.AddHeadlessPermissions(setup =>
{
    setup.ConfigureStorage(o =>
    {
        o.Schema = "headless"; // default, shared by every Headless feature
        o.PermissionGrantsTableName = null; // default: permission_grants on PostgreSQL, PermissionGrants elsewhere
        o.PermissionGrantScopesTableName = null; // default: permission_grant_scopes / PermissionGrantScopes
        o.PermissionDefinitionsTableName = null; // default: permission_definitions / PermissionDefinitions
        o.PermissionGroupDefinitionsTableName = null; // default: permission_group_definitions / PermissionGroupDefinitions
    });
    setup.UseEntityFramework<AppDbContext>();
});
```

- **Naming.** On PostgreSQL, tables, columns, keys, and indexes are snake_case (`permission_grants`, `provider_key`, `pk_permission_grants`). On SQL Server and other databases they are PascalCase (`PermissionGrants`, `ProviderKey`, `PK_PermissionGrants`). The EF mapping and the raw providers produce the same names on the same database.
- **Custom table names.** A name you set is used as written, and its key and index names derive from it (`pk_MyGrants`). PostgreSQL truncates identifiers past 63 bytes, so every provider refuses a table name longer than 18 characters for grants, 49 for definitions, 55 for groups, or 60 for scopes. Set custom names at the first install. Changing a name later makes `resources provision` run every schema step again, which creates new empty tables for the names you changed and, on SQL Server, rebuilds indexes, so do it in a maintenance window.
- **Tenancy.** Each grant row carries a `TenantId` column (null for host grants). A grant is unique per tenant on `(TenantId, Name, ProviderName, ProviderKey)`, and host grants are unique on `(Name, ProviderName, ProviderKey)`, on every provider.

##### Column lengths

Every string column's maximum length is an option on `PermissionsStorageOptions`:

| Option | Column | Default |
| --- | --- | --- |
| `PermissionGrantsNameMaxLength` | grants `Name` | 128 |
| `PermissionGrantsProviderNameMaxLength` | grants and scopes `ProviderName` | 64 |
| `PermissionGrantsProviderKeyMaxLength` | grants and scopes `ProviderKey` | 64 |
| `PermissionGrantsTenantIdMaxLength` | grants and scopes `TenantId` | 41 |
| `PermissionDefinitionsNameMaxLength` | definitions `Name` and `ParentName` | 128 |
| `PermissionDefinitionsDisplayNameMaxLength` | definitions `DisplayName` | 256 |
| `PermissionDefinitionsProvidersMaxLength` | definitions `Providers` | 128 |
| `PermissionGroupDefinitionsNameMaxLength` | group definitions `Name` and definitions `GroupName` | 128 |
| `PermissionGroupDefinitionsDisplayNameMaxLength` | group definitions `DisplayName` | 256 |

```csharp
setup.ConfigureStorage(o => o.PermissionGrantsProviderKeyMaxLength = 128);
```

- Each value must be between 1 and 4000. The registration refuses any other value when the options are first read.
- One option sets the EF Core model, the raw providers' `CREATE TABLE`, and their query parameter sizes. Set it before the tables are created.
- A provider key, provider name, or tenant id that does not fit throws `ArgumentException` before the write, and the message names the option to raise. The check runs on every database, so EF Core on SQLite refuses the key too, although SQLite would store it. SQL Server counts an emoji as two characters, so its database, not this check, refuses a key that is too long only by that count. Reading or deleting such a key finds nothing and does not throw.
- A definition whose name or display name exceeds its length throws `ArgumentOutOfRangeException` when the seeder saves it.
- The grants unique indexes cover `TenantId`, `Name`, `ProviderName`, and `ProviderKey`; the definitions table indexes `Name` and `GroupName`, and the group definitions table `Name`. SQL Server limits a nonclustered index key to 1,700 bytes (850 `nvarchar` characters), so the four grants lengths together, and each indexed name length, must total at most 850. The registration refuses a wider configuration when the options are first read, on every provider, so one configuration stays valid on each database.

**Changing a length after the tables exist needs a migration in your application.** The option does not alter an existing column. Change the option and the column in the same release:

- **EF Core storage:** change the option, then add a migration (`dotnet ef migrations add WidenPermissionGrantProviderKeyColumn`). It contains the `AlterColumn`.
- **Raw PostgreSQL or SQL Server storage:** run the `ALTER` with the tool that owns your schema, then deploy the option. `resources provision` does not widen a column.

  ```sql
  -- PostgreSQL: widening a varchar changes metadata only and keeps its indexes
  ALTER TABLE headless.permission_grants ALTER COLUMN provider_key TYPE character varying(128);
  ALTER TABLE headless.permission_grant_scopes ALTER COLUMN provider_key TYPE character varying(128);

  -- SQL Server: restate the collation and the nullability, or the column takes the database and session defaults
  ALTER TABLE [headless].[PermissionGrants] ALTER COLUMN [ProviderKey] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL;
  ALTER TABLE [headless].[PermissionGrantScopes] DROP CONSTRAINT [PK_PermissionGrantScopes];
  ALTER TABLE [headless].[PermissionGrantScopes] ALTER COLUMN [ProviderKey] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL;
  ALTER TABLE [headless].[PermissionGrantScopes] ADD CONSTRAINT [PK_PermissionGrantScopes] PRIMARY KEY NONCLUSTERED ([TenantId], [ProviderName], [ProviderKey]);
  ```

The lock table repeats `TenantId`, `ProviderName`, and `ProviderKey`. Widen both tables together: a write whose value does not fit the lock table fails. Stop the hosts while the SQL Server lock table has no primary key. Widen the columns before, or together with, the code that writes longer values. Narrowing a column that holds longer values fails on both databases, so shorten the data first.

### Design and runtime behavior

- **Keys must survive every database unchanged.** Every grant-store entry point throws `ArgumentException` before touching storage when a permission name, provider name, or provider key starts or ends with white space, contains a NUL character, or contains an unpaired UTF-16 surrogate. Grant and revoke writes check the ambient `ICurrentTenant.Id` the same way. SQL Server ignores trailing spaces when it compares keys, so `"acme "` would overwrite the `"acme"` row there. Normalize keys at your own boundary. The store refuses rather than trims. `IPermissionManager.DeleteAndCommitAsync` and `IGrantPermissionsSeedHelper` apply the same rule.
- **Writes use the current tenant.** A grant or revoke writes, reads, and caches under `ICurrentTenant.Id`. To write another tenant's grant, wrap the call in `currentTenant.Change(tenantId)`.
- **A revoke replaces the row.** A grant-to-deny flip deletes the record and inserts a new one in one transaction, so a failure never leaves the permission undefined. `UpdatedAt` on a grant record is therefore normally null.
- **Tenancy fallback.** `AddHeadlessPermissions` registers an `AsyncLocal`-backed `ICurrentTenant` fallback. Any real tenancy registration replaces it.
- **Lifetimes.** `IPermissionManager`, the grant store, the definition stores, and the authorization handler are singletons. `IGrantPermissionsSeedHelper`, `IAuthorizationPolicyCatalog`, and `IGrantedPoliciesReader` are transient.
- **Startup does no writes.** The host start does not seed and does not create tables. Raw providers create tables only through `resources provision`. A start only verifies them.

---

## Headless.Permissions.Storage.EntityFramework

Entity Framework Core storage for grants and definitions.

### Install

```bash
dotnet add package Headless.Permissions.Storage.EntityFramework
```

### Setup and use

Register a singleton `IDbContextFactory<TContext>`, map the entities in `OnModelCreating`, then call `UseEntityFramework<TContext>()`:

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        // Resolves PermissionsStorageOptions from the context's service provider —
        // no need to inject IOptions<PermissionsStorageOptions> into the constructor.
        modelBuilder.ConfigureHeadlessPermissions(this);
    }
}

builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseNpgsql(connectionString)
);

// AddHeadlessPermissions registers the management core automatically.
builder.Services.AddHeadlessPermissions(setup =>
{
    setup.ConfigureStorage(storage => storage.Schema = "app_permissions");
    setup.UseEntityFramework<AppDbContext>();
});
```

Create the tables with an EF migration. The provider writes no DDL. The model includes the [scope lock table](#concurrent-writes-to-one-target), so an existing database needs a migration that creates it.

If your context derives from `HeadlessDbContext`, call `builder.Services.AddHeadlessDbContextServices().AddDomainEvents();` unless you already registered a dispatcher. Grants and definitions are aggregate roots. The default save pipeline needs a dispatcher to check for lifecycle handlers. Without one, a host that defines permissions does not start, because saving their definitions in the `seed` step would throw. A host that defines none, or sets `PermissionManagementOptions.SaveStaticPermissionsToDatabase` to `false`, may only read, so it starts, and its first write throws instead. A plain EF `DbContext` needs no dispatcher.

**Verify:** run `dotnet app.dll check`, then grant a permission and read it back. A model without the entities fails the check with `InvalidOperationException` naming the missing entity and `modelBuilder.ConfigureHeadlessPermissions(this)`. A scoped or transient factory fails with `InvalidServiceLifetimeException`. A `HeadlessDbContext` without a dispatcher fails it with a message that names `.AddDomainEvents()`.

### API and behavior

- `setup.UseEntityFramework<TContext>()` registers the EF storage provider.
- `modelBuilder.ConfigureHeadlessPermissions(DbContext context)` maps the entities. It reads `PermissionsStorageOptions` from the context's service provider and picks snake_case on Npgsql, PascalCase on every other provider.
- `modelBuilder.ConfigureHeadlessPermissions(PermissionsStorageOptions options, StorageNamingStyle style)` maps them from options you hold. Pass `HeadlessStorageNaming.ForProvider(Database.ProviderName)` (namespace `Headless.Hosting`) so the style matches the database.
- On SQL Server, `ConfigureHeadlessPermissions(this)` sets `Latin1_General_100_BIN2` on `PermissionGrantRecord.TenantId`, `Name`, `ProviderName`, and `ProviderKey`; `PermissionGrantScope.TenantId`, `ProviderName`, and `ProviderKey`; `PermissionDefinitionRecord.GroupName`, `Name`, and `ParentName`; and `PermissionGroupDefinitionRecord.Name`, so values that differ in case or accent stay distinct: a grant to `admin` never applies to `Admin`, and `Orders.Edit` stays distinct from `orders.edit`. If you pass `PermissionsStorageOptions` directly or map the entities yourself, set those column collations with `UseCollation("Latin1_General_100_BIN2")`. Startup does not check the three lock-row columns. Without the collation on them, writes to keys that differ only in case wait for each other.
- Startup throws `InvalidOperationException` if the SQL Server model gives any of those grant, definition, or group columns a different or unspecified collation. The validator also accepts a model default of `Latin1_General_100_BIN2` when the columns inherit it. The check reads EF metadata, so apply the migration to bring the database into line with the model.
- For an existing EF-managed SQL Server database, generate and apply a collation migration for those columns. In both migration directions, drop the index filtered by `TenantId IS NULL` before altering `TenantId`. Recreate the index afterward. EF Core only rebuilds indexes that list the altered column as a key or included column, and that index lists `Name`, `ProviderName`, and `ProviderKey` but not `TenantId`.

### Design and runtime behavior

- **Factory.** Register the factory with `AddDbContextFactory<TContext>()` or `AddPooledDbContextFactory<TContext>()` for a plain `DbContext`, or `AddHeadlessDbContext<TContext>()` or `AddHeadlessDbContextPool<TContext>()` for a `HeadlessDbContext`. All four register a singleton factory. Startup refuses a scoped or transient one with `InvalidServiceLifetimeException`.
- **No permissions `DbContext`.** The package ships no context of its own and adds no `DbSet` to yours.
- **Own context per write.** Reads use `AsNoTracking()`. Writes commit through a fresh context, so they never join your outer transaction. Use `unit.Permissions` to join one.
- **`EnableRetryOnFailure`.** The store retries a transient fault as your context's strategy says, except a command that ran past its timeout: that exception reaches you after one attempt, although Npgsql calls it transient. Raise the command timeout if a permission read or write needs longer. Your own queries on the same context keep EF Core's behavior.
- **SQLite.** Run `PRAGMA journal_mode=WAL;` once on the database file. Without it, every write, including the definitions `seed` saves, waits for the reads in progress on the file. See [SQLite in the kit](sql.md#sqlite-in-the-kit).
- **Audit timestamps.** `HeadlessDbContext` stamps `CreatedAt` in its audit save-processor; a plain `DbContext` stamps it from `TimeProvider` on inserts.
- **Tenant isolation without a query filter.** Every read and delete filters on `ICurrentTenant.Id` (a null tenant matches only host rows), so a plain `DbContext` keeps one tenant's `admin` role apart from another's.
- **Tenant write guard.** A host grant saves under a `HeadlessDbContext` with `GuardTenantWrites()` when there is no ambient tenant and every record has a null `TenantId`. A write that names a tenant stays guarded.
- **Enlisted writes.** A `unit.Permissions` call borrows the unit's connection and transaction for that call only. A context whose options own their connection (`contextOwnsConnection: true`) is refused.
- **Identifiers.** Table names are checked against SQL Server identifier rules, which also satisfy the other databases, plus the PostgreSQL length limits in [PermissionsStorageOptions](#permissionsstorageoptions).

---

## Headless.Permissions.Storage.PostgreSql

PostgreSQL storage for grants and definitions, without EF Core.

### Install

```bash
dotnet add package Headless.Permissions.Storage.PostgreSql
```

### Setup and use

Register the prerequisites (`TimeProvider`, `ICache`, `IDistributedLock`, and `IGuidGenerator`). Then reuse the shared connection or give the feature its own:

```csharp
builder.Services.AddPostgreSqlSql(connectionString);
builder.Services.AddHeadlessPermissions(setup => setup.UsePostgreSql());

// Or give this feature its own connection and schema:
builder.Services.AddHeadlessPermissions(setup =>
{
    setup.ConfigureStorage(storage => storage.Schema = "app_permissions");
    setup.UsePostgreSql(connectionString);
});

// Or with full option control:
builder.Services.AddHeadlessPermissions(setup =>
{
    setup.UsePostgreSql(options =>
    {
        options.ConnectionString = connectionString;
        options.CommandTimeout = TimeSpan.FromSeconds(60);
    });
});
```

`UsePostgreSql` takes a connection string, an `IConfiguration` section, an `Action<PostgreSqlPermissionsOptions>`, an `Action<PostgreSqlPermissionsOptions, IServiceProvider>`, or nothing. With no argument it binds `Headless:Permissions:Storage:PostgreSql` when present and falls back to the connection from `AddPostgreSqlSql` ([shared connection and schema](sql.md#shared-connection-and-schema-for-storage-features)).

Run `dotnet app.dll resources provision` (or `deploy`) on every release. It applies steps `Permissions/1` (tables), `Permissions/2` (indexes), `Permissions/3` (tenant-led grant index), `Permissions/4` (advisory metadata columns on definitions), and `Permissions/5` (scope lock table) through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts). A host start only verifies them and fails, naming `resources provision`, when a step is missing.

**Verify:** `dotnet app.dll resources verify` reports `Ok` for the schema resource ([Resource provisioning](utilities.md#resource-provisioning)).

### Configuration

`PostgreSqlPermissionsOptions`:

| Option | Default | Description |
|---|---|---|
| `ConnectionString` | `""` | Npgsql connection string. Required unless `DataSource` is set. |
| `DataSource` | `null` | Caller-owned `NpgsqlDataSource` (not disposed by Headless). Takes precedence over `ConnectionString`; inherited by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source. |
| `CommandTimeout` | 30 seconds | Timeout for each command, rounded up to whole seconds. |

Configure schema and table names through `PermissionsStorageOptions` with `setup.ConfigureStorage(...)`. Table names are checked against PostgreSQL identifier rules.

---

## Headless.Permissions.Storage.SqlServer

SQL Server storage for grants and definitions, without EF Core.

### Install

```bash
dotnet add package Headless.Permissions.Storage.SqlServer
```

### Setup and use

Register the prerequisites (`TimeProvider`, `ICache`, `IDistributedLock`, and `IGuidGenerator`). Then reuse the shared connection or give the feature its own:

```csharp
builder.Services.AddSqlServerSql(connectionString);
builder.Services.AddHeadlessPermissions(setup => setup.UseSqlServer());

// Or give this feature its own connection and schema:
builder.Services.AddHeadlessPermissions(setup =>
{
    setup.ConfigureStorage(storage => storage.Schema = "app_permissions");
    setup.UseSqlServer(connectionString);
});

// Or with full option control:
builder.Services.AddHeadlessPermissions(setup =>
{
    setup.UseSqlServer(options =>
    {
        options.ConnectionString = connectionString;
        options.CommandTimeout = TimeSpan.FromSeconds(60);
    });
});
```

`UseSqlServer` takes a connection string, an `IConfiguration` section, an `Action<SqlServerPermissionsOptions>`, an `Action<SqlServerPermissionsOptions, IServiceProvider>`, or nothing. With no argument it binds `Headless:Permissions:Storage:SqlServer` when present and falls back to the connection from `AddSqlServerSql` ([shared connection and schema](sql.md#shared-connection-and-schema-for-storage-features)).

Run `dotnet app.dll resources provision` (or `deploy`) on every release. It applies steps `Permissions/1` (tables and indexes), `Permissions/2` (ordinal tenant collation), `Permissions/3` (tenant-led grant index), `Permissions/4` (advisory metadata columns on definitions), `Permissions/5` (ordinal provider key collation, which rebuilds the grant indexes), `Permissions/6` (scope lock table), and `Permissions/7` (ordinal collation for permission, group, parent, and provider names, rebuilding the affected indexes and scope key) through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts). A host start only verifies them and fails, naming `resources provision`, when a step is missing.

**Verify:** `dotnet app.dll resources verify` reports `Ok` for the schema resource ([Resource provisioning](utilities.md#resource-provisioning)).

### Configuration

`SqlServerPermissionsOptions`:

| Option | Default | Description |
|---|---|---|
| `ConnectionString` | `""` | SQL Server connection string. Required. |
| `CommandTimeout` | 30 seconds | Timeout for each command, rounded up to whole seconds. |

Configure schema and table names through `PermissionsStorageOptions` with `setup.ConfigureStorage(...)`. Table names are checked against SQL Server identifier rules.

---

## Headless.Permissions.Testing

Test helpers for permissions: always-allow doubles for integration tests that do not test authorization, an assertion that every endpoint declares a permission, and bulk seeding of real grants through a `DbContext`. It is a separate package so production code never references an authorization bypass.

### Install

```bash
dotnet add package Headless.Permissions.Testing
```

### Setup and use

```csharp
// In an integration-test host builder, after AddHeadlessPermissions:
builder.Services.AddAlwaysAllowAuthorization();
```

**Verify:** a request to an `[Authorize("Orders.Edit")]` endpoint by an authenticated test user with no grants succeeds.

### API and behavior

- `services.AddAlwaysAllowAuthorization()` replaces `IPermissionManager` with `AlwaysAllowPermissionManager` and `IAuthorizationService` with `AlwaysAllowAuthorizationService`, both singletons.
- `AlwaysAllowPermissionManager` reports every permission as granted. `GetVersionedAsync` reports every requested permission as granted under one fixed version. `SetAndCommitAsync`, `SetVersionedAndCommitAsync`, and `DeleteAndCommitAsync` do nothing.
- `AlwaysAllowAuthorizationService` returns `AuthorizationResult.Success()` for every call.
- Policy resolution is unchanged. On the endpoint path, `[Authorize("<name>")]` still resolves the policy first, so an undefined name still throws "policy not found". A direct `IAuthorizationService.AuthorizeAsync(user, name)` call succeeds for any name, typos included.

### Seeding real grants in bulk

A test that exercises real authorization often creates a role holding every permission. Saving those grants through EF Core writes one row, and one audit row when grants are audited, per permission. `SeedPermissionGrantsAsync` writes them in one `INSERT` per 1,000 names instead:

```csharp
// Save the role first: the grants are written immediately, not on the next SaveChangesAsync.
await db.SaveChangesAsync(ct);

await db.SeedPermissionGrantsAsync(
    ["Orders.Read", "Orders.Edit"],
    PermissionGrantProviderNames.Role,
    providerKey: "admin",
    tenantId: "acme",
    ct
);
```

`db` is any `DbContext` whose model calls `modelBuilder.ConfigureHeadlessPermissions(...)`, on PostgreSQL or SQL Server. The table and column names come from that model. A context without the mapping throws `InvalidOperationException`.

- **It bypasses `SaveChanges`.** It writes no audit rows, raises no domain events, applies no tenant write guard, and does not check that a name is a defined permission. To test grant auditing, grant through `IPermissionManager`.
- **The tenant is explicit.** The rows belong to `tenantId`, and `null` means the host. An empty string is refused. The ambient tenant is ignored.
- **It only inserts.** When the subject already holds a grant or a denial for a name, the database rejects the statement with its unique-key exception. A name repeated in one call is granted once.
- **It joins the context's current transaction.** Without one, each statement commits on its own. It takes no [target lock](#concurrent-writes-to-one-target), so seed before the test starts concurrent writes.
- **It drops the subject's cached statuses** for those names when the context comes from the application's container. Inside a transaction, commit before the first permission check. An earlier check caches the uncommitted grants as undefined.

**Verify:** in the test, `IPermissionManager.GetAsync(OrderPermissions.Edit, user)` for a user in the role returns `IsGranted` as `true`.

### Asserting every endpoint declares a permission

An endpoint with a bare `[Authorize]` lets every signed-in user call it. To fail a test when any endpoint ships that way, add one test that starts your host and passes its services to the assertion:

```csharp
public sealed class EndpointPermissionTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task every_endpoint_declares_a_permission()
    {
        // Creating a client starts the host, which maps the Minimal API endpoints and controllers.
        using var client = factory.CreateClient();

        await EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(factory.Services);
    }
}
```

The assertion reads every endpoint from the host's `EndpointDataSource`. By default it accepts an endpoint that has any of these:

- A permission requirement on the endpoint itself (`.RequirePermission(OrderPermissions.Edit)`) whose permission is defined. An undefined one fails the assertion, because no caller is ever granted it.
- A policy name the policy provider resolves: a defined permission (`[Authorize("Orders.Edit")]`, `RequireAuthorization("Orders.Edit")`) or a policy registered with `AddPolicy`.
- A policy object or requirement attached to the endpoint, such as `RequireAuthorization(policy => ...)`. The Headless dashboards attach their access rules this way, so a host that maps a dashboard passes.
- `[AllowAnonymous]` or `AllowAnonymous()`.
- `[ExemptFromPermissions("<reason>")]` from `Headless.Permissions`, beside authorization data such as `[Authorize]` or `RequireAuthorization()`.

It fails, and lists each failing endpoint's HTTP methods, route pattern, and reason, when an endpoint has no authorization metadata, when its only authorization names no policy (a bare `[Authorize]`, `RequireAuthorization()`, or `[Authorize(Roles = "...")]`), when it carries the exemption without authorization data, or when a policy name it carries resolves to nothing. An unresolved name fails even beside `[AllowAnonymous]`, because ASP.NET Core resolves every named policy first and throws "policy not found" on the first request. It also fails when the host lists no endpoints, because the host was not started.

Set `RequirePermissionName` to catch endpoints that carry only a named policy such as `[Authorize("admin-only")]`. Strict mode checks that the endpoint carries `.RequirePermission(...)`, or at least one resolvable policy name that matches a permission defined in `IPermissionDefinitionManager`, with any configured `PolicyNamePrefix` applied. An endpoint with both `admin-only` and `Orders.Edit` passes when `Orders.Edit` is defined. Anonymous endpoints and authorized exemptions still count, subject to the same unresolved-policy and scope checks.

Use `Exclude` to skip specific framework routes you audit separately. For example, restrict the predicate to a dashboard route prefix:

```csharp
await EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(
    factory.Services,
    options =>
    {
        options.RequirePermissionName = true;
        options.Exclude = endpoint => endpoint is RouteEndpoint route
            && route.RoutePattern.RawText?.StartsWith("/headless/api/", StringComparison.Ordinal) == true;
    });
```

Mark an endpoint that any signed-in user may call with the exemption, beside its `[Authorize]`. The attribute changes nothing at run time. The endpoint's own authorization still decides each request:

```csharp
// Controllers
[Authorize]
[ExemptFromPermissions("Every signed-in user reads their own profile")]
public IActionResult Me() => Ok();

// Minimal APIs
app.MapGet("/me", (ClaimsPrincipal user) => Results.Ok())
    .RequireAuthorization()
    .WithMetadata(new ExemptFromPermissionsAttribute("Every signed-in user reads their own profile"));
```

- **An outer `[AllowAnonymous]`.** ASP.NET Core skips every policy on an endpoint that carries `[AllowAnonymous]` anywhere. The assertion therefore fails an endpoint whose permission or policy is voided by `[AllowAnonymous]` from a farther scope: a route group's `AllowAnonymous()` over an endpoint's `RequireAuthorization("Orders.Edit")`, an `[AllowAnonymous]` controller over an `[Authorize("Orders.Edit")]` action, `MapControllers().AllowAnonymous()` over any action's permission, or `.AllowAnonymous().RequireAuthorization("Orders.Edit")` on one endpoint. The message reads `[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids policy 'Orders.Edit'`, and `voids permission 'Orders.Edit'` for `RequirePermission(OrderPermissions.Edit)`. An `[AllowAnonymous]` on the endpoint or action itself, inside an authorized group, controller, or `MapControllers().RequireAuthorization()`, passes, because it is that endpoint's own decision. Scopes run outermost first: route group, then `MapControllers()` conventions, then the controller with its base classes first, then the action or endpoint. An `[AllowAnonymous]` on a base controller therefore voids a derived controller's `[Authorize("Orders.Edit")]`.
- **Fallback policy.** `AuthorizationOptions.FallbackPolicy` does not count, because the endpoint does not declare it.
- **MVC global filters.** Only endpoint metadata is read. An `AuthorizeFilter` added to `MvcOptions.Filters` is not seen, so put `[Authorize("<permission>")]` on the controller or action instead.
- **Which permission.** A registered policy can shadow a permission name. Test which requirements an endpoint enforces with the 401, 403, and success requests under [ASP.NET Core Authorization Integration](#aspnet-core-authorization-integration).

**Verify:** add a temporary endpoint with a bare `[Authorize]`. The test fails and names its method and route, such as `GET /reports: [Authorize] names no policy`. Remove the endpoint and the test passes.
