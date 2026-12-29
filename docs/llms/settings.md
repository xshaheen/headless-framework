---
domain: Settings
packages: Settings.Abstractions, Settings, Settings.Storage.EntityFramework, Settings.Storage.PostgreSql, Settings.Storage.SqlServer, Settings.Testing
---

# Settings

> Settings an operator or user changes at run time, read through `ISettingManager` from a chain of value providers: DefaultValue, Configuration, Global, Tenant, and User, where the later provider wins.

## Orientation

Install three packages:

- `Headless.Settings.Abstractions`: the contracts application code calls (`ISettingManager`, `ISettingDefinitionProvider`, `ISettingsSnapshot<T>`).
- `Headless.Settings`: the implementation, the value providers, the value cache, encrypted settings, and the definitions seeder.
- Exactly one storage provider: `Headless.Settings.Storage.EntityFramework`, `Headless.Settings.Storage.PostgreSql`, or `Headless.Settings.Storage.SqlServer`.

Minimal wiring:

```csharp
builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

builder.Services.AddHeadlessSettings(setup => setup.UseEntityFramework<AppDbContext>());
// The project declares it once, in namespace MyApp: public sealed partial class AppModule : IModule;
builder.Services.AddModule<MyApp.AppModule>(); // using Headless.Hosting; registers AppSettingDefinitionProvider
```

Declare each setting once, as a [`Setting<T>` key](#setting-keys) in a `static readonly` field, and define it in an `ISettingDefinitionProvider`. Read it with `ISettingManager.GetAsync(key)` and write it with a scoped helper such as `SetForTenantAndCommitAsync(key, value, tenantId)`. For an application-wide policy built from Global settings, inject `ISettingsSnapshot<T>`.

**Verify:** `dotnet app.dll check` passes. It fails with `MissingRequiredServiceException` when no caching provider is registered, and with the provider's own exception when an `ISettingDefinitionProvider` throws. Run `dotnet app.dll seed` (or `deploy`), then `seed verify` reports the `SettingDefinitions` seeder current. In a test, `GetAsync(AppSettings.MaxFileSize)` returns the definition's default.

## Agent Rules

- Use settings for values that change at run time. For static configuration, use `IOptions<T>` or `IConfiguration`.
- Install all three packages. `Headless.Settings.Abstractions` alone runs nothing, and `Headless.Settings` needs a storage provider.
- Register a caching provider (`AddHeadlessCaching`), an `IDistributedLock` provider, and a `TimeProvider` before the host starts. A missing cache fails the start with `MissingRequiredServiceException`.
- Call `AddHeadlessSettings(...)` with exactly one storage provider. A second storage provider throws at startup. Calling `AddHeadlessSettings` again registers the core only once.
- Do not register an `ISettingDefinitionProvider` by hand. The [generated module](core.md#generated-module) of its project registers it. Call `services.AddSettingDefinitionProvider<T>()` only in a project that has no module.
- Declare a setting as `public static readonly Setting<int> GracePeriodDays = new("Billing.GracePeriodDays", SettingScope.Tenant);`. The start checks only a key that a static field or property holds with a constant name. A key made anywhere else goes unchecked, and nothing reports it. For a name that exists only at run time, call `Setting.FromRuntimeName<T>(name)`. See [Setting keys](#setting-keys).
- State the narrowest level that may hold a value: `SettingScope.Global`, `Tenant`, or `User`. A tenant or user value of a `Global` setting is never read, and a write of one throws `ConflictException` with `g:setting_scope_not_allowed`. Choose `Global` for a policy a tenant must not change.
- Read with `GetAsync(key)`, `GetGlobalAsync(key)`, `GetForTenantAsync(key, tenantId)`, or `GetForUserAsync(key, userId)`. Each returns the typed value. An undefined setting throws `ConflictException` (`g:setting_not_defined`, `SettingErrors.Codes.SettingNotDefined`). To see the stored text and the provider that resolved it, call `GetValueAsync(key)`.
- Write with a scoped helper such as `SetForTenantAndCommitAsync(key, value, tenantId)`, or `SetAndCommitAsync(key, value, providerName, providerKey)` for a custom provider. To clear one value, call the matching `Unset*`. To write several values that form one policy (a limit and its window), call the dictionary `SetAndCommitAsync` or `SetAllGlobalAndCommitAsync` once, not one `SetGlobalAndCommitAsync` per value. See [Writing values](#writing-values).
- Name providers with the `SettingValueProviderNames` constants: `DefaultValue`, `Configuration`, `Global`, `Tenant`, `User`. The default-value constant is `DefaultValue`, not `Default`.
- To read application-wide policy, use `GetGlobalAsync(key)`, or `GetAllGlobalAsync(keys)` for several. `GetAsync(key)` and `GetAllAsync(keys)` walk the whole chain, so for a setting whose scope is `Tenant` or `User` a Tenant or User value shadows the Global one and the caller gets its own value instead of the platform's.
- Pass keys of any value type to the batch reads as an `IReadOnlyCollection<Setting>`, such as `[AppSettings.EmailEnabled, AppSettings.MaxFileSize]`. They return the stored text of each. A duplicate name resolves once and appears once in the result. An empty collection throws `ArgumentException`.
- To hold a Global policy in memory, register `AddSettingsSnapshot<T>(...)` and inject `ISettingsSnapshot<T>`. Do not hand-write a cache, a `SettingChangedMessage` consumer, a poller, and a revision. See [Settings snapshot](#settings-snapshot).
- For an edit form that must not overwrite another admin's save, read with `GetVersionedAsync(keys, providerName, providerKey)` and save with `SetVersionedAndCommitAsync(values, providerName, providerKey, version)`. Do not compare values yourself and then call `SetAndCommitAsync`: the check and the write are not atomic. A stale save throws `VersionMismatchException` (a subclass of `ConflictException`) with `g:setting_version_mismatch` (`SettingErrors.Codes.SettingVersionMismatch`, namespace `Headless.Settings.Resources`), which the Headless API exception handler maps to 412 `g:precondition_failed` when the endpoint accepted an `If-Match` tag and to 409 `g:setting_version_mismatch` otherwise. See [Editing a group with optimistic concurrency](#editing-a-group-with-optimistic-concurrency).
- An `ISettingManager` write commits on its own connection and does not join a unit of work the caller has open. To write inside the unit, call `unit.Settings.SetAsync(...)`, or `unit.Settings.SetVersionedAsync(...)` for an edit form. See [Writing settings inside a unit of work](#writing-settings-inside-a-unit-of-work).
- For a secret, set `IsEncrypted = true` on the definition and register `AddHeadlessEncryption(...)`. Reading or writing an encrypted setting without it throws `InvalidOperationException`. See [Encrypted settings](#encrypted-settings).
- Do not call `IDynamicSettingDefinitionStore.SaveAsync` to persist definitions. The `SettingDefinitions` seeder does that when the deployment runs `seed`. See [Definition Seeding](#definition-seeding).
- To remove every value of a deleted tenant or user, call `DeleteAndCommitAsync(providerName, providerKey)`. Every writable provider registered under that name deletes its own values. The Global provider keeps one scope, so it deletes every global value whatever key you pass. For a name no provider is registered under, the values left in the setting store are deleted, so you can clean up after a provider you removed.
- To read a named user's settings from host scope (an admin endpoint or a system job), register an `IUserTenantResolver`. Without one, `GetForUserAsync(key, userId)` falls back through the host's chain and returns a value the user never sees. See [Resolution order](#resolution-order).
- A write stores the value you pass, also when it equals the inherited one, and the scope then stops following later changes to the inherited value. To make a scope inherit, call `Unset*`, or write `null` in a dictionary. Do not write a copy of the inherited value. See [Writing values](#writing-values).
- Write through `ISettingManager`, `unit.Settings`, or the EF `ISettingValueRecordRepository` only. A raw SQL write, a direct `DbContext` write, or a direct call to the PostgreSQL or SQL Server repository leaves the cache stale until `ValueCacheExpiration` (5 hours by default).
- Normalize setting names, provider names, and provider keys at your own boundary. Every read and write throws `ArgumentException` for a key with leading or trailing white space, a NUL character, or an unpaired UTF-16 surrogate.
- Create definitions through `ISettingDefinitionContext.Add(key, defaultValue, new SettingDefinitionCreateOptions { … })`. The options are optional. The `SettingDefinition` constructor is not public. `Add` returns the definition, so you can then change its `Providers` or `ExtraProperties`.

## Core Concepts

### Setting keys

A `Setting<T>` names one setting and fixes its value type and its scope. Declare it once and use the field everywhere, so a wrong value type does not compile:

```csharp
public static class BillingSettings
{
    public static readonly Setting<int> GracePeriodDays = new("Billing.GracePeriodDays", SettingScope.Tenant);
    public static readonly Setting<bool> SendReminders = new("Billing.SendReminders", SettingScope.User);
    public static readonly Setting<string?> SupportEmail = new("Billing.SupportEmail", SettingScope.Global);
}

public sealed class BillingSettingDefinitions : ISettingDefinitionProvider
{
    public void Define(ISettingDefinitionContext context)
    {
        context.Add(BillingSettings.GracePeriodDays, 14);
        context.Add(BillingSettings.SendReminders, true);
        context.Add(BillingSettings.SupportEmail, null, new() { DisplayName = "Support email" });
    }
}

var days = await settings.GetForTenantAsync(BillingSettings.GracePeriodDays, tenantId, ct); // int
await settings.SetForTenantAndCommitAsync(BillingSettings.GracePeriodDays, 30, tenantId, ct);
```

**Verify:** in a test, `GetForTenantAsync` returns 14 before the write and 30 after it.

- **Name.** `Name` is what the store, the cache, `IConfiguration["Settings:<name>"]`, and `SettingChangedMessage` use. Changing it orphans the stored values. An empty or white-space name throws `ArgumentException`.
- **Scope.** `SettingScope` is the narrowest level that may hold a value. A `Global` setting takes a default, a configuration value, and a global value. A `Tenant` setting also takes a value per tenant, and a `User` setting one per user. A read skips a value stored at a narrower level, and a write to one throws `ConflictException` with `g:setting_scope_not_allowed` (`SettingErrors.Codes.SettingScopeNotAllowed`). Clearing or deleting such a value stays possible, so you can narrow a scope and then clean up.
- **The definition decides.** The scope of a read or write is the one the setting was defined with, not the one on the key you pass. Definitions saved to the database carry their scope.
- **Default value.** `Add` requires one, so a read of a defined setting always has a value, unless `Providers` leaves out `DefaultValue` (see [Definitions and values](#definitions-and-values)). For a setting that may have none, use a nullable type and pass `null`.
- **Run-time names.** `Setting.FromRuntimeName<T>(name)` makes a key for a name that is only known at run time, such as one an administrator picked. `Setting.FromRuntimeName<string?>(name)` reads and writes the stored text of any setting. Nothing checks such a name before it is used.
- **Define every declared key.** The host does not start while no provider defines one of them. See [Keys that nothing defines](core.md#keys-that-nothing-defines).
- **One key type per name.** The library does not compare the types of two keys with one name. Declare each name once.

### Definitions and values

A setting definition holds a setting's metadata: `Name`, `DefaultValue`, `Scope`, `DisplayName`, `Description`, `IsEncrypted`, `IsInherited` (default `true`), `IsVisibleToClients` (default `false`), `Providers`, and `ExtraProperties`. An `ISettingDefinitionProvider` adds definitions at startup. A setting value is the stored value for one provider and key, such as one tenant or one user.

- `IsInherited = false` stops fallback below a provider the caller names. When that provider holds no value, `GetValueAsync(key, providerName, …)` returns a `null` `Value`, whatever lower providers hold, and a typed read such as `GetForTenantAsync(key, tenantId)` returns the definition's default. `GetAsync(key)` with no provider named still resolves the whole chain, as `GetAllAsync(keys)` does.
- `Providers` restricts which providers may hold a value. An empty list allows every provider. A write through another provider throws `ConflictException` with `g:setting_provider_not_allowed` (`SettingErrors.Codes.SettingProviderNotAllowed`), and every read skips a value another provider holds. That includes the default: list `DefaultValue` too, or a typed read with nothing stored throws `InvalidOperationException` (a nullable type reads `null`).
- Tenancy is a provider key, not a column. A tenant value is a value stored under provider `Tenant` with the tenant id as its key.

### Resolution order

The built-in providers, from lowest to highest priority:

| Provider | Level | Reads | Writable |
| --- | --- | --- | --- |
| `DefaultValue` | `Global` | `SettingDefinition.DefaultValue` | no |
| `Configuration` | `Global` | `IConfiguration["Settings:<name>"]` | no |
| `Global` | `Global` | the application-wide stored value | yes |
| `Tenant` | `Tenant` | the stored value for the current tenant, or the tenant id you pass | yes |
| `User` | `User` | the stored value for the current user, or the user id you pass | yes |

A read asks only the providers whose level the setting's [scope](#setting-keys) allows. `GetAsync` walks the chain from the highest priority down and returns the first non-null value. A read that names a provider starts at that provider and falls back to every provider below it. An empty string is a value, not a gap: a configuration source added later that sets `Settings:<name>` to `""` overrides an earlier source, also through `AddConfiguration` (chained configuration), and a string setting reads `""` instead of its default. To fall back, remove the key instead of setting it to `""`.

`User` reads `ICurrentUser`. `AddHeadless()` registers it from the request. `AddHeadlessSettings` registers the anonymous `NullCurrentUser` when nothing else did, so in a worker host a read without a user id finds no `User` value and falls back. Register your own `ICurrentUser`, or pass the user id.

Place a custom provider with one of two calls. Both work whether they run before or after `AddHeadlessSettings`:

- `services.AddSettingValueProvider<T>()` adds `T` above `User`, so it has the highest priority.
- `services.AddSettingValueProviderBelow<T, THigher>()` adds `T` directly below `THigher`. A read at `THigher` falls back to `T`, and a read at `T` falls back to the providers below it. For example, `AddSettingValueProviderBelow<AccountSettingValueProvider, UserSettingValueProvider>()` gives `User`, `Account`, `Tenant`, `Global`, `Configuration`, `DefaultValue`.

Do not insert into `SettingManagementProvidersOptions.ValueProviders` from `PostConfigure` by hand. `AddSettingValueProviderBelow` resolves chained placements regardless of registration order, moves a provider already in the chain, and throws `InvalidOperationException` when the settings options are first resolved if `THigher` is not in the chain or the placements form a cycle.

The Tenant level resolves from the ambient tenant. A read for a named user from host scope (no current tenant), such as an admin endpoint or a system job, needs the user's tenant instead. To give it, register an `IUserTenantResolver` that maps a user id to the tenant id the user belongs to:

```csharp
builder.Services.AddSingleton<IUserTenantResolver, MyUserTenantResolver>();
```

`IUserTenantResolver.GetTenantIdAsync(userId, cancellationToken)` returns the tenant id, or `null` for a user that belongs to no tenant. The manager calls it only when a read names a user (`GetForUserAsync`, `GetAllForUserAsync`, `GetVersionedAsync` with `fallback`) and no tenant is ambient. The Tenant level then reads that tenant's value. A `null` answer keeps the host's chain. A write stores the value it receives and never calls the resolver. Cache the answer if resolving it requires I/O.

Without a resolver, a host-scope read for a named user falls back through the host's chain, not the user's tenant. To see what the user sees without a resolver, read inside the user's tenant (`currentTenant.Change(tenantId)`). Calls for the current user, and calls inside a tenant, never ask the resolver.

**Verify:** from host scope, `GetValueAsync(key, SettingValueProviderNames.User, userId)` for a setting only the user's tenant overrides returns that override, and its `Provider` is `SettingValueProvider("Tenant", tenantId)`.

### Writing values

- `SetAndCommitAsync(values, providerName, providerKey)` takes an `IReadOnlyDictionary<string, string?>` keyed by setting name. A `null` value clears that setting. Each value is the stored text. `SetAndCommitAsync(key, value, providerName, providerKey)` is the one-entry case. `SetAllGlobalAndCommitAsync(values)` is the same call with the Global provider filled in.
- The batch checks every name, the provider, and its writability before writing. An undefined name (`g:setting_not_defined`), an unknown provider (`g:setting_provider_not_found`), a read-only provider (`g:setting_provider_readonly`), or a value at a level narrower than a setting's scope (`g:setting_scope_not_allowed`) rejects the whole batch with `ConflictException` and changes nothing.
- The built-in stores write the batch in one transaction. A failed write leaves every value as it was. A successful write publishes one `SettingChangedMessage` listing every name. An empty dictionary writes and announces nothing.
- Atomicity holds per provider. When several registered providers share `providerName`, each writes the batch in its own transaction.
- **Stored text.** A typed write stores a string as it is and every other type as JSON: `dark`, `30`, `true`, `{"max":5}`. To put a value that is not a string in a dictionary, serialize it with `JsonSerializer.Serialize(value, StorageJson.For(settingManager))`, which follows the host's [enum naming](serialization.md#enum-naming).
- Clearing a value removes only the row stored under the exact key the provider resolves, not the setting under every key of that provider.
- Writing, clearing, or deleting through `Tenant` or `User` without an explicit key or ambient tenant/user throws `MissingTenantContextException` (`Tenant`) or `InvalidOperationException` (`User`). Reads without a resolved key return `null` (or empty) without querying storage and continue down the fallback chain.
- A write stores the value it receives, also when the value equals what the scope inherits. The scope then keeps that value when the default, the configuration, or a level it falls back to changes. To make the scope inherit again, write `null`; an empty string is a value and does not clear. With `SetAndCommitAsync`, write only the values a user changed, because writing back every value a form displayed fixes all of them at that scope. A versioned save takes every name you read, with `null` for a name the scope does not set ([Editing a group with optimistic concurrency](#editing-a-group-with-optimistic-concurrency)).
- **Reading the text back.** A `bool` accepts any letter case, and blank text reads `false`. For other types, blank text and the JSON text `null` hold no value, so the read returns the definition's default. Text that is not a value of the type throws `InvalidOperationException` naming the setting and never the text.
- **A string stored with quotation marks.** A string that was stored as JSON (`"dark"`, with the quotation marks) reads back with them, because a string setting is raw text. Write such a value again.
- A typed `null` clears the setting, as `Unset*` does.
- When a concurrent writer inserts or deletes one of the batch's rows during the write, or the write loses a deadlock, the store reads again and retries, up to three attempts. The last writer wins.

Scoped helpers on `ISettingManager`:

| Level | Read one | Read several | Write | Clear |
| --- | --- | --- | --- | --- |
| Whole chain | `GetAsync(key)` | `GetAllAsync(keys)` | | |
| Global | `GetGlobalAsync(key)` | `GetAllGlobalAsync` | `SetGlobalAndCommitAsync(key, value)`, `SetAllGlobalAndCommitAsync(values)` | `UnsetGlobalAndCommitAsync(key)` |
| Tenant | `GetForTenantAsync(key, tenantId)` | `GetAllForTenantAsync` | `SetForTenantAndCommitAsync(key, value, tenantId)`, `SetAllForTenantAndCommitAsync(values, tenantId)` | `UnsetForTenantAndCommitAsync(key, tenantId)` |
| User | `GetForUserAsync(key, userId)` | `GetAllForUserAsync` | `SetForUserAndCommitAsync(key, value, userId)`, `SetAllForUserAndCommitAsync(values, userId)` | `UnsetForUserAndCommitAsync(key, userId)` |
| Named provider | `GetValueAsync(key, providerName, providerKey)` | `GetAllAsync(keys, providerName, providerKey)` | `SetAndCommitAsync(key, value, providerName, providerKey)` | `UnsetAndCommitAsync(key, providerName, providerKey)` |

- A `GetAll*` helper without keys returns every defined setting. Each returns `SettingValue` items with the stored text.
- `GetValueAsync` returns a non-null `SettingValue(Name, Value, Provider)`. On a miss, `Value` and `Provider` are both `null`. On a hit, `Provider` is a `SettingValueProvider(Name, Key)` naming the provider that resolved the value.
- The current tenant and user need no helper: `GetAsync(key)` resolves them. To write for the current one, pass its id. Every explicit `*ForTenant*` and `*ForUser*` helper (and the corresponding `unit.Settings` helpers) rejects a `null` id with `ArgumentNullException` instead of acting on the ambient tenant or user.

### Value caching

Resolved values are cached in the registered `ICache`, or in the named cache `SettingManagementOptions.SettingValueCacheName` selects, for `ValueCacheExpiration` (5 hours by default).

- A write through `ISettingManager`, the EF `ISettingValueRecordRepository`, or `unit.Settings` updates the cache, so the next read sees it. A `unit.Settings` write updates the cache only after its unit commits. A unit that rolls back leaves the cache as it was.
- When a `unit.Settings` write, a `SetVersionedAndCommitAsync` save, a delete's extra provider scopes, or a direct EF `ISettingValueRecordRepository` write cannot update the cache after the commit, the written entries are removed, so the next read loads the committed value from storage. It logs the fault as warning `FailedToInvalidateSettingCacheAfterCommit` and never throws, because the write is durable. When the removal fails too, it logs error `FailedToRemoveSettingCacheAfterFailedSync`, and the old value stays cached until `ValueCacheExpiration`.
- When any other `ISettingManager` write (a set without a version, or a delete's requested provider scope) cannot update the cache, the call throws the cache or storage fault, although the value is already stored. The written entries are removed first, so the next read loads the stored value. A delete that throws this way has already published its `SettingChangedMessage`. When the removal fails too, it logs error `FailedToRemoveSettingCacheAfterFailedSync`, and the old value stays cached until `ValueCacheExpiration` or until a retry clears it.
- Retry a delete that threw until it succeeds. The retry clears the deleted values the first call left cached, also when another writer has added a value to the scope in between, and `DeleteAndCommitAsync(providerName, providerKey)` announces the names it cleared. It keeps throwing while the shared tier of a hybrid cache cannot be reached. The one exception is a scope delete on another instance: it trusts each name its local tier already holds as empty and does not check that name's shared entry, so retry on the instance that threw. When a fault hides the entries from a scope delete, or another caller reads the scope while the delete runs, it also announces defined names that may have held no value. Repeating `unit.Settings.DeleteAsync` does the same repair after its commit, and logs a fault as warning `FailedToCheckSettingCacheAfterDelete` instead of throwing it.
- A retried `DeleteAndCommitAsync(providerName, providerKey)` clears only names that still have a definition. A deleted value whose definition is gone stays cached until `ValueCacheExpiration`. It is served only if the definition returns before then, or to a direct `ISettingValueStore` read. Clear it with `ISettingValueStore.DeleteAsync(name, providerName, providerKey)`. The first call's `SettingChangedMessage` lists the names.
- The cache keeps the last committed value even when two writers' cache updates land in the opposite order to their commits. Each write costs one extra repository read for that.
- A hybrid cache's peers learn of a write through its backplane, so the window between nodes is the backplane's.

**Use the hybrid cache in production.** Every request that reads a setting reads this cache. With `UseHybrid`, a warm read costs no network trip. With a distributed-only cache (`UseRedis`), each setting read is one round trip on the request path, and a second read of the same name in the same request repeats it. [Permissions](permissions.md#grant-store-and-caching) gives the round-trip count of a whole tenant-scoped request.

### Static and dynamic definition stores

Static definitions come from the registered `ISettingDefinitionProvider` implementations and are built once, on first use.

The dynamic store reads definitions from the database, so definitions can change without a redeploy. It is off by default (`IsDynamicSettingStoreEnabled = false`). When it is on:

- Definitions are cached in process for `DynamicDefinitionsMemoryCacheExpiration` (30 seconds by default), then re-checked against a distributed stamp.
- The `SettingDefinitions` [warm-up](utilities.md#warm-up) loads the store after the host starts. The `warmup` readiness check reports `Unhealthy` until that load succeeds, and a failed load is retried in the background. After the load it logs a warning (`UndefinedSettingKeys`) for each declared key that neither store defines.

With the dynamic store off, the warm-up does nothing and does not hold readiness.

### Reacting to a change

For a typed value bound from Global settings, use a [settings snapshot](#settings-snapshot). It already includes this consumer, a backstop, and a revision. Write your own consumer only for state a snapshot does not fit, such as a value per tenant.

After each successful `SetAndCommitAsync` or `DeleteAndCommitAsync`, and after a `DeleteAndCommitAsync` that removed values and then threw, `ISettingManager` publishes one `SettingChangedMessage` over `IBus`, listing every name that call changed. The state a consumer refreshes lives in each process, so consume the message with an [every-instance consumer](messaging/consumers.md#every-instance-bus-delivery). Delivery is at most once, so reload after a gap in the subscription too.

`AddHeadlessSettings` declares the message as `headless.settings.changed` on `MessageLanes.Bus`, contract version `1` (`SettingTopics.Changed`), so your consumer needs neither a topic nor a contract of its own. Only `MessagingOptions.MessageNamePrefix` applies, as it does to every message.

```csharp
[BusConsumer("app.reload-limits", EveryInstance = true)]
public sealed class ReloadLimits(MyPolicyCache cache) : IConsume<SettingChangedMessage>, IOnSubscriptionEstablished
{
    public async ValueTask ConsumeAsync(ConsumeContext<SettingChangedMessage> context, CancellationToken ct)
    {
        var message = context.Message;

        // Scope matters: a per-user override must not invalidate application-wide policy.
        if (!string.Equals(message.ProviderName, SettingValueProviderNames.Global, StringComparison.Ordinal))
        {
            return;
        }

        if (message.SettingNames.Any(cache.Tracks))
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

**Verify:** in a test, write a Global value through `ISettingManager` and assert the consumer reloaded.

- **Contents.** The message carries `SettingNames`, `ProviderName`, `ProviderKey`, and `OriginHostName`, never values. Values would put the plaintext of an encrypted setting on the broker. A receiver re-reads instead, which works in any delivery order.
- **Origin.** `OriginHostName` is for logs and telemetry. Do not filter on it. The writing process holds copies too, so it must re-read like every other instance.
- **Messaging is optional.** Without a Bus, writes still work. With a Queue-only default such as Kafka, the host skips `SettingChangedMessage`. It publishes nothing for these changes and creates no queue, even with a named Bus. Explicit Bus-only declarations and Bus consumers on the default transport still require Bus support. This includes the consumer added by `AddSettingsSnapshot<T>`. A failed publish is logged and the write stays committed. Refresh periodically to recover from missed changes.
- **After the commit.** An `ISettingManager` write commits before it returns, even inside a caller's `RunAsync(db, …)`, and the message goes out after that commit. A `unit.Settings` write publishes after its unit commits, under the tenant that made the write. A unit that rolls back publishes nothing. A crash between the commit and the publish loses the announcement.
- **Cache order.** With a hybrid cache, a peer can receive `SettingChangedMessage` before the cache invalidation, re-read, and get the old value from its local tier. If the first re-read shows no change, re-read again a few seconds later, or rely on a periodic refresh.

### Writing settings inside a unit of work

`unit.Settings` writes settings inside a unit of work. `Headless.Settings.Abstractions` adds it to `IUnitOfWork` (namespace `Headless.UnitOfWork`). It has each manager write under the same name without `AndCommit`: `SetAsync` (one key or a dictionary batch), `UnsetAsync`, `SetVersionedAsync`, `DeleteAsync(providerName, providerKey)`, `SetGlobalAsync`, `UnsetGlobalAsync`, `SetAllGlobalAsync`, and `SetForTenantAsync`, `UnsetForTenantAsync`, `SetAllForTenantAsync` with the same three for `User`. A null tenant or user ID throws `ArgumentNullException`; it never means the current one. Each call runs on the unit's connection and transaction, so the value commits or rolls back with the caller's other writes:

```csharp
await factory.RunAsync(db, async (unit, ct) =>
{
    var tenant = new Tenant { Name = name }; // inside, because the block can run again
    db.Tenants.Add(tenant);
    await db.SaveChangesAsync(ct);
    await unit.Settings.SetForTenantAsync(AppSettings.MaxFileSize, 20_971_520, tenant.Id, ct);
}, ct);
```

A manager write inside a unit still commits alone, and [HF2010](diagnostics.md#hf2010) warns about it. See [Names of writes that commit alone](unit-of-work.md#names-of-writes-that-commit-alone).

**Verify:** in a test, throw after `unit.Settings.SetForTenantAsync` inside `RunAsync` and assert `GetForTenantAsync` still returns the old value.

- **Which unit joins.** Any unit with a live relational transaction on the database the storage uses: an EF unit (`RunAsync(db, …)`) or a raw ADO.NET unit (`RunAsync(connection, …)`), on any of the three stores. A unit on another database, a unit with no resource, or a completed unit throws `InvalidOperationException` before any write, and the unit stays usable. `unit.Settings` also throws `InvalidOperationException` when `AddHeadlessSettings` was not called.
- **Versioned save.** `unit.Settings.SetVersionedAsync` saves an edit form's group only while it keeps the version you read. See [Saving a versioned group with your own writes](#saving-a-versioned-group-with-your-own-writes).
- **One attempt.** An enlisted batch is not retried on a concurrent-write collision. A failed statement aborts the unit's transaction, so the collision surfaces to the unit's owner, which decides whether to run the whole unit again.
- **After commit.** The committed values go to the cache and `SettingChangedMessage` is published. A rolled-back unit does neither.
- **Validation and encryption.** Definition and provider checks throw `ConflictException` before the unit is touched. An encrypted setting is encrypted as `ISettingManager.SetAndCommitAsync` encrypts it.
- **Replay.** Inside an owned `RunAsync` block, the writes replay with the block. Inside an observed unit (a domain-event handler in the `HeadlessDbContext` save pipeline), the first write calls `IUnitOfWork.PreventRetry()`, because the pipeline's replay cannot restore rows written outside its change tracker.
- **EF with a retrying execution strategy.** A context configured with `EnableRetryOnFailure` joins only from inside `RunAsync(db, …)`. From a raw ADO.NET unit it throws `InvalidOperationException` naming `RunAsync(db, …)`.
- **Custom providers.** A custom `ISettingValueProvider` joins a unit by also implementing `IEnlistableSettingValueProvider`, and a custom `ISettingValueRecordRepository` by overriding its `*EnlistedAsync` members. Otherwise the write throws `NotSupportedException`. `GetAllEnlistedAsync` and `GetOrDefaultEnlistedAsync` read on a unit's transaction, and default to the ordinary reads. A versioned save of an encrypted setting inside a unit calls `GetAllEnlistedAsync`, so a provider that reads the unit's database overrides it. No write calls `GetOrDefaultEnlistedAsync`. A host that replaces `ISettingManager` keeps the framework's enlisted path.

### Editing a group with optimistic concurrency

An edit form reads a group of settings for one scope, lets an admin change them, and saves them back. `GetVersionedAsync` returns the values and the group's version. `SetVersionedAndCommitAsync` saves only while the group still has that version. Otherwise it throws `VersionMismatchException` (a subclass of `ConflictException`) with the error code `g:setting_version_mismatch` (`SettingErrors.Codes.SettingVersionMismatch`, namespace `Headless.Settings.Resources`) and writes nothing. Over HTTP, the version is the `ETag`, and the save takes it in `If-Match` through `.RequireIfMatch()` (or `[RequireIfMatch]` on MVC). When the endpoint's `If-Match` check accepted the tag, the Headless API exception handler answers a stale save with 412 `g:precondition_failed`; without an accepted `If-Match` tag (for example when the version travels in the request body), it answers 409 with `g:setting_version_mismatch`.

```csharp
Setting[] branding = [BrandingSettings.Theme, BrandingSettings.LogoUrl];

app.MapGet("/tenants/{tenantId}/settings/branding", async (string tenantId, ISettingManager settings, HttpResponse response, CancellationToken ct) =>
{
    var group = await settings.GetVersionedAsync(branding, SettingValueProviderNames.Tenant, tenantId, cancellationToken: ct);
    response.Headers.ETag = EntityTag.CreateStrong(group.Version).HeaderValue;

    return Results.Ok(group.Values.ToDictionary(x => x.Name, x => x.Value));
});

app.MapPut("/tenants/{tenantId}/settings/branding", async (string tenantId, Dictionary<string, string?> body, IIfMatchContext ifMatch, HttpResponse response, ISettingManager settings, CancellationToken ct) =>
{
    var version = ifMatch.GetRequiredEntityTag().OpaqueValue;

    // Every name of the group, so an omitted name clears its value instead of failing the version check.
    var values = branding.ToDictionary(key => key.Name, key => body.GetValueOrDefault(key.Name), StringComparer.Ordinal);
    var savedVersion = await settings.SetVersionedAndCommitAsync(values, SettingValueProviderNames.Tenant, tenantId, version, ct);
    response.Headers.ETag = EntityTag.CreateStrong(savedVersion).HeaderValue;

    return Results.NoContent();
})
.RequireIfMatch();
```

**Verify:** in a test, call `GetVersionedAsync`, write one of the names with `SetForTenantAndCommitAsync`, then call `SetVersionedAndCommitAsync` with the version you read. It throws `VersionMismatchException` (assignable to `ConflictException`) whose `Error.Code` is `g:setting_version_mismatch`, and `GetForTenantAsync` still returns the value the other write stored. Over HTTP, a stale save on a `.RequireIfMatch()` endpoint answers 412 `g:precondition_failed`; on an endpoint without `RequireIfMatch`, it answers 409 `g:setting_version_mismatch`.

- **The group.** The version covers the names you pass, in one provider scope (`providerName` and the key the provider resolves). A save of one form does not change the version of a form over other names. The two saves still run one after the other, because [every write locks its scope](#concurrent-writes-to-one-scope). To detect a change to any name the form shows, pass all of them.
- **Same names on save.** Save exactly the names you read. Another name set has another version, so a save with fewer or more names throws `g:setting_version_mismatch`.
- **Stored representation.** The version covers the current local rows, not write history. An unchanged save changes no stored row of the group and returns the same token. An absent → set → cleared sequence can reuse its original token.
- **Scope-local editing.** `GetVersionedAsync` defaults to `fallback: false`, so it returns only what the scope stores. A save stores every non-null value it receives, also one that equals the inherited value. Do not pass `fallback: true` for an edit form: a form that saves an inherited value back unchanged stores it as a local override, and the scope stops following the inherited value. The version never covers inherited values, so no version mismatch reports it. If you display inherited values, read them separately and never submit them as local values.
- **Read from storage.** `GetVersionedAsync` reads the scope's values from the database, not the cache, so the values and the version come from one read. Encrypted values come back decrypted.
- **Atomicity.** The check and the write run in one transaction that first locks the provider scope, so every other write to it waits until this one ends. Of two saves that change the same group from one version, at most one succeeds. The other sees the committed rows and throws `VersionMismatchException`. A deadlock, serialization, or unique-violation failure, including one reported at commit, triggers a fresh storage read and another attempt, up to three attempts. When the third attempt also conflicts, the save throws the same `VersionMismatchException`, so the client re-reads and retries instead of receiving a 500. A lost commit reply never triggers replay. If storage confirms the intended representation, the save returns its version. Otherwise, the original failure propagates.
- **Returned version.** `SetVersionedAndCommitAsync` returns the resulting token computed inside its transaction. Return that token as the PUT response's ETag, rather than issuing a later GET that could observe another writer. A cache-maintenance failure after a confirmed commit does not reject the save. The store removes the affected entries and logs the fault, as [Value caching](#value-caching) describes.
- **After the commit.** Every write, versioned or not, refreshes the cache and announces the change to other hosts even when the caller's cancellation token fires after the commit. A client that disconnects mid-save therefore cannot leave hosts serving the old value.
- **On its own connection.** `ISettingManager.SetVersionedAndCommitAsync` commits on its own connection. Do not wrap it in your own transaction or `TransactionScope`: it would not join it, and a rollback of yours would not undo it. To commit the save with your own writes, call `unit.Settings.SetVersionedAsync`.
- **Supported stores.** The EF Core, PostgreSQL, and SQL Server storage support it. A custom `ISettingValueProvider` must implement `GetAllVersionedAsync` and `SetAllVersionedAsync`, and a custom `ISettingValueRecordRepository` must implement `SaveIfVersionAsync` and compute the version with `SettingValueVersion.Compute`. The defaults of these three members throw `NotSupportedException`, so a versioned call never silently runs unversioned. `IEnlistableSettingValueProvider.SetAllVersionedEnlistedAsync`, `ISettingValueStore.SetAllVersionedEnlistedAsync`, `ISettingValueRecordRepository.SaveIfVersionEnlistedAsync`, and `IUnitOfWorkSettings.SetVersionedAsync` have no default, so each implementation declares them, test doubles included. One that cannot save inside a unit throws `NotSupportedException`. More than one provider registered under the same name also throws `NotSupportedException`.

#### Saving a versioned group with your own writes

`unit.Settings.SetVersionedAsync` checks the version and saves the group in the unit's transaction, so the settings commit or roll back with your entities, audit rows, and jobs:

```csharp
var savedVersion = await factory.RunAsync(db, async (unit, ct) =>
{
    db.BrandingChanges.Add(new BrandingChange { TenantId = tenantId });
    await db.SaveChangesAsync(ct);

    return await unit.Settings.SetVersionedAsync(values, SettingValueProviderNames.Tenant, tenantId, version, ct);
}, ct);
```

**Verify:** in a test, read a version, change one of the names with `SetForTenantAndCommitAsync`, then run the block with the version you read. It throws `VersionMismatchException`, and neither your row nor the settings changed.

- **Version.** Read it with `ISettingManager.GetVersionedAsync` and pass every name of the group, as for the injected save. Send the returned version as the new `ETag` only after the unit commits.
- **Concurrent writes.** The save locks the provider scope until the unit ends, as [every write does](#concurrent-writes-to-one-scope). An unchanged save locks it too. Of two saves that change the group from one version, one succeeds and the other throws `VersionMismatchException`. When the first unit rolls back, the waiting save can succeed.
- **Isolation.** It works at the isolation level the unit already has. Above read committed, a write to another name of the same scope that commits after your unit's first read can also fail the save, with `VersionMismatchException` or, at the commit of a PostgreSQL `Serializable` unit, with a serialization failure (`40001`) that reaches you unchanged.
- **After a mismatch, let the unit roll back.** Do not catch `VersionMismatchException` inside the block and keep writing: the database may have ended the transaction. The save makes one attempt, and any deadlock, serialization failure, or duplicate key it hits also becomes `VersionMismatchException`. A retrying execution strategy does not replay it. Read the group again.
- **After the commit.** The cache changes and `SettingChangedMessage` goes out only after the unit commits.

### Concurrent writes to one scope

Every write locks its scope until its transaction ends: one provider name and provider key. Two writes to one scope run one after the other, also when they touch different names. Writes to different scopes do not wait for each other's lock, and reads do not take it.

- **Keep a unit short after its first write.** Other writes to the scope wait until the unit commits or rolls back.
- **Use one path per unit.** After `unit.Settings` wrote a scope, do not await `ISettingManager` for that scope inside the same unit. The injected manager uses its own connection, so it waits for your unit while your unit waits for it, until the command times out.
- **No `TransactionScope` with EF Core storage.** Every write on the injected services opens its own transaction, so one inside your `TransactionScope` throws `InvalidOperationException`. To commit a write with your own, use `unit.Settings`.
- **Lock order.** Two units that write the same scopes in opposite orders can deadlock. The database ends one of them. Write the scopes in one fixed order.
- **Lock rows stay.** The lock is a row in the `setting_value_scopes` table (`SettingValueScopes` outside PostgreSQL). It stays after the scope's values are deleted, and it holds the provider key, which can be a user ID. Do not delete lock rows while hosts run. Include the table when you erase a user's data, and delete the row in a maintenance window.
- **First writes on SQL Server.** The first write to a scope creates its lock row and also locks the gap beside it. First writes to neighboring scopes can wait for it until its transaction ends. Later writes lock only their own row.
- **SQL Server row locks still count.** With `READ_COMMITTED_SNAPSHOT` off, a read can wait for an uncommitted row of the same table. When the table is small enough that SQL Server scans it, that row can belong to another scope. Turn `READ_COMMITTED_SNAPSHOT` on so that reads do not wait.
- **Raw SQL takes no lock.** A script that changes values directly is not serialized with these writes. A versioned save can then miss its change.

**Verify:** in a test, write a scope through `unit.Settings` in an open unit, then start an `ISettingManager` write to the same scope on another connection. It completes only after the unit ends.

### Settings snapshot

A settings snapshot holds a typed value bound from a fixed set of Global settings, in memory in every process, and keeps it current. Register one per type with `AddSettingsSnapshot<T>` and inject `ISettingsSnapshot<T>`:

```csharp
builder.Services.AddSettingsSnapshot<RateLimitPolicy>(snapshot => snapshot
    .Settings(RateLimitSettings.PublicPerMinute, RateLimitSettings.AuthenticatedPerMinute)
    .Bind(values => new RateLimitPolicy(
        int.Parse(values[RateLimitSettings.PublicPerMinute.Name] ?? "60", CultureInfo.InvariantCulture),
        int.Parse(values[RateLimitSettings.AuthenticatedPerMinute.Name] ?? "600", CultureInfo.InvariantCulture)))
    .Backstop(TimeSpan.FromMinutes(1)));

public sealed class RateLimitPartitioner(ISettingsSnapshot<RateLimitPolicy> policy)
{
    // Completes synchronously once the snapshot has loaded; before that it waits for the first load.
    public ValueTask<RateLimitPolicy> GetPolicyAsync(CancellationToken ct) => policy.GetAsync(ct);

    // Moves only when a value changed, so a partition keyed on it is not reset by a reload that changed nothing.
    public long Revision => policy.Revision;
}
```

**Verify:** in a test, `await snapshot.GetAsync(ct)` returns the bound value and `Revision` is `1`. After `SetAllGlobalAndCommitAsync` changes a tracked name, `Revision` moves to `2`.

- **Registration.** Registering the same `T` twice, or omitting `Settings` or `Bind`, throws `InvalidOperationException`. A snapshot without `AddHeadlessSettings` fails the start with `MissingRequiredServiceException`.
- **Scope.** Values resolve at `Global` scope, with fallback to configuration and the definition default, so a tenant or user value never shadows them. A setting with `IsInherited = false` reads the `Global` value only. A per-tenant value is not a snapshot's job. Write your own consumer for it.
- **Bind.** `Bind` receives every tracked name mapped to its resolved text, as [Writing values](#writing-values) describes it, or `null` when the setting has no value and no default. It runs only when a value changed.
- **Revision.** `Revision` is `1` after the first load and moves by one each time a resolved value changes. A reload that reads the same values keeps the same instance and revision. The comparison is on the raw setting values, so it does not depend on the equality of `T`.
- **Loading.** A snapshot never blocks host startup. The first load starts in the background when the host runs. A failed first load is retried with jittered exponential back-off starting from the smaller of one second and the backstop interval up to the backstop interval, and each failure logs a warning. Names defined only in the dynamic store fail until a seed run writes their definitions. An undefined setting name makes every load throw, naming it.
- **Reads.** `GetAsync` returns the value, and waits for (or starts) the first load when it has not finished. A failed first load throws to that caller, and the next call tries again. `TryGetCurrent(out value)` is the synchronous read for code that cannot await, such as a rate-limiter partition factory. It returns `false` until the first load completes and never throws, so the caller picks a safe built-in default before then.
- **Bad values later.** A `Bind` exception after the first load is logged with the setting names, never their values. The snapshot keeps its last good value and revision.
- **Listeners.** `OnChange((value, revision) => ...)` runs after `TryGetCurrent` and `Revision` show the change. A listener exception is logged and does not stop the other listeners. Dispose the returned handle to unregister.
- **Change announcements.** With messaging, the framework adds the every-instance consumer `headless.settings.snapshot`. It reloads every snapshot that tracks an announced name changed at `Global` scope or at a writable provider placed below `Global` in the chain, in every process including the writer. It reloads every loaded snapshot each time its subscription is established. Each announced name whose value stayed the same keeps the snapshot rereading for a few seconds, even when another announced name already changed. See [Reacting to a change](#reacting-to-a-change).
- **Transport.** That consumer needs every-instance delivery. A host on a transport without it (AWS SNS/SQS) fails at startup once it registers a snapshot. Run such a host's snapshots without messaging.
- **Backstop.** Each process re-reads every snapshot on its backstop interval: one minute by default, at most 30 days (`SettingsSnapshotBuilder<T>.MaxBackstop`), jittered by ±10%. The interval counts elapsed time, so a wall-clock correction does not delay it. It is the only refresh without messaging, and it catches lost announcements and configuration changes. The re-read goes through the value cache, so a write that bypasses the cache shows only after `ValueCacheExpiration`.
- **Several replicas.** Convergence across processes needs a shared (Redis) or hybrid cache. With a process-local cache (`UseInMemory`), another replica reads its cached value until it expires, through announcement, re-read, and backstop alike.
- **Tests.** Replace the snapshot with `TestSettingsSnapshot<T>` from [Headless.Settings.Testing](#headlesssettingstesting), so the test sets the value instead of loading it.

### Encrypted settings

A definition with `IsEncrypted = true` stores its value through `IFieldEncryptor` from [Encryption](encryption.md), so the host registers `AddHeadlessEncryption(...)` with a key store and a key-encryption key. A host with no encrypted setting needs no encryption setup. The first read or write of an encrypted setting without it throws `InvalidOperationException` naming `AddHeadlessEncryption`.

- **Purpose.** Each value is bound to `settings:{name}`, so a value copied to another setting's row fails to decrypt.
- **Key scope.** A value stored by the `Tenant` provider uses that tenant's key: the tenant id passed to `SetForTenantAndCommitAsync` or `GetForTenantAsync`, else the current tenant. `Global`, `User`, and custom providers use the host key. With no tenant id and no current tenant, a Tenant value throws `MissingTenantContextException`. Passing an empty or white-space tenant key throws `ArgumentException` rather than falling back to the host key.
- **Shredding.** `IDataKeyManager.ShredAsync(tenantId)` also destroys the tenant's encrypted settings. Reading one afterwards throws `ConflictException` with `g:setting_decryption_failed` (`SettingErrors.Codes.SettingDecryptionFailed`), the same error a corrupt or foreign value gets. Writing one throws `DataKeyScopeShreddedException` until `IDataKeyManager.EnsureAsync(tenantId)` reopens the scope.
- **Stored size.** The value column holds the frame as base64url text: 46 bytes plus the UTF-8 value, before encoding. An encrypted value fits the default 2,000-character value column only up to 1,454 UTF-8 bytes. Each write draws a fresh nonce, so the stored text changes on every write of the same value.
- **Only stored values decrypt.** A plaintext `DefaultValue` or `IConfiguration` value resolved through fallback is returned as it is, on every read path.

To change how values are protected, replace `ISettingEncryptionService`. Its `EncryptAsync` and `DecryptAsync` take the definition, the value, and the provider name and key that decide the scope.

### Definition validation

A zero-I/O startup validator builds the static definitions during host startup and `dotnet app.dll check`, so a definition provider that throws fails the start instead of the first setting read. The start also fails while no provider defines a [declared key](core.md#keys-that-nothing-defines).

### Definition Seeding

`AddHeadlessSettings` registers an `ISeeder` named `SettingDefinitions`. When `SaveStaticSettingsToDatabase` is `true` (the default), it saves the static definitions to the database under a distributed lock. Re-seeding unchanged definitions leaves the database untouched and repairs a missed cache stamp update after a committed save.

- **Retries.** A failure is retried up to 10 times with jittered exponential back-off capped at 30 seconds, on the system clock even when the host registers a `FakeTimeProvider`. Cancellation, `ArgumentException`, and `NotSupportedException` fail at once. Any other failure fails the seed run after the last retry.
- **When it runs.** The host start does not seed. In production, run `seed` (or `deploy`) in the deployment. In development, call `services.AddDeployStepsOnStartup(o => o.Resources = ResourceStartupAction.None)`. `HeadlessTestServer` seeds by default. See [Database Seeders](utilities.md#database-seeders).
- **Extra properties.** `ExtraProperties` keys keep their case. Values read back as `string`, `bool`, `long`, `decimal`, or `JsonElement`. Read them with `GetProperty<T>(name)`.
- **Deleting definitions.** Add the name to `SettingManagementProvidersOptions.DeletedSettings`. The seeder removes it on its next run.

**Verify:** `dotnet app.dll seed verify` reports `SettingDefinitions` current.

A host that never seeds still serves its static definitions from memory. But definitions in `DeletedSettings` stay in the database, and other applications sharing the database keep serving stale definitions.

### Client-visible settings

`IClientVisibleSettingsReader.GetAsync(PrincipalContext, …)` returns the value of every setting whose definition has `IsVisibleToClients = true`, keyed by name, in one read. Use it to build the configuration an application returns to its front end. Headless ships no endpoint. See the [client-config recipe](permissions.md#client-config-for-spas).

- It resolves for the principal and tenant in its `PrincipalContext`, not the ambient ones, and restores the ambient ones afterwards.
- An encrypted setting marked visible is returned decrypted. Mark a secret visible only when the client is meant to read it.

### Custom value providers

Implement `ISettingValueReadProvider` (read-only) or `ISettingValueProvider` (read-write), and register it with `services.AddSettingValueProvider<T>()` (highest priority) or `services.AddSettingValueProviderBelow<T, THigher>()` (directly below `THigher`), as [Resolution order](#resolution-order) describes. State its level in `Scope`: `SettingScope.Tenant` for a value that belongs to a tenant or anything inside one that is wider than a user, for example. The level decides which settings the provider may answer, so a provider that returns an undeclared `SettingScope` throws `InvalidOperationException` when the chain is first built. `AddSettingValueProvider<T>()` is idempotent by type, and among several such calls the last one has the highest priority. `ISettingManager` writes through `ISettingValueProvider.SetAllAsync`. Its default calls `SetAsync` or `ClearAsync` once per entry, so override it when your source can apply a batch atomically. `ISettingManager.DeleteAndCommitAsync` deletes through `ISettingValueProvider.DeleteAllAsync`, which you must implement: delete every value stored under the provider key and return the deleted names, because the change message lists them.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| `Headless.Settings.Storage.EntityFramework` | You use EF Core and manage the schema with EF migrations | You want no EF Core dependency | Works on any EF Core database. You add the tables through your own migrations |
| `Headless.Settings.Storage.PostgreSql` | You use PostgreSQL without EF Core | You run SQL Server or manage the schema with EF migrations | `resources provision` creates the tables |
| `Headless.Settings.Storage.SqlServer` | You use SQL Server without EF Core | You run PostgreSQL or manage the schema with EF migrations | `resources provision` creates the tables |

---

## Headless.Settings.Abstractions

The contracts application code calls: `Setting<T>` and `SettingScope`, `ISettingManager` and its scoped helpers, `ISettingDefinitionProvider`, `ISettingDefinitionContext`, `SettingDefinitionCreateOptions`, `SettingValue`, `SettingValueProvider`, `SettingValueProviderNames`, `ISettingsSnapshot<T>`, `SettingChangedMessage`, and the `unit.Settings` accessor.

```bash
dotnet add package Headless.Settings.Abstractions
```

```csharp
public static class AppSettings
{
    public static readonly Setting<long> MaxFileSize = new("App.MaxFileSize", SettingScope.Tenant);
    public static readonly Setting<string?> ApiKey = new("App.ApiKey", SettingScope.Global);
    public static readonly Setting<bool> EmailEnabled = new("Notifications.EmailEnabled", SettingScope.User);
}

public sealed class AppSettingDefinitionProvider : ISettingDefinitionProvider
{
    public void Define(ISettingDefinitionContext context)
    {
        context.Add(AppSettings.MaxFileSize, 10_485_760, new() { DisplayName = "Maximum File Size" });
        context.Add(AppSettings.ApiKey, null, new() { DisplayName = "API Key", IsEncrypted = true });
        context.Add(AppSettings.EmailEnabled, true);
    }
}

public sealed class NotificationService(ISettingManager settings)
{
    public Task<bool> IsEmailEnabledAsync(CancellationToken ct) => settings.GetAsync(AppSettings.EmailEnabled, ct);

    public Task SetTenantLimitAsync(string tenantId, long bytes, CancellationToken ct) =>
        settings.SetForTenantAndCommitAsync(AppSettings.MaxFileSize, bytes, tenantId, ct);
}
```

**Verify:** none in this package. The registration in [Headless.Settings](#headlesssettings) supplies the implementation.

---

## Headless.Settings

The `ISettingManager` implementation, the built-in value providers, the value cache, encrypted settings, snapshots, and the `SettingDefinitions` seeder.

```bash
dotnet add package Headless.Settings
```

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

builder.Services.AddHeadlessSettings(setup => setup.UseEntityFramework<AppDbContext>());
// The project declares it once, in namespace MyApp: public sealed partial class AppModule : IModule;
builder.Services.AddModule<MyApp.AppModule>(); // using Headless.Hosting; registers AppSettingDefinitionProvider

builder.Services.AddSettingsSnapshot<UploadPolicy>(snapshot => snapshot
    .Settings(AppSettings.MaxFileSize)
    .Bind(values => new UploadPolicy(
        long.Parse(values[AppSettings.MaxFileSize.Name] ?? "10485760", CultureInfo.InvariantCulture))));
```

**Verify:** `dotnet app.dll check` passes. Without `AddHeadlessCaching`, it fails with `MissingRequiredServiceException` naming the cache. With `IsDynamicSettingStoreEnabled = true`, the `warmup` readiness check reports `Healthy` once the definitions load.

The caching provider is required because this package references only `Headless.Caching.Abstractions`. Registration order does not matter, because the check runs at host start.

`AddHeadlessSettings` also registers `IUnitOfWorkFactory` and an AsyncLocal-backed `ICurrentTenant` fallback, which any real tenancy registration replaces.

### Configuration

Encrypted settings take their configuration from [Encryption](encryption.md). Settings itself reads no encryption section.

#### SettingManagementOptions

Set them with `setup.ConfigureOptions()` (binding `Headless:Settings`), `setup.ConfigureOptions(IConfiguration)`, `setup.ConfigureOptions(options => …)`, or its `(options, IServiceProvider)` overload inside `AddHeadlessSettings`, or with `services.Configure<SettingManagementOptions>(...)`:

| Option | Default | Notes |
| --- | --- | --- |
| `ValueCacheExpiration` | 5 hours | Lifetime of a cached value. Bounds how long a write that bypasses the cache stays invisible |
| `SettingValueCacheName` | `null` | Named cache instance or role key that holds setting values. `null` or empty uses the default `ICache`, which stays required either way |
| `IsDynamicSettingStoreEnabled` | `false` | Read definitions from the database. See [Static and dynamic definition stores](#static-and-dynamic-definition-stores) |
| `SaveStaticSettingsToDatabase` | `true` | The `SettingDefinitions` seeder saves static definitions when the host seeds |
| `DynamicDefinitionsMemoryCacheExpiration` | 30 seconds | How long dynamic definitions stay in process before the distributed stamp is re-checked. `TimeSpan.Zero` re-checks the stamp on every read; a negative value is refused at startup |
| `CrossApplicationsCommonLockKey` | `settings:common_update_lock` | Distributed lock key for definition saves shared across applications |
| `CrossApplicationsCommonLockExpiration`, `ApplicationSaveLockExpiration` | 10 minutes | Lock lifetimes for definition saves |
| `CrossApplicationsCommonLockAcquireTimeout`, `ApplicationSaveLockAcquireTimeout` | 5 minutes | How long a definition save waits for its lock |

The validator rejects an empty lock key, a negative `DynamicDefinitionsMemoryCacheExpiration`, and a zero or negative value for every other expiry.

#### SettingsStorageOptions

Set schema and table names with `setup.ConfigureStorage()` (binding `Headless:Settings:Storage`), `setup.ConfigureStorage(o => …)`, or `setup.ConfigureStorage(configurationSection)`:

```csharp
services.AddHeadlessSettings(setup =>
{
    setup.ConfigureStorage(o =>
    {
        o.Schema = "headless"; // default, shared by every Headless feature
        o.SettingValuesTableName = null; // default: setting_values on PostgreSQL, SettingValues elsewhere
        o.SettingValueScopesTableName = null; // default: setting_value_scopes or SettingValueScopes
        o.SettingDefinitionsTableName = null; // default: setting_definitions or SettingDefinitions
    });
    setup.UseEntityFramework<AppDbContext>();
});
```

Every object follows its database's naming convention. On PostgreSQL, tables, columns, keys, and indexes are snake_case (`setting_values`, `provider_key`, `ix_setting_values_name_provider_name_provider_key`). On SQL Server and other databases they are PascalCase (`SettingValues`, `ProviderKey`, `IX_SettingValues_Name_ProviderName_ProviderKey`). A table name you set is used as written, and its key and index names derive from it (`pk_MyValues`). The raw providers and the EF Core mapping produce the same names on the same database. PostgreSQL truncates identifiers longer than 63 bytes, so every provider refuses a table name whose longest derived name would exceed that: at most 23 characters for the values table, 55 for the definitions table, and 60 for the scopes table. Set custom names at the first install. Changing a name later makes `resources provision` run every schema step again, which creates new empty tables for the names you changed and, on SQL Server, rebuilds indexes, so do it in a maintenance window.

##### Column lengths

Each string column's maximum length is an option on `SettingsStorageOptions`:

| Option | Column | Default |
| --- | --- | --- |
| `SettingValuesNameMaxLength` | values `Name` | 128 |
| `SettingValuesValueMaxLength` | values `Value` | 2000 |
| `SettingValuesProviderNameMaxLength` | values and scopes `ProviderName` | 64 |
| `SettingValuesProviderKeyMaxLength` | values and scopes `ProviderKey` | 64 |
| `SettingDefinitionsNameMaxLength` | definitions `Name` | 128 |
| `SettingDefinitionsDisplayNameMaxLength` | definitions `DisplayName` | 256 |
| `SettingDefinitionsDescriptionMaxLength` | definitions `Description` | 512 |
| `SettingDefinitionsDefaultValueMaxLength` | definitions `DefaultValue` | 2000 |
| `SettingDefinitionsProvidersMaxLength` | definitions `Providers` | 1024 |

```csharp
setup.ConfigureStorage(o => o.SettingValuesProviderKeyMaxLength = 128);
```

- Each value must be between 1 and 4000. Anything else throws when the options are first read.
- One option sizes the EF Core model (`HasMaxLength`), the raw providers' tables, and their query parameters. Set it before the tables are created.
- A provider key or provider name that does not fit throws `ArgumentException` before the write, and the message names the option to raise. The check runs on every database, so EF Core on SQLite refuses the key too, although SQLite would store it. SQL Server counts an emoji as two characters, so its database, not this check, refuses a key that is too long only by that count. Reading or deleting such a key finds nothing and does not throw.
- A definition that does not fit throws `ArgumentOutOfRangeException` when definitions are saved, not at the database.
- The values table's unique indexes cover `Name`, `ProviderName`, and `ProviderKey`, and the definitions table indexes `Name`. SQL Server limits an index key to 1,700 bytes (850 `nvarchar` characters), so the three values lengths together, and the definitions `Name` length, must each total at most 850. The registration refuses a wider configuration when the options are first read, on every provider, so one configuration stays valid on each database. `Value` is not indexed.
- `SettingDefinitionsDefaultValueMaxLength` is separate from `SettingValuesValueMaxLength`. Raise both when values and defaults grow together.

**Changing a length after the tables exist needs a migration in your application.** The option does not alter an existing column. Change the option and the column in the same release:

- **EF Core storage:** change the option, then add a migration (`dotnet ef migrations add WidenSettingValueProviderKeyColumn`). The migration contains the `AlterColumn`.
- **Raw PostgreSQL or SQL Server storage:** run the `ALTER` with the tool that owns your schema, then deploy the option. `resources provision` does not widen a column.

  ```sql
  -- PostgreSQL: widening a varchar changes metadata only and keeps its indexes
  ALTER TABLE headless.setting_values ALTER COLUMN provider_key TYPE character varying(128);
  ALTER TABLE headless.setting_value_scopes ALTER COLUMN provider_key TYPE character varying(128);

  -- SQL Server: drop the unique indexes that filter on the column, or the ALTER fails. Restate the collation and the
  -- nullability, or the column takes the database and session defaults.
  DROP INDEX [IX_SettingValues_Name_ProviderName_ProviderKey] ON [headless].[SettingValues];
  DROP INDEX [IX_SettingValues_Name_ProviderName_NullProviderKey] ON [headless].[SettingValues];
  ALTER TABLE [headless].[SettingValues] ALTER COLUMN [ProviderKey] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
  CREATE UNIQUE NONCLUSTERED INDEX [IX_SettingValues_Name_ProviderName_ProviderKey] ON [headless].[SettingValues] ([Name], [ProviderName], [ProviderKey]) WHERE [ProviderKey] IS NOT NULL;
  CREATE UNIQUE NONCLUSTERED INDEX [IX_SettingValues_Name_ProviderName_NullProviderKey] ON [headless].[SettingValues] ([Name], [ProviderName]) WHERE [ProviderKey] IS NULL;
  ALTER TABLE [headless].[SettingValueScopes] DROP CONSTRAINT [PK_SettingValueScopes];
  ALTER TABLE [headless].[SettingValueScopes] ALTER COLUMN [ProviderKey] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL;
  ALTER TABLE [headless].[SettingValueScopes] ADD CONSTRAINT [PK_SettingValueScopes] PRIMARY KEY NONCLUSTERED ([ProviderName], [ProviderKey]);
  ```

The lock table repeats `ProviderName` and `ProviderKey`. Widen both tables together: a write whose value does not fit the lock table fails. Stop the hosts while the SQL Server lock table has no primary key. Widen the column before, or together with, the code that writes longer values. Narrowing a column that holds longer values fails on both databases, so shorten the data first.

---

## Headless.Settings.Storage.EntityFramework

EF Core storage for setting values and definitions, in your own `DbContext`.

```bash
dotnet add package Headless.Settings.Storage.EntityFramework
```

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ConfigureHeadlessSettings(this);
    }
}

builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseNpgsql(connectionString));

builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

builder.Services.AddHeadlessSettings(setup =>
{
    setup.ConfigureStorage(storage => storage.Schema = "app_settings");
    setup.UseEntityFramework<AppDbContext>();
});
```

Then add an EF Core migration for the settings tables and apply it as you apply every migration. This provider writes no DDL. The model includes the [scope lock table](#concurrent-writes-to-one-scope), so an existing database needs a migration that creates it. The definitions table has a `Scope` column. The generated migration gives saved rows the default `3` (`User`), so each saved definition stays as wide as it was until the next seed run writes its scope.

If you use `HeadlessDbContext`, register a dispatcher with `builder.Services.AddHeadlessDbContextServices().AddDomainEvents();` so the save pipeline can dispatch lifecycle events for setting definitions and values. Without one, a host that defines settings does not start, because saving their definitions in the `seed` step would throw. A host that defines none, or sets `SettingManagementOptions.SaveStaticSettingsToDatabase` to `false`, may only read, so it starts, and its first write throws instead. A plain EF `DbContext` needs no dispatcher.

**Verify:** `dotnet app.dll check` passes. Without `ConfigureHeadlessSettings(this)`, it fails with `InvalidOperationException`: "the registered DbContext … does not contain …. Call `modelBuilder.ConfigureHeadlessSettings(this)` in your `OnModelCreating`." A scoped or transient context factory fails with `InvalidServiceLifetimeException`.

### Configuration

- Register a singleton `IDbContextFactory<TContext>`: `AddDbContextFactory<TContext>()` or `AddPooledDbContextFactory<TContext>()` for a plain `DbContext`, or `AddHeadlessDbContext<TContext>()` or `AddHeadlessDbContextPool<TContext>()` for a `HeadlessDbContext`. All four register a singleton factory by default.
- `modelBuilder.ConfigureHeadlessSettings(this)` reads `SettingsStorageOptions` from the context's service provider and picks the naming style from the database provider: snake_case on Npgsql, PascalCase elsewhere. When you already hold the options, call `ConfigureHeadlessSettings(options, HeadlessStorageNaming.ForProvider(Database.ProviderName))` (namespace `Headless.Hosting`).
- On SQL Server, `ConfigureHeadlessSettings(this)` sets `Latin1_General_100_BIN2` on `SettingValueRecord.Name`, `SettingValueRecord.ProviderName`, `SettingValueRecord.ProviderKey`, and `SettingDefinitionRecord.Name` so names and keys that differ in case or accent stay distinct. It sets the same collation on `SettingValueScope.ProviderName` and `SettingValueScope.ProviderKey`, so those scopes also have separate lock rows. If you pass `SettingsStorageOptions` directly or map the entities yourself, set those column collations with `UseCollation("Latin1_General_100_BIN2")`. Startup does not check the lock-row columns. Without the collation on the lock table, writes to scopes that differ only in case wait for each other.
- Startup throws `InvalidOperationException` if the SQL Server model gives any of those value or definition columns a different or unspecified collation. The validator also accepts a model default of `Latin1_General_100_BIN2` when the columns inherit it. The check reads EF metadata, so apply the migration to bring the database into line with the model.
- For an existing EF-managed SQL Server database, generate and apply a collation migration. In both migration directions, drop the index filtered by `ProviderKey IS NULL` before altering `ProviderKey`. Recreate the index afterward. EF Core only rebuilds indexes that list `ProviderKey` as a key or included column.
- `SettingsStorageOptions` defaults: `Schema = "headless"`, shared by every Headless feature (see [Shared connection and schema](sql.md#shared-connection-and-schema-for-storage-features)). Table names default by convention. See [Column lengths](#column-lengths).
- Identifier names are validated against cross-provider rules.

### Design and runtime behavior

- Reads use a fresh context from the factory, with `AsNoTracking()`.
- Writes commit through a fresh context the repository owns, so they do not join your outer transaction. To join, use [`unit.Settings`](#writing-settings-inside-a-unit-of-work).
- **`EnableRetryOnFailure`.** The store retries a transient fault as your context's strategy says, except a command that ran past its timeout: that exception reaches you after one attempt, although Npgsql calls it transient. Raise the command timeout if a settings read or write needs longer. Your own queries on the same context keep EF Core's behavior.
- **SQLite.** Run `PRAGMA journal_mode=WAL;` once on the database file. Without it, every write, including the definitions `seed` saves, waits for the reads in progress on the file. See [SQLite in the kit](sql.md#sqlite-in-the-kit).
- **Audit timestamps.** `HeadlessDbContext` stamps `CreatedAt` and `UpdatedAt` in its audit save-processor. A plain `DbContext` stamps them from `TimeProvider` on inserts and updates, and detached updates preserve the stored `CreatedAt` on both context types.
- Value uniqueness is a pair of filtered unique indexes: on (`Name`, `ProviderName`, `ProviderKey`) where the key is not null, and on (`Name`, `ProviderName`) where it is null. Global values (null key) stay unique on databases that treat nulls as distinct.

---

## Headless.Settings.Storage.PostgreSql

PostgreSQL storage for settings, with no EF Core dependency. `resources provision` creates its tables.

```bash
dotnet add package Headless.Settings.Storage.PostgreSql
```

```csharp
builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

builder.Services.AddPostgreSqlSql(connectionString);
builder.Services.AddHeadlessSettings(setup => setup.UsePostgreSql());

// Or give this feature its own connection and schema:
builder.Services.AddHeadlessSettings(setup =>
{
    setup.ConfigureStorage(storage => storage.Schema = "app_settings");
    setup.UsePostgreSql(connectionString);
});
```

**Verify:** `dotnet app.dll resources provision` creates the tables, and `resources verify` then passes. A host started without provisioning fails, naming the missing step (see [Resource provisioning](utilities.md#resource-provisioning)).

### Configuration

`UsePostgreSql()` binds `Headless:Settings:Storage:PostgreSql` when present and falls back to the connection registered by `AddPostgreSqlSql`, so one connection string serves every feature (see [Shared connection and schema](sql.md#shared-connection-and-schema-for-storage-features)). The other overloads take a connection string, an `IConfiguration` section, an `Action<PostgreSqlSettingsOptions>`, or an `Action<PostgreSqlSettingsOptions, IServiceProvider>`:

```csharp
builder.Services.AddHeadlessSettings(setup =>
{
    setup.UsePostgreSql(options =>
    {
        options.ConnectionString = connectionString;
        options.CommandTimeout = TimeSpan.FromSeconds(60);
    });
});
```

| Option | Default | Description |
| --- | --- | --- |
| `ConnectionString` | `""` | PostgreSQL connection string. Required unless `DataSource` is set |
| `DataSource` | `null` | Caller-owned `NpgsqlDataSource` (not disposed by Headless). Takes precedence over `ConnectionString`; inherited by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source |
| `CommandTimeout` | 30 seconds | Timeout for each command, rounded up to whole seconds |

Set schema and table names through `setup.ConfigureStorage(...)`.

### Design and runtime behavior

- The schema is four steps, `Settings/1` (tables), `Settings/2` (indexes), `Settings/3` (scope lock table), and `Settings/4` (the scope of each definition), that `resources provision` applies through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts). Names are snake_case.
- A host start only verifies the steps and fails fast when one is missing.
- A direct call to this provider's value repository bypasses the value cache. Write through `ISettingManager` or `unit.Settings`.

---

## Headless.Settings.Storage.SqlServer

SQL Server storage for settings, with no EF Core dependency. `resources provision` creates its tables.

```bash
dotnet add package Headless.Settings.Storage.SqlServer
```

```csharp
builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("localhost:6379"));
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

builder.Services.AddSqlServerSql(connectionString);
builder.Services.AddHeadlessSettings(setup => setup.UseSqlServer());

// Or give this feature its own connection and schema:
builder.Services.AddHeadlessSettings(setup =>
{
    setup.ConfigureStorage(storage => storage.Schema = "app_settings");
    setup.UseSqlServer(connectionString);
});
```

**Verify:** `dotnet app.dll resources provision` creates the tables, and `resources verify` then passes. A host started without provisioning fails, naming the missing step.

### Configuration

`UseSqlServer()` binds `Headless:Settings:Storage:SqlServer` when present and falls back to the connection registered by `AddSqlServerSql`. The other overloads take a connection string, an `IConfiguration` section, an `Action<SqlServerSettingsOptions>`, or an `Action<SqlServerSettingsOptions, IServiceProvider>`:

```csharp
builder.Services.AddHeadlessSettings(setup =>
{
    setup.UseSqlServer(options =>
    {
        options.ConnectionString = connectionString;
        options.CommandTimeout = TimeSpan.FromSeconds(60);
    });
});
```

| Option | Default | Description |
| --- | --- | --- |
| `ConnectionString` | `""` | SQL Server connection string. Required |
| `CommandTimeout` | 30 seconds | Timeout for each command, rounded up to whole seconds |

Set schema and table names through `setup.ConfigureStorage(...)`.

### Design and runtime behavior

- The schema is six steps, `Settings/1` (tables), `Settings/2` (indexes), `Settings/3` (ordinal provider key collation, which rebuilds the value indexes), `Settings/4` (scope lock table), `Settings/5` (ordinal setting and provider names, which rebuilds the indexes and the scope table's primary key), and `Settings/6` (the scope of each definition), that `resources provision` applies. Names are PascalCase.
- A host start only verifies the steps and fails fast when one is missing.
- SQL Server ignores trailing spaces when it compares keys. The store refuses such keys on every provider, so a value never resolves differently between PostgreSQL and SQL Server.
- A direct call to this provider's value repository bypasses the value cache. Write through `ISettingManager` or `unit.Settings`.

---

## Headless.Settings.Testing

Test doubles for settings.

```bash
dotnet add package Headless.Settings.Testing
```

```csharp
var snapshot = new TestSettingsSnapshot<RateLimitPolicy>(new RateLimitPolicy(PermitLimit: 10));

// Replace the snapshot the application registered with AddSettingsSnapshot<RateLimitPolicy>.
builder.Services.RemoveAll<ISettingsSnapshot<RateLimitPolicy>>();
builder.Services.AddSingleton<ISettingsSnapshot<RateLimitPolicy>>(snapshot);

// Simulate an operator changing the setting.
snapshot.Set(new RateLimitPolicy(PermitLimit: 20));
```

**Verify:** the code under test reads `PermitLimit` 20 after `snapshot.Set`, and `snapshot.Revision` is `2`.

### Design and runtime behavior

- `new TestSettingsSnapshot<T>()` starts unloaded: `TryGetCurrent` returns `false` and `Revision` is `0`. `new TestSettingsSnapshot<T>(value)` starts loaded at revision `1`.
- `Set(value)` publishes the value, moves `Revision` by one, calls each `OnChange` listener with the new value and revision, and returns the new revision. Every call counts as a change, including one with an equal value.
- `GetAsync` throws `InvalidOperationException` before a value is set, where the real snapshot waits for its first load. A test that forgot to set a value fails at once instead of hanging.
- A listener exception propagates from `Set` as an `AggregateException` after every listener ran, where the real snapshot logs it.
