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
- **`Headless.Domain`**: DDD base types and contracts: `Entity<TId>`, `AggregateRoot<TId>`, `ValueObject<TSelf>`, the audit interfaces and audited bases, `IHasConcurrencyStamp`, `IMultiTenant`, and the event contracts. An aggregate raises in-process domain events through `AddDomainEvent` and distributed integration events through `AddIntegrationEvent`. To handle one in process, implement `IDomainEventHandler<TPayload>`; the project's [generated module](#generated-module) registers the class and the `IDomainEventDispatcher` that runs it.
- **Who dispatches events.** With `HeadlessDbContext`, `.AddDomainEvents()` dispatches domain events inside the save transaction, and `.AddIntegrationEventOutbox()` (`Headless.EntityFramework.Messaging`) writes integration events to the outbox. See [ORM](orm.md#headlessentityframework).
- Strongly typed IDs (`UserId`, `AccountId`) and the result type (`Result<T>` with `Error`) ship in `Headless.Primitives`; see [extensions.md](extensions.md#headlessprimitives). The ambient-context contracts (`ICurrentUser`, `ICurrentLocale`, host identity) ship in `Headless.Context.Abstractions`; see [context.md](context.md).

## Agent Rules

- When the build reports `HF3006`, declare the key in a `static readonly` field. Call `FromRuntimeName` only for a name that comes from data, never to get past the error. A message topic has the same call: `SignalTopic.FromRuntimeName<T>(name)` or `CommittedTopic.FromRuntimeName<T>(name)`. A `CacheEntry` or `LockKey` has none: give the part that varies as its key.
- Add each project's generated `AppModule` once, with `services.AddModule<Orders.AppModule>()`, instead of registering its classes by hand or scanning assemblies. Never implement `IModule` yourself.
- When the build says that `AppMap.txt` is not what a host declares, read the lines it lists. Run the command it names only if you meant each change. Never edit the file by hand. See [App map](#app-map).
- When the build reports `HF3001`, handle the returned value: return the result, check the outcome, throw its error, or assign the returned query. Write `_ =` only where dropping the value is intentional, never to get past the error.
- Inherit `Entity<TId>` for entities, `AggregateRoot<TId>` for aggregate roots, and `ValueObject<TSelf>` for value objects.
- Raise events from the aggregate's own methods: `AddDomainEvent(payload)` for in-process handlers, `AddIntegrationEvent(payload)` for other services. Both are `protected`, so code outside the aggregate cannot raise them.
- Treat an event payload as immutable after you raise it. The framework does not copy it.
- Do not register a domain event handler with `AddScoped<IDomainEventHandler<TPayload>, THandler>()`. The project's `AppModule` registers it. A project without a module calls `AddDomainEventHandler<TPayload, THandler>()`.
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
| `IDomainEventHandler<TPayload>` | [Dispatching domain events](#dispatching-domain-events) |
| FluentValidation's `IValidator<T>` | [Validators and definition providers](#validators-and-definition-providers) |
| `IPermissionDefinitionProvider`, `ISettingDefinitionProvider`, `IFeatureDefinitionProvider` | [Validators and definition providers](#validators-and-definition-providers) |
| None of these, but a class with a role takes it in its constructor | [Classes that your features need](#classes-that-your-features-need) |

It also passes on each permission, setting, and feature key that the project declares. See [Keys that nothing defines](#keys-that-nothing-defines).

Add the module of each such project once, before the application is built:

```csharp
using Headless.Hosting;

builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddModule<Orders.Application.AppModule>();
```

- **The call never changes.** The next build adds a new class to the module of its project. Nothing scans assemblies at startup.
- **A project with no such class and no such key has no `AppModule`**, so naming it does not compile. Write the class or the key first.
- **Adding a module twice registers it once per service collection**, so a library may add its own module in its setup method.
- **The namespace is the assembly name**, not the root namespace, with characters a namespace cannot hold replaced: `Orders-Api` gives `Orders_Api.AppModule`. Write it in the call when several projects of an application have a module: after `using Orders.Application;`, a bare `AppModule` is the module of that project.
- **`GenerateHeadlessAppModule`** in a project file says what the build writes:

  | Value | Module |
  | --- | --- |
  | `true`, the default | `public`, so a host adds the module of another project. |
  | `internal` | `internal`. Only the project itself can name it. |
  | `false` | None, and no rule about what a module registers. The [host checks](#host-checks) still see what the project adds, sends, and handles. |

- **A library that other teams or applications install sets `internal`** and adds its module in its own setup method. An application imports the library's namespace to call that method. With a public module, a bare `AddModule<AppModule>()` there can bind to the library's module, and the application's own classes are missing with no error. With an internal one it binds to the application's module or does not compile. The setup method calls `services.AddModule<AppModule>()`. Where the host chooses which features run, it records only those: `services.ConfigureJobs(jobs => jobs.AddModule<AppModule>())` records the jobs alone, and `services.ConfigureMessaging(messaging => messaging.AddModule<AppModule>())` the [consumers alone](messaging/consumers.md#optional-consumers).
- The `ModuleManifest`, `ModuleFact`, `ModuleFacts`, and `ModuleFactPairs` attributes the build adds to the assembly are for build tools: the [host checks](#host-checks) and the [app map](#app-map). The running application never reads them.

A mistake here shows in the build: [HA001](diagnostics.md#ha001) reports a type that already has the name `AppModule`, [HA002](diagnostics.md#ha002) a constructor that takes a type the build cannot find, and [HA007](diagnostics.md#ha007) a value of `GenerateHeadlessAppModule` that means nothing. [HA018](diagnostics.md#ha018) and [HA019](diagnostics.md#ha019) name a class that the module leaves to you. What only the host can see, such as a module that nobody adds, is a [host check](#host-checks).

**Verify:** build the project, then name `<AssemblyName>.AppModule` in the host. It compiles when the build found at least one class or key.

### Host checks

The build of the host reads what every referenced project declares, and fails on a mistake that no single project can see:

| Rule | Reports |
| --- | --- |
| [HA020](diagnostics.md#ha020), error | One job, message consumer, or request that two projects own. |
| [HA021](diagnostics.md#ha021), error | A referenced module that nobody adds. A module that holds only keys or topics counts when the host references a package that uses them. |
| [HA022](diagnostics.md#ha022), error | A request that a project sends and no project handles. |
| [HA023](diagnostics.md#ha023), warning | A reference whose facts this build cannot read, because its Headless packages have another version. |
| [HA024](diagnostics.md#ha024), warning | An exemption that excuses nothing. |
| [HA033](diagnostics.md#ha033), error | Two different topics for one message type, in two projects. |
| [HA034](diagnostics.md#ha034), warning | A topic whose message nothing in the host consumes. |
| [HA035](diagnostics.md#ha035), error | A consumer of a message that has no topic. |

- **They run in an executable that puts modules together**, itself or through a project it references, such as an infrastructure project with the `AddModule` calls. An application that calls `UseHeadless()` and adds no module gets HA021 alone, so a host that lost its only `AddModule` line fails the build. A library is never checked, because it is one part of a host it cannot see. Neither is a test project, which adds only what it tests, nor a worker, a migration tool, or a console tool that adds no module and does not call `UseHeadless()`.
- **An `AddModule` counts wherever it is written**: in the host, in a setup method of another project, inside an `if`, or as a type argument of a wrapper of your own, such as `AddFeature<Orders.Application.AppModule>()`. So every module that a generic call names counts, and so does `AddModule` on the jobs or messaging builder, which adds only that part of the module.
- **To leave something out on purpose, exempt it by name, with the reason.** The message ends with the line to paste, in any file of the host. The rule stays on for everything else:

  ```csharp
  using Headless.Hosting;

  [assembly: HostCheckExemption("HA021", typeof(Reports.AppModule), "The reports worker runs it.")]
  [assembly: HostCheckExemption("HA020", "orders.clean-up", "The host adds one of the two modules, by region.")]
  ```

  A type takes `typeof`. The identity of a job or a consumer, and a type the host cannot name, takes a string.
- **They read declarations, not the running application.** A handler that an assembly scan registers, or a module that a plugin loader adds, is out of sight: exempt it.

**Verify:** delete one `AddModule` line and build the host. The build fails with HA021 and names the module.

### App map

`AppMap.txt` is a file you commit beside the project file of a host. It lists what the host and every project it references declare, one line for each declaration, so a new consumer or a renamed job is a changed line in the review:

```text
Orders.Application
  bus consumer "orders.on-placed": Orders.Application.OnOrderPlaced for Orders.Contracts.OrderPlaced
  job "orders.sweep": Orders.Application.SweepOrders
  permission "Orders.Edit": Orders.Application.OrderPermissions
  request handler: Orders.Application.PlaceOrderHandler for Orders.Application.PlaceOrder, returns System.Guid

Orders.Contracts
  committed topic "orders.placed": Orders.Contracts.OrderTopics.Placed for Orders.Contracts.OrderPlaced

Shop.Api
  adds module: Orders.Application.AppModule
  adds module: Orders.Contracts.AppModule
```

Create the file, and update it after a change you meant:

```bash
dotnet build src/Shop.Api/Shop.Api.csproj -p:UpdateAppMap=true
```

- **Every later build compares the file with the code** and fails when they differ. The error lists the lines and the command that updates the file. Commit the file with the change that caused it.
- **A project without the file is not checked**, and its build does no extra work. An edit of a comment or inside a method does not run the check again.
- **Never edit the file by hand.** It holds no path, time, or line number, and the order of its lines is fixed, so it changes only when a declaration does. Line endings do not count.
- **Only a host has a map**: an executable that puts modules together, by the rule of the [host checks](#host-checks). In a library, a test project, or a tool, the file fails the build, because nothing would keep it up to date.
- **It lists what the code declares, not what runs.** A module that is added inside an `if` is in the map. What the host registers after its configuration is read is in the [host manifest](utilities.md#host-manifest).
- **A host has one file for all its target frameworks and configurations**, and each build must match it. When one of them declares something else on purpose, such as a module inside `#if DEBUG`, an update for one breaks the other. Give one of them its own file in the project file:

  ```xml
  <PropertyGroup Condition="'$(TargetFramework)' == 'net11.0-windows'">
    <HeadlessAppMapPath>AppMap.windows.txt</HeadlessAppMapPath>
  </PropertyGroup>
  ```

  Two project files in one folder need the same property, because both look for `AppMap.txt` there.

- **After an update of the Headless packages the file may change**, because a package can state more about a declaration or add its own. Update the file in the same pull request.

**Verify:** delete one line of `AppMap.txt` and build the host. The build fails and shows the line with a `+`.

### Validators and definition providers

The module registers each validator and each definition provider of its project. Write no `AddValidatorsFromAssembly`, no `AddScoped<IValidator<Order>, OrderValidator>()`, and no `AddPermissionDefinitionProvider<T>()` for them.

- **A validator is a singleton when its constructor takes nothing, and scoped otherwise.** So a validator may take a `DbContext`. A validator without a constructor parameter must keep no state of one request.
- **Every validator of a type runs.** Two classes that validate the same request both run.
- **A validator or a definition provider that you also register by hand runs once**, before or after the module. An object you create yourself, as in `AddSingleton<IValidator<Order>>(new OrderValidator(strict: true))`, runs in place of the module's, and two such objects both run.
- **To choose another lifetime, register the class as itself**: `services.AddScoped<OrderValidator>()`. The module hands out that object. For a disposable class, write the line before the module, which reads the lifetime from it. With `AddTransient`, do not also register `IValidator<Order>` for the class by hand, because each of the two then creates its own object and both run. Without the module, that line alone does not make a validator run, because a send asks for `IValidator<Order>`.
- **To put a decorator around a validator**, remove what the module registered and add the decorator after it:

  ```csharp
  builder.Services.AddModule<Orders.Application.AppModule>();
  builder.Services.RemoveAll<IValidator<PlaceOrder>>();
  builder.Services.AddScoped<IValidator<PlaceOrder>>(provider =>
      new AuditedValidator<PlaceOrder>(provider.GetRequiredService<PlaceOrderValidator>()));
  ```

- **An open generic validator** has no request type of its own, so register it by hand: `services.AddScoped(typeof(IValidator<>), typeof(CommonRules<>))`. It runs beside the ones of the module.
- An abstract or generic validator is not registered. Neither is a validator that the container cannot create, such as one with a `string` parameter, nor one whose constructor takes another validator of the same type or all of them, because both would run. When it validates a mediator request, [HA019](diagnostics.md#ha019) reports it.

### Keys that nothing defines

A `Permission`, `Setting<T>`, or `Feature<T>` key says nothing about its definition. Without one, a permission check is refused in silence, and a read of a setting or a feature throws. So the module passes each key of its project to the start, and **the host does not start while no definition provider defines one of them**. `dotnet app.dll check` fails the same way. One failure lists every such key of a family, by the field that declares it:

```text
No definition provider defines a permission that the code declares:
  - Orders.OrderPermissions.Edit ("Orders.Edit"): define it in Orders.OrderPermissionDefinitions.
  If another project defines it, add the module of that project to this host, or its definition provider when it has no module. If another application defines it, keep its keys in a project that this host does not reference, or store the definitions in the database. Delete a key that nothing uses.
```

- **Define a key in every environment.** A definition behind a condition that is false is a missing one. To turn a permission off, define it with `isEnabled: false`. Give a setting or a feature a default value instead. A definition from a loop or from another project counts, because the start looks at the finished definitions.
- **Only a family that the host sets up is checked.** A worker that never calls `AddHeadlessPermissions` starts with permission keys that nothing defines.
- **Only keys of an added module are checked.** A project that holds only keys has a module too: add it. Nothing checks the keys of a project that sets `GenerateHeadlessAppModule` to `false`.
- **Give each application its own project of keys.** When two applications share one, each start asks for the keys of the other. Split the project by the application that defines the keys. An application that checks a key of another one needs its definition: store the definitions in the database. When neither fits, and the project holds only keys, leave its module out of the host with an [exemption](#host-checks). The start then checks none of its keys, not even the ones this host uses:

  ```csharp
  [assembly: HostCheckExemption("HA021", typeof(Shop.Contracts.AppModule), "The billing host defines its keys.")]
  ```

- **A name from `FromRuntimeName` is not checked.**
- **With definitions in the database** (`IsDynamicPermissionStoreEnabled`, `IsDynamicSettingStoreEnabled`, `IsDynamicFeatureStoreEnabled`), another application may define the key, and the start does not read the database to find out. The host starts. Once the [warm-up](utilities.md#warm-up) has loaded the stored definitions, it logs the same text as a warning: event `UndefinedPermissionKeys`, `UndefinedSettingKeys`, or `UndefinedFeatureKeys`. The `check` verb runs no warm-up, so it does not show the warning.

**Verify:** delete one definition and run `dotnet app.dll check`. It exits 1 and names the field.

### Classes that your features need

A handler often takes a class that has no role, such as `OrderPricing`. The module registers that class as scoped, and every class it takes in turn, when one object for each request does the same as any other lifetime:

- It is a class of the same project, not abstract, not generic, not a record, and generated code can name it.
- It has one public constructor. No parameter is a value, a `string`, an `HttpClient`, a delegate, a `Lazy<T>`, an array, or a keyed class.
- All it keeps is its constructor parameters, in fields that cannot change. The same holds for its base classes, and a base class of another project never qualifies.
- Its constructor does nothing but keep the parameters and check them for `null`.
- It does not lock itself with `lock (this)`.
- It is not `IDisposable`, `IAsyncDisposable`, `IHostedService`, or `IInitializer`.

A class that breaks a rule, such as one with a counter or a cached token, is reported as [HA018](diagnostics.md#ha018) and not registered, because only you know which lifetime it needs. A `DbContext` parameter breaks no rule, and the module neither registers nor reports a `DbContext`: `AddDbContext` does that, often in another project.

- **Your own registration of the class as itself wins**, before or after the module, with any lifetime. Only a `TryAdd…` call after the module adds nothing, because the module's line is already there.
- **A singleton takes no scoped class.** So the module does not register what a definition provider takes, nor what a class takes that you registered with `AddSingleton<OrderPricing>()`. HA018 names the `AddSingleton` line to add.
- **A registration behind an interface is not enough.** After `AddScoped<IPricing, OrderPricing>()`, a constructor that takes `OrderPricing` still gets nothing. The module adds no second object beside yours, and HA018 reports the class.
- **A handler with several public constructors decides nothing.** The container picks one when the application runs, so the module neither registers nor reports what they take. Register those classes by hand.
- **The module starts from** request handlers, request behaviors, domain event handlers, jobs, job middleware (itself included, when [an attribute names it](jobs/declaring.md#middleware)), message consumers and responders, validators, definition providers, and parameters with `[FromServices]`. It does not look at message middleware, which the application registers by hand with a call such as `AddBusConsumeMiddleware<T>()`. Nor does it look at MVC controllers, or at an endpoint parameter without the attribute, because that may be the body. Register what only those need by hand.
- **A class of another project belongs to the module of that project**, which registers it when a class with a role there needs it. When only your project needs it, register it by hand.

### Build rules

The package adds analyzers to every C# project that reaches it, through any number of packages, once each. Mark your own outcome types or methods with `[MustUse]` (in `Headless.Checks`) so ignoring their return value fails the build with `HF3001`; pass optional guidance text (`[MustUse("check IsAccepted before continuing")]`) to include it in the message. All rules report errors, except HF2006, which warns. [Headless diagnostics](diagnostics.md) explains each rule, what it cannot see, and how to change its severity:

- [HE004](diagnostics.md#he004): a Minimal API handler returns a raw `Result`.
- [HE006](diagnostics.md#he006) and [HE007](diagnostics.md#he007): an endpoint group is mapped by hand, or under a condition that does not leave it out.
- [HE008](diagnostics.md#he008): a middleware is added before one that has to see the request first.
- [HF2001](diagnostics.md#hf2001)–[HF2005](diagnostics.md#hf2005) and [HF2007](diagnostics.md#hf2007)–[HF2010](diagnostics.md#hf2010): a write, a send, or an enqueue that [leaves the unit of work](unit-of-work.md#build-errors-for-a-write-that-leaves-the-unit).
- [HF2006](diagnostics.md#hf2006): a unit of work that would begin on a context already tracking entities.
- [HF3001](diagnostics.md#hf3001): a `[MustUse]` value (such as `Result`, `Result<T>`, email/SMS/push send responses, or query-builder extensions) that nobody reads.
- [HF3003](diagnostics.md#hf3003): a unit-of-work block returns a type that hides its error.
- [HF3004](diagnostics.md#hf3004), [HF3005](diagnostics.md#hf3005), and [HF3006](diagnostics.md#hf3006): a cache key, lock resource, definition key, or message topic that is not declared once.
- [HF3007](diagnostics.md#hf3007): a validation rule returned or thrown without the field it belongs to.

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

Write a class that implements `IDomainEventHandler<TPayload>`, and add the [generated module](#generated-module) of its project. The module registers every handler of the project and the `IDomainEventDispatcher` that runs them. A `HeadlessDbContext` save then dispatches the events its entities raised. An app whose entities raise domain events and that has no handler calls `.AddDomainEvents()`, because such a save throws without a dispatcher.

```csharp
using Headless.Domain;
using Headless.Hosting;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.AppModule>();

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

- **Scoped.** Handlers and `IDomainEventDispatcher` are scoped, and an `IDomainEventDispatcher` that you registered first stays. Handlers resolve from the caller's scope on every dispatch, so inside a unit of work they share its scoped services, the `DbContext` included.
- **Exact payload type.** Dispatch resolves `IDomainEventHandler<T>` for the exact runtime payload type. A handler for a base class or interface of the payload does not run, and one for an abstract class, an interface, or `object` is the build error [HA017](diagnostics.md#ha017). A value-type payload throws `ArgumentException`.
- **Order.** Handlers run one at a time, in ascending `DomainEventHandlerOrder` (default `0`). Equal orders run in the order their projects' modules were added, and then by type name. A project without a module comes last. The order of registrations inside a project changes nothing.
- **Once per event.** A class that the module or `AddDomainEventHandler` registered runs once for each event, however often it is registered. The last registration of it wins, so a test can add its own instance after the module, and two instances of the class count as one handler. The container still creates each registered handler. Any other class, such as a decorator or a mock, runs once for each of its registrations.
- **Every event.** A class `EventLog<T> : IDomainEventHandler<T> where T : class` handles every domain event. Every saved entity that emits domain events then raises its lifecycle events, and every save that raises an event opens a transaction. A stricter constraint on `T` skips the events that do not satisfy it.
- **Decorators.** The module leaves out a class whose constructor takes the `IDomainEventHandler<T>` that the class itself implements, or a collection of them, and the build warns with [HA008](diagnostics.md#ha008), which shows how to register it. The `DomainEventHandlerOrder` of the decorator then counts, not that of the handlers it wraps. A project whose only role is a decorator has no `AppModule`.
- **Base classes.** Make a class that other handlers derive from `abstract`. A concrete one is a handler too, and it runs beside them.
- **Lineage.** Each handler receives the same immutable `EventContext<TPayload>`. Events a handler raises take that event as their `CausationId` and keep its `CorrelationId` and `TenantId`.
- **Exceptions.** A failing handler does not stop the others. After all handlers run, one failure is rethrown as the original exception, and two or more are thrown as one `AggregateException`.
- **Cancellation.** The dispatcher checks the token before each handler. When it is cancelled, the exceptions collected so far are thrown in place of `OperationCanceledException`; with none, it throws `OperationCanceledException`.
- **Async only.** There is no synchronous dispatch, because blocking on async handlers can deadlock under a synchronization context.

#### Registering a handler by hand

A project that sets `GenerateHeadlessAppModule` to `false`, and a test that needs a handler of its own, registers each one with one call. The module makes the same calls, and each of them also registers the dispatcher.

```csharp
services.AddDomainEventHandler<OrderCreatedEvent, OrderCreatedHandler>();
services.AddDomainEventHandler(typeof(EventLog<>)); // a handler of every event
```

A handler that is registered as a plain `IDomainEventHandler<OrderCreatedEvent>` service, with no such call, no module that handles the same event, and no handler of every event in the host, throws `InvalidOperationException` when the event is dispatched. A `HeadlessDbContext` save throws before it writes. The message names the call to add.

To create a handler of a module yourself, register it with a factory that names the class, before the module. The module then keeps that registration:

```csharp
services.AddScoped<IDomainEventHandler<OrderCreatedEvent>, WebhookHandler>(_ => new WebhookHandler(webhookUrl));
services.AddModule<Orders.AppModule>();
```

`AddHeadlessDomainEventDispatcher()` registers the dispatcher alone, for a library that dispatches events and has no handler. `.AddDomainEvents()` calls it.

#### Handler build rules

A mistake in a handler fails the build. [Headless diagnostics](diagnostics.md#ha014) explains each rule:

- [HA014](diagnostics.md#ha014): a generic handler that is neither a base class nor a handler of every event.
- [HA015](diagnostics.md#ha015): a handler or an event that generated code cannot see.
- [HA016](diagnostics.md#ha016): a struct event or handler.
- [HA017](diagnostics.md#ha017): a handler of an abstract class, an interface, or `object`, which would never run.

A handler whose constructor takes a type that does not exist reports the warning [HA002](diagnostics.md#ha002). A handler whose constructor takes the handler it implements, or a collection of them, reports the warning [HA008](diagnostics.md#ha008), because the module leaves it out.

One source generator cannot see what another one writes. When a generator writes the event type itself, the build can fail with CS0246 in `AppModule.DomainEventHandlers.g.cs`. Declare that type by hand, or move it to a project that this one references.

### Configuration

None. The package has no options and registers nothing until a module or one of the calls above does.

### Design and runtime behavior

- `Headless.Domain` has no event store, stream version, replay, or durable event registry, and it does not depend on Messaging, Jobs, or persistence.
- Integration events reach other services only through the outbox bridge in `Headless.EntityFramework.Messaging` ([ORM](orm.md#headlessentityframeworkmessaging)). Without it, `AddIntegrationEvent` only fills the in-memory buffer.
