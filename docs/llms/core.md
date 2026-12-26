---
domain: Core
packages: Checks, Domain
---

# Core

> Guard clauses, the generated application module, DDD building blocks (entities, aggregates, value objects, auditing), and in-process domain events.

## Orientation

- **`Headless.Checks`**: guard clauses. `Argument` validates method arguments and throws the BCL argument exceptions. `Ensure` asserts object state and throws `InvalidOperationException` or `ObjectDisposedException`.
- **Generated module.** The build writes one `AppModule` per project from the classes that declare its features, and `services.AddModule<AppModule>()` registers them all. See [Generated module](#generated-module).
- **Build rules.** `Headless.Checks` also carries the framework's own analyzers. A project that references any package that depends on it, directly or not, gets them with no setup. See [Build rules](#build-rules).
- **`Headless.Domain`**: DDD base types and contracts: `Entity<TId>`, `AggregateRoot<TId>`, `ValueObject<TSelf>`, the audit interfaces and audited bases, `IHasConcurrencyStamp`, `IMultiTenant`, and the event contracts. An aggregate raises in-process domain events through `AddDomainEvent` and distributed integration events through `AddIntegrationEvent`. To run in-process handlers, register the DI-backed `IDomainEventDispatcher` with `AddHeadlessDomainEventDispatcher()` and implement `IDomainEventHandler<TPayload>`.
- **Who dispatches events.** With `HeadlessDbContext`, `.AddDomainEvents()` dispatches domain events inside the save transaction, and `.AddIntegrationEventOutbox()` (`Headless.EntityFramework.Messaging`) writes integration events to the outbox. See [ORM](orm.md#headlessentityframework).
- Strongly typed IDs (`UserId`, `AccountId`) and the result type (`Result<T>` with `Error`) ship in `Headless.Primitives`; see [extensions.md](extensions.md#headlessprimitives). The ambient-context contracts (`ICurrentUser`, `ICurrentLocale`, host identity) ship in `Headless.Context.Abstractions`; see [context.md](context.md).

## Agent Rules

- When the build reports `HF3006`, declare the key in a `static readonly` field. Call `FromRuntimeName` only for a name that comes from data, never to get past the error. A `CacheEntry` or `LockKey` has no such call: give the part that varies as its key.
- Add each project's generated `AppModule` once, with `services.AddModule<Orders.AppModule>()`, instead of registering its classes by hand or scanning assemblies. Never implement `IModule` yourself.
- When the build reports `HF3001` or `HF3002`, handle the failure: return the result, check it, or throw its error. Write `_ =` only where a lost failure does not matter, never to get past the error.
- Inherit `Entity<TId>` for entities, `AggregateRoot<TId>` for aggregate roots, and `ValueObject<TSelf>` for value objects.
- Raise events from the aggregate's own methods: `AddDomainEvent(payload)` for in-process handlers, `AddIntegrationEvent(payload)` for other services. Both are `protected`, so code outside the aggregate cannot raise them.
- Treat an event payload as immutable after you raise it. The framework does not copy it.
- To dispatch a domain event yourself, capture it first: `dispatcher.DispatchAsync(EventContext.Capture(payload), ct)`. `IDomainEventDispatcher` has no synchronous `Publish` and no overload that takes a bare payload.
- Inherit an audited base (`AuditedEntity`, `AuditedAggregateRoot`, `SoftDeletableEntity`, `SoftDeletableAggregateRoot`) instead of re-declaring the audit properties. When you implement the audit interfaces by hand, give each property a `private` setter on the entity class itself, or a `protected` setter on a base class you write: the save pipeline cannot see a `private` setter declared on a base class.
- Soft delete is the only lifecycle state the framework audits and filters. Model other states, such as suspension or blocking, as your own properties and filter them with explicit query predicates.
- Read `IsDeleted` for the current deletion state, not `DeletedAt` or `RestoredAt`: each pair keeps the most recent transition of its kind.

---

## Headless.Checks

Guard clauses for argument validation and state assertions in application code, and the generated module that registers what a project declares.

### Setup

```bash
dotnet add package Headless.Checks
```

```csharp
using Headless.Checks;

public sealed class UserService
{
    private bool _initialized;
    private bool _disposed;

    public void CreateUser(string name, int age, List<string> roles)
    {
        Argument.IsNotNullOrEmpty(name);
        Argument.IsPositive(age);
        Argument.IsNotNullOrEmpty(roles);
        Argument.HasNoNulls(roles);

        Ensure.True(_initialized, "Service must be initialized.");
        Ensure.NotDisposed(_disposed, this);
    }
}
```

**Verify:** no startup signal. In a unit test, assert that `CreateUser(null!, 1, [])` throws `ArgumentNullException` whose `ParamName` is `name`.

### API

Every `Argument` method captures the argument expression as `paramName` through `[CallerArgumentExpression]`, and most return the validated value, so `_name = Argument.IsNotNull(name);` works. A null argument throws `ArgumentNullException`, an out-of-range number, length, or count throws `ArgumentOutOfRangeException`, and any other failed check throws `ArgumentException`.

| Method | Checks |
| --- | --- |
| `IsNotNull`, `IsNotNullOrEmpty` (string or collection), `IsNotNullOrWhiteSpace` | Presence. |
| `IsNotEmpty(Guid)` | Rejects `Guid.Empty`. The `Guid?` overload lets `null` pass. |
| `IsPositive`, `IsNegative`, `IsPositiveOrZero`, `IsNegativeOrZero`, `IsZero`, `IsNotZero` | Sign. `INumber<T>`, nullable, and `TimeSpan` overloads. |
| `IsEqualTo`, `IsNotEqualTo` | Value equality, with an optional `IEqualityComparer<T>`. Use `IsReferenceEqualTo` and `IsReferenceNotEqualTo` for identity. |
| `IsCloseTo`, `IsNotCloseTo` | Tolerance comparison for `INumber<T>`. Use it instead of `IsEqualTo` for `float` and `double`. `int`, `long`, and `nint` also take an unsigned `delta`, which cannot overflow. |
| `IsBitwiseEqualTo` | Raw-byte equality for `unmanaged` types. It tells `+0.0` from `-0.0` and matches identical NaN payloads. |
| `IsOneOf`, `IsInEnum` | Membership in a set or a defined enum value. |
| `HasNoNulls`, `HasNoDuplicates` | Collection elements. `HasNoDuplicates` takes an optional `IEqualityComparer<T>`. |
| `HasLength`, `HasMinLength`, `HasMaxLength`, `HasLengthBetween`, `HasLengthGreaterThan`, `HasLengthLessThan`, `HasLengthNotEqualTo` | String length. |
| `HasCount`, `HasMinCount`, `HasMaxCount`, `HasCountBetween` | Item count, on `IReadOnlyCollection<T>` and `IEnumerable<T>`. |
| `StartsWith`, `EndsWith`, `Contains` | String content. The default comparison is `StringComparison.Ordinal`. |
| `IsPortableKey` | Rejects key text some storage provider would not keep unchanged: surrounding white space, a NUL character (PostgreSQL cannot store it), or an unpaired UTF-16 surrogate (Npgsql refuses it, and SQL Server stores it as U+FFFD, merging distinct keys). Case, accents, other control characters, and surrogate pairs pass. `null` and empty pass. Use it for key text stored on more than one provider. |
| `HasNoSurroundingWhiteSpace` | Rejects a value that starts or ends with white space. `null` and empty pass. Use it on strings stored as keys: SQL Server ignores trailing spaces in comparisons and unique indexes under every collation, so `"acme"` and `"acme "` are one key there and two on PostgreSQL. |
| `IsInRangeFor` | An index against a count, collection, or span. |
| `FileExists`, `DirectoryExists` | A path on disk. |
| `Matches` | A string against a regex. |
| `IsTrue`, `IsFalse` | A custom precondition. |

`Ensure` asserts state, not arguments:

| Method | Throws |
| --- | --- |
| `Ensure.True(condition, message)`, `Ensure.False(...)` | `InvalidOperationException` |
| `Ensure.NotNull(value)` | `InvalidOperationException`. Returns the value. |
| `Ensure.NotDisposed(disposed, this)` | `ObjectDisposedException` |

### Generated module

The build writes one class per project, `<AssemblyName>.AppModule`. It registers every class of that project that has one of these roles:

| A class that implements | Guide |
| --- | --- |
| `IEndpointGroup` | [Endpoint groups](api/minimal-api.md#endpoint-groups) |
| `IRequestHandler<TRequest>`, `IRequestHandler<TRequest, TResponse>` | [Mediator](mediator.md#headlessmediator) |
| `IJob` or `IJob<TArgs>`, with `[Job]` | [Jobs](jobs/declaring.md#register-jobs) |
| `IConsume<T>`, `IConsumeBatch<T>`, or `IRespond<TRequest, TResponse>`, with `[BusConsumer]` or `[QueueConsumer]` | [Message consumers](messaging/consumers.md#modules-and-registration) |

Add the module of each such project once, before the application is built:

```csharp
using Headless.Hosting;

builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddModule<Orders.Application.AppModule>();
```

- **The call never changes.** The next build adds a new class to the module of its project. Nothing scans assemblies at startup.
- **A project with no such class has no `AppModule`**, so naming it does not compile. Write the class first.
- **Adding a module twice registers it once per service collection**, so a library may add its own module in its setup method.
- **The namespace is the assembly name**, not the root namespace, with characters a namespace cannot hold replaced: `Orders-Api` gives `Orders_Api.AppModule`. Write it in the call when several projects of an application have a module: after `using Orders.Application;`, a bare `AppModule` is the module of that project.
- **`GenerateHeadlessAppModule`** in a project file says what the build writes:

  | Value | Module |
  | --- | --- |
  | `true`, the default | `public`, so a host adds the module of another project. |
  | `internal` | `internal`. Only the project itself can name it. |
  | `false` | None, and no rule about what a module registers. |

- **A library that other teams or applications install sets `internal`** and adds its module in its own setup method. An application imports the library's namespace to call that method. With a public module, a bare `AddModule<AppModule>()` there can bind to the library's module, and the application's own classes are missing with no error. With an internal one it binds to the application's module or does not compile. The setup method calls `services.AddModule<AppModule>()`. Where the host chooses which features run, it records only those: `services.ConfigureJobs(jobs => jobs.AddModule<AppModule>())` records the jobs alone, and `services.ConfigureMessaging(messaging => messaging.AddModule<AppModule>())` the [consumers alone](messaging/consumers.md#optional-consumers).
- The `ModuleManifest` and `ModuleFact` attributes the build adds to the assembly are for build tools. The running application never reads them.

A mistake here shows in the build: [HA001](diagnostics.md#ha001) reports a type that already has the name `AppModule`, [HA002](diagnostics.md#ha002) a constructor that takes a type the build cannot find, and [HA007](diagnostics.md#ha007) a value of `GenerateHeadlessAppModule` that means nothing.

**Verify:** build the project, then name `<AssemblyName>.AppModule` in the host. It compiles when the build found at least one class.

### Build rules

The package adds analyzers to every C# project that reaches it, through any number of packages, once each. All of them report errors. [Headless diagnostics](diagnostics.md) explains each rule, what it cannot see, and how to change its severity:

- [HE004](diagnostics.md#he004): a Minimal API handler returns a raw `Result`.
- [HE006](diagnostics.md#he006) and [HE007](diagnostics.md#he007): an endpoint group is mapped by hand, or under a condition that does not leave it out.
- [HF3001](diagnostics.md#hf3001) and [HF3002](diagnostics.md#hf3002): a result or a send response that nobody reads.
- [HF3003](diagnostics.md#hf3003): a unit-of-work block returns a type that hides its error.
- [HF3004](diagnostics.md#hf3004), [HF3005](diagnostics.md#hf3005), and [HF3006](diagnostics.md#hf3006): a cache key, lock resource, or definition key that is not declared once.

**Verify:** in a project that references `Headless.Primitives`, write `Result.Failure(Error.Conflict("app:probe", "Probe"));` as a statement. The build fails with HF3001.

### Configuration

None.

### Design and runtime behavior

- `Ensure.True` and `Argument.IsTrue` accept an interpolated-string message (`$"At most {_max} pending orders."`) and format it only when the check fails, so a passing check allocates no string. The message uses the invariant culture. A string literal or `string` variable binds to the plain `string?` overload.
- The methods support nullable values, `Span<T>`, `ReadOnlySpan<T>`, collections, and strings.

## Headless.Domain

DDD base types and contracts: entities, aggregate roots, value objects, auditing, concurrency, tenancy, event emission, and the in-process domain event dispatcher.

### Setup

```bash
dotnet add package Headless.Domain
```

```csharp
using Headless.Domain;

public sealed class Order : AggregateRoot<Guid>, ICreateAudit
{
    public required string CustomerName { get; init; }
    public decimal Total { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void Complete()
    {
        AddDomainEvent(new OrderCompletedEvent(Id));
    }
}

public sealed record OrderCompletedEvent(Guid OrderId);
```

**Verify:** no startup signal. In a unit test, call `order.Complete()` and assert that `order.GetDomainEvents()` holds one `EventContext<object>` whose `Payload` is the `OrderCompletedEvent`.

### API

- **Entities.** `Entity<TId>` compares by type and ID. `AggregateRoot<TId>` adds the event buffers and implements both `IDomainEventEmitter` and `IIntegrationEventEmitter`.
- **Value objects.** `ValueObject<TSelf>` compares on the components you name. Override `EqualityComponentsEqual` and `BuildHashCode`.
- **Audit interfaces.** `ICreateAudit`, `IUpdateAudit`, and `IDeleteAudit`, each in three arities: timestamps only (`CreatedAt`, `UpdatedAt`, `DeletedAt`, `RestoredAt`, `IsDeleted`); `<TAccountId>`, which adds the actor IDs (`CreatedById` and the rest); and `<TAccountId, TAccount>`, which adds the actor navigations plus `Update` on `IUpdateAudit` and `Delete` and `Restore` on `IDeleteAudit`.
- **Audited bases.** Each base exists over `Entity<TId>` and over `AggregateRoot<TId>`, in `<TId>`, `<TId, TAccountId>`, and `<TId, TAccountId, TAccount>` forms, with `protected` setters. Only the last form has the public transition methods.

  | Base | Capabilities |
  | --- | --- |
  | `AuditedEntity<…>`, `AuditedAggregateRoot<…>` | create, update |
  | `SoftDeletableEntity<…>`, `SoftDeletableAggregateRoot<…>` | create, update, soft delete |

  A create-only entity implements `ICreateAudit<…>` directly.
- **Concurrency and tenancy.** `IHasConcurrencyStamp` marks an entity for optimistic concurrency. `IMultiTenant` marks a tenant-owned entity.
- **Events.** `EventContext<TPayload>`, `EventContext.Capture`, `EventEmissionScope`, `EventEmissionContext`, `EventBuffer`, `IDomainEventEmitter`, `IIntegrationEventEmitter`, `IDomainEventHandler<TPayload>`, `DomainEventHandlerOrderAttribute`, and the entity event payloads `EntityCreatedEventData`, `EntityUpdatedEventData`, and `EntityDeletedEventData`.

### Auditing

The `HeadlessDbContext` save pipeline stamps the audit fields. It also stamps the matching `*ById` from `ICurrentUser` when `TAccountId` is `UserId` or `AccountId`:

- Every modified save stamps `UpdatedAt` and `UpdatedById` with the current time and actor.
- `IsDeleted` changing from `false` to `true` stamps `DeletedAt` and `DeletedById`. Changing from `true` to `false` stamps `RestoredAt` and `RestoredById`.
- Each pair holds the most recent transition of its kind. A restore keeps the deletion pair as history, and a later delete keeps the restore pair.
- A non-null value that the save already set explicitly wins over the stamp.
- A delete or restore with no actor records a `null` actor ID, never the previous transition's actor. "No actor" means none was passed to the transition method and none resolved from `ICurrentUser`. The transition methods write `byId` and `by` exactly as given, `null` included.
- A modified save with no resolved current user records a `null` `UpdatedById` and clears a loaded `UpdatedBy`. To record a known actor in an anonymous flow, call `Update(now, byId, by)` in the same save; that value wins.

The entity changes `IsDeleted` through its own behavior:

```csharp
using Headless.Domain;
using Headless.Primitives;

public sealed class Invoice : SoftDeletableAggregateRoot<Guid, UserId>
{
    public required string Number { get; init; }

    public void Void() => IsDeleted = true;
}
```

On the `<TId, TAccountId, TAccount>` form, `Update`, `Delete`, and `Restore` record the given time and actor. `Delete` and `Restore` do nothing when the entity is already in the target state. Call `Update` only when the recorded time or actor must differ from the pipeline's clock and current user, because the pipeline already stamps every modified save.

The default not-deleted query filter hides soft-deleted rows. To load one, for example to restore it, query with `IgnoreNotDeletedFilter()` ([ORM](orm.md#global-query-filters)).

### Value objects

```csharp
using Headless.Domain;

public sealed class Address : ValueObject<Address>
{
    public required string Street { get; init; }
    public required string City { get; init; }

    protected override bool EqualityComponentsEqual(Address other) =>
        string.Equals(Street, other.Street, StringComparison.Ordinal)
        && string.Equals(City, other.City, StringComparison.Ordinal);

    protected override void BuildHashCode(ref HashCode hash)
    {
        hash.Add(Street, StringComparer.Ordinal);
        hash.Add(City, StringComparer.Ordinal);
    }
}
```

### Events

An event payload is any reference type; no marker interface is required. Each raise captures an immutable `EventContext<TPayload>` with `Payload`, `EventId`, `CorrelationId` (the root of the chain), `CausationId` (the immediate cause), and `TenantId`. Raising the same payload object twice records two occurrences with different `EventId` values.

- **Correlation and tenant capture.** At an application or subsystem boundary, call `using var scope = EventEmissionScope.Begin(new EventEmissionContext(correlationId, causationId, tenantId));`. Events raised inside the scope take its lineage and tenant verbatim, including `null` for an explicit system scope. The scope flows across `await` and isolates parallel async flows. Without an `EventEmissionScope`, an event raised inside a job run or a message consume takes that work's correlation, with the job run or received message as its cause (`CausalScope`); elsewhere it roots its correlation at its own new ID. Without an `EventEmissionScope`, `AggregateRoot` and `new EventBuffer(this)` prefer the entity's own non-empty `IMultiTenant.TenantId`, else `EventContext.Capture` reads the ambient tenant from `AsyncLocalCurrentTenantAccessor.Instance` (the backing slot of the framework's default `CurrentTenant`). A host with a custom `ICurrentTenant` that does not write to `AsyncLocalCurrentTenantAccessor.Instance` either sets `IMultiTenant.TenantId` on the entity or opens `EventEmissionScope.Begin(...)`. `Activity` tracing never supplies the correlation.
- **Disposal order does not matter.** Disposing an outer scope first leaves the inner one current, and disposing a scope ends it in every task it started. `Dispose` never throws.
- **Forward an existing occurrence, not its payload.** Passing an existing `EventContext<TPayload>` to `AddDomainEvent(context)` or `AddIntegrationEvent(context)` keeps its identity and lineage. Passing only its payload raises a new occurrence. Outside an aggregate, create an occurrence with `EventContext.Capture(payload)`.
- **Reading and clearing.** `GetDomainEvents()` and `GetIntegrationEvents()` return `IReadOnlyList<EventContext<object>>`, so one aggregate can hold several payload types. `ClearDomainEvents(savedBatch)` removes only the occurrences in that batch, by `EventId`. The parameterless `ClearDomainEvents()` discards the whole pending buffer. The integration methods behave the same.

To emit events from an entity that does not inherit `AggregateRoot`, implement the emitter interface over an `EventBuffer`. Pass `this` (`new EventBuffer(this)`) on an `IMultiTenant` entity so its own `TenantId` takes precedence over the ambient tenant when no `EventEmissionScope` is open. `EventBuffer` keeps events in memory with the same occurrence rules. The entity must still implement `IIntegrationEventEmitter` or `IDomainEventEmitter`, because the save pipeline collects events through those interfaces. Keep one buffer per entity and event kind. A buffer is not thread-safe.

```csharp
using Headless.Domain;

public sealed class Account : IIntegrationEventEmitter
{
    private readonly EventBuffer _events = new();

    public void AddIntegrationEvent(object payload) => _events.Add(payload);

    public void AddIntegrationEvent<TPayload>(EventContext<TPayload> context)
        where TPayload : class => _events.Add(context);

    public IReadOnlyList<EventContext<object>> GetIntegrationEvents() => _events.Snapshot();

    public void ClearIntegrationEvents() => _events.Clear();

    public void ClearIntegrationEvents(IReadOnlyList<EventContext<object>> occurrences) => _events.Clear(occurrences);
}
```

### Dispatching domain events

`AddHeadlessDomainEventDispatcher()` registers the DI-backed `IDomainEventDispatcher` for in-process handlers. `HeadlessDbContext`'s `.AddDomainEvents()` calls it for you.

```csharp
using Headless.Domain;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessDomainEventDispatcher();
builder.Services.AddScoped<IDomainEventHandler<OrderCreatedEvent>, OrderCreatedHandler>();
builder.Services.AddScoped<IDomainEventHandler<OrderCreatedEvent>, AuditHandler>();

public sealed record OrderCreatedEvent(Guid OrderId);

public sealed class OrderCreatedHandler : IDomainEventHandler<OrderCreatedEvent>
{
    public ValueTask HandleAsync(EventContext<OrderCreatedEvent> context, CancellationToken cancellationToken = default)
    {
        // Change local state in the same transaction. Send external effects through an outbox.
        return ValueTask.CompletedTask;
    }
}

[DomainEventHandlerOrder(-1)] // runs before handlers with the default order 0
public sealed class AuditHandler : IDomainEventHandler<OrderCreatedEvent>
{
    public ValueTask HandleAsync(EventContext<OrderCreatedEvent> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
```

To dispatch outside the EF save pipeline, capture the event and pass the envelope:

```csharp
using Headless.Domain;

public sealed class OrderNotifier(IDomainEventDispatcher dispatcher)
{
    public async Task NotifyCreatedAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var context = EventContext.Capture(new OrderCreatedEvent(orderId));
        await dispatcher.DispatchAsync(context, cancellationToken);
    }
}
```

**Verify:** resolve `IDomainEventDispatcher` from a scope and dispatch a captured event in a test; assert the handler ran. With `HeadlessDbContext` and `.AddDomainEvents()`, assert the handler ran after `SaveChangesAsync`.

- **Scoped.** `AddHeadlessDomainEventDispatcher()` registers `IDomainEventDispatcher` as scoped, and only when none is registered. Handlers resolve from the caller's scope on every dispatch, so inside a unit of work they share its scoped services, the `DbContext` included.
- **Exact payload type.** Dispatch resolves `IDomainEventHandler<T>` for the exact runtime payload type. A handler for a base class or interface of the payload does not run. A value-type payload throws `ArgumentException`.
- **Order.** Handlers run one at a time, in ascending `DomainEventHandlerOrder` (default `0`). Handlers with equal order run in registration order.
- **Lineage.** Each handler receives the same immutable `EventContext<TPayload>`. Events a handler raises take that event as their `CausationId` and keep its `CorrelationId` and `TenantId`.
- **Exceptions.** A failing handler does not stop the others. After all handlers run, one failure is rethrown as the original exception, and two or more are thrown as one `AggregateException`.
- **Cancellation.** The dispatcher checks the token before each handler. When it is cancelled, the exceptions collected so far are thrown in place of `OperationCanceledException`; with none, it throws `OperationCanceledException`.
- **Async only.** There is no synchronous dispatch, because blocking on async handlers can deadlock under a synchronization context.

### Configuration

None. The package has no options and registers nothing until you call `AddHeadlessDomainEventDispatcher()`.

### Design and runtime behavior

- `Headless.Domain` has no event store, stream version, replay, or durable event registry, and it does not depend on Messaging, Jobs, or persistence.
- Integration events reach other services only through the outbox bridge in `Headless.EntityFramework.Messaging` ([ORM](orm.md#headlessentityframeworkmessaging)). Without it, `AddIntegrationEvent` only fills the in-memory buffer.
