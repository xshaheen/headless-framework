---
domain: Feature card
packages:
---

# Build a feature

> One feature across its nine usual parts, with the code to copy and the rules that decide whether it is correct. Read this file first and whole.

The code is one small application: a host, `Shop.Api`, and a project with one feature, `Shop.Orders`. Copy the shape and change the names. [Where to read more](#where-to-read-more) routes everything this card leaves out.

| The feature needs | You write | The build or the framework does |
| --- | --- | --- |
| [A key](#keys-and-definitions) for a permission, setting, cache entry, or topic | A `static readonly` field | Checks its name, and that something defines it |
| [A command or a query](#a-command) | A request record, its handler, and its validator | Registers both, and validates before the handler runs |
| [An endpoint](#endpoints) | A class that implements `IEndpointGroup` | Registers and maps it, and turns an error into problem details |
| [A setting](#keys-and-definitions) or [a permission](#keys-and-definitions) | A definition provider | Registers it, and stores values and grants per tenant |
| [A domain event](#a-domain-event) | An event raised by the entity, and its handler | Runs the handler inside the save |
| [A message](#a-message-and-its-consumer) | A record, its topic, and its consumer | Delivers it after the commit, and retries the consumer |
| [A job](#a-job) | A class with `[Job]` | Runs it after the commit, and retries it by your policy |

## Rules that hold everywhere

- **Register a project's roles with its module, and custom services explicitly.** Declare one module in each project that has framework roles (`public sealed partial class OrdersModule : IModule;`), and add it once in the host with `AddModule<Shop.Orders.OrdersModule>()`. The build fills the class; a project without one registers nothing. Never register a handler, validator, endpoint group, consumer, job, event handler, or definition provider by hand; register your own application services in DI as usual.
- **Add the module of every project the host runs.** A host that calls `UseHeadless()` and misses one, or all of them, gets a build warning that names the line to add ([HA021](diagnostics.md#ha021)). A worker or console host that adds no module at all gets no error: it builds, starts, and does nothing. Write its `AddModule` line first.
- **Declare each key once**, in a `static readonly` field with a constant name, and pass the field. Do not write a literal name at a call site.
- **Put writes that belong together in one unit.** Call `IUnitOfWorkFactory.RunAsync(db, ...)`, and inside the block publish through `unit.Outbox` and schedule through `unit.Jobs`. What is written there commits together or not at all. The injected `IBus`, `IQueue`, and `IJobScheduler` never join the unit.
- **Write the block so that it can run twice.** A database fault makes production run it again, and `Development` and `Test` hosts run it twice on purpose. Create the entities inside it, load what you change inside it, and send an email or call another service after it returns.
- **Return an expected failure, and throw a bug.** A method that returns `Result<T>` returns `OrderErrors.NotFound()`. Any other method throws it. A block that returns an error rolls back.
- **Never drop a `Result`.** `await sender.Send(command);` with the result ignored is a build warning ([HF3001](diagnostics.md#hf3001)).
- **Another tenant's record answers exactly like a missing one**: the same 404, the same code, the same message. Say what was missing and never its key. 403 means only that the caller lacks a permission, so never answer it for a record.
- **Pass the cancellation token** to every asynchronous call.

## The projects

Target `net11.0`, and give every `Headless.*` package the same version. The packages of the project with the feature:

<!-- packages: demo/Headless.Feature.Demo.Orders/Headless.Feature.Demo.Orders.csproj -->
```text
Headless.Api.MinimalApi
Headless.Caching.Abstractions
Headless.Domain
Headless.EntityFramework
Headless.Resources.Generator
Headless.Jobs.Abstractions
Headless.Mediator
Headless.Messaging.Abstractions
Headless.MultiTenancy.Abstractions
Headless.Permissions.Abstractions
Headless.Settings.Abstractions
Headless.UnitOfWork.EntityFramework
```

It is a class library (`Microsoft.NET.Sdk`) and also needs `<FrameworkReference Include="Microsoft.AspNetCore.App" />`. The host is a web project (`Microsoft.NET.Sdk.Web`) that references it:

<!-- packages: demo/Headless.Feature.Demo/Headless.Feature.Demo.csproj -->
```text
Headless.Api.MinimalApi
Headless.Api.ServiceDefaults
Headless.Caching.InMemory
Headless.Coordination.Sqlite
Headless.DistributedLocks.InMemory
Headless.EntityFramework
Headless.Jobs
Headless.Jobs.Sqlite
Headless.Messaging.InMemory
Headless.Messaging.Storage.InMemory
Headless.MultiTenancy
Headless.Permissions
Headless.Permissions.Storage.Sqlite
Headless.Settings
Headless.Settings.Storage.Sqlite
Headless.Sql.Sqlite
Headless.UnitOfWork.EntityFramework
Microsoft.AspNetCore.Authentication.JwtBearer
Microsoft.EntityFrameworkCore.Sqlite
```

A second feature can live in the same project: add its classes in their own folder and namespace, and the host stays as it is. Give it a project of its own when another team or another host owns it. Then:

1. Put the `DbContext` and the entities of both features in one project that both reference. Keep one `DbContext` for one database, because jobs and messages commit with that context.
2. To react to another project's message, reference the project that declares the message record and its topic. Never declare the topic a second time ([HA033](diagnostics.md#ha033)). When the consumer must not see the feature's code, move the record and the topic to a project of contracts. That project declares a module too, because a topic is a declaration.
3. Add each project's module to the host: one `AddModule<...>()` line for each.

## The host

`Program.cs` holds providers and one `AddModule` line for each project with features, and nothing about a feature.

<!-- snippet: demo/Headless.Feature.Demo/Program.cs#host -->
```csharp
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Caching;
using Headless.Coordination;
using Headless.DistributedLocks;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Security;
using Headless.Settings;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Shop.Orders;

var builder = WebApplication.CreateBuilder(args);

builder.AddHeadless().ConfigureHeadlessMinimalApi();

// One line for each project with features. Shop.Orders declares `public sealed partial class OrdersModule : IModule;`,
// and the build registers everything in that project through it.
builder.Services.AddModule<Shop.Orders.OrdersModule>();

builder
    .Services.AddHeadlessDbContext<ShopDbContext>(
        (services, options) =>
            options.UseSqlite(services.GetRequiredService<IConfiguration>().GetConnectionString("Shop"))
    )
    .AddDomainEvents();
builder.Services.AddEntityFrameworkUnitOfWork();
builder.Services.AddSqliteSql(services => services.GetRequiredService<IConfiguration>().GetConnectionString("Shop")!);

builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());
builder.Services.AddHeadlessPermissions(setup => setup.UseSqlite());
builder.Services.AddHeadlessSettings(setup => setup.UseSqlite());

builder.Services.AddHeadlessCoordination(setup => setup.UseSqlite());
builder.Services.AddHeadlessJobs(jobs => jobs.UseSqlite());

builder.Services.AddHeadlessMessaging(setup =>
{
    setup.UseInMemory();
    setup.UseInMemoryStorage();
    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
});

builder.AddHeadlessTenancy(tenancy =>
    tenancy
        .Http(http => http.ResolveFromClaims())
        .Authorization(authorization => authorization.RequireTenant())
        .EntityFramework(ef => ef.GuardTenantWrites())
        .Messaging(messaging => messaging.PropagateTenant().RequireTenantOnPublish())
        .Jobs(jobs => jobs.PropagateTenant().RequireTenantOnEnqueue())
);

builder.Services.AddAuthentication().AddJwtBearer(options => options.MapInboundClaims = false);

var tenantUser = new AuthorizationPolicyBuilder()
    .RequireAuthenticatedUser()
    .AddRequirements(new TenantRequirement())
    .Build();
builder.Services.AddAuthorizationBuilder().SetDefaultPolicy(tenantUser).SetFallbackPolicy(tenantUser);

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddDeployStepsOnStartup();
}

var app = builder.Build();
```

<!-- snippet: demo/Headless.Feature.Demo/Program.cs#development-tables -->
```csharp
if (app.Environment.IsDevelopmentOrTest())
{
    // The database file is disposable, so its tables come from the current model. An application calls
    // AddDbContextMigrations<ShopDbContext>() instead, and its deploy step applies the migrations.
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ShopDbContext>().Database.EnsureCreatedAsync();
}
```

<!-- snippet: demo/Headless.Feature.Demo/Program.cs#pipeline -->
```csharp
app.UseHeadless();
app.UseRequestLocalization("en", "ar"); // one language for each catalog
app.UseAuthentication();
app.UseHeadlessTenancy();
app.UseAuthorization();
app.MapHeadlessEndpoints();
app.MapEndpoints();

return await app.RunHeadlessAsync(args);
```

- Leave out messaging or jobs that no feature uses, with their line in `AddHeadlessTenancy`.
- Keep the order of the pipeline. `UseHeadlessTenancy()` reads the tenant from the authenticated user, so it runs after `UseAuthentication()` and before `UseAuthorization()`.
- The default policy requires a signed-in user with a tenant. `.RequirePermission(...)` adds to it. For a public endpoint, call `.AllowAnonymous()`.
- `JwtBearer` reads its issuer and audience from the section `Authentication:Schemes:Bearer`. The tenant is the claim `tenant_id`, and a role is the claim `role`.
- Read configuration inside the options callback, as the connection string above. A value read while services register ignores what a test or a later source sets.

This host is complete for development and tests. For a deployed one, replace each provider that keeps its state in the process. A host outside `Development` and `Test` refuses to start with an in-memory transport, message store, job store, or lock. **The in-memory cache gets no such error**: two instances would each keep their own copy.

| Above | A deployed host on PostgreSQL | Package |
| --- | --- | --- |
| `UseSqlite(...)` and `AddSqliteSql(...)` | `UseNpgsql(...)` and `AddPostgreSqlSql(...)` | `Npgsql.EntityFrameworkCore.PostgreSQL`, `Headless.Sql.PostgreSql` |
| Permissions and Settings `UseSqlite()` | `UsePostgreSql()` | `Headless.Permissions.Storage.PostgreSql`, `Headless.Settings.Storage.PostgreSql` |
| Cache `UseInMemory()` | `AddMemoryTier()`, `AddRedisTier(...)`, `UseHybrid()`, and `UseRedisBackplane()` | `Headless.Caching.Hybrid`, `Headless.Caching.InMemory`, `Headless.Caching.Redis` |
| Locks `UseInMemory()` | `UseRedis()` | `Headless.DistributedLocks.Redis` |
| `AddHeadlessCoordination(...)` with `UseSqlite()`, and `jobs.UseSqlite()` | `setup.UsePostgreSql()` and `setup.ConfigureOptions(o => o.ClusterName = "shop")` on coordination, and `jobs.UsePostgreSql()` | `Headless.Coordination.PostgreSql`, `Headless.Jobs.PostgreSql` |
| Messaging `UseInMemory()` | `UseRabbitMq(...)`, or another [transport](messaging/transports.md#provider-capabilities) | `Headless.Messaging.RabbitMq` |
| `UseInMemoryStorage()` and `MinimumInboxGuarantee` | `UsePostgreSqlEntityFramework<ShopDbContext>()`, and remove the option | `Headless.Messaging.Storage.PostgreSql.EntityFramework` |
| `EnsureCreatedAsync()` | `AddDbContextMigrations<ShopDbContext>()` and EF Core migrations | `Headless.EntityFramework` |

Every Redis provider uses the `IConnectionMultiplexer` that the host registers as a singleton.

A starting host never creates a table, a queue, or a cron job. Run `dotnet Shop.Api.dll deploy` on every release, and `dotnet Shop.Api.dll check` before traffic reaches a new build.

## The feature

Every file below is in `Shop.Orders` and starts with `namespace Shop.Orders;`. One file holds the usings:

<!-- snippet: demo/Headless.Feature.Demo.Orders/GlobalUsings.cs#usings -->
```csharp
global using FluentValidation;
global using Headless.Api;
global using Headless.Caching;
global using Headless.Domain;
global using Headless.EntityFramework;
global using Headless.Jobs;
global using Headless.Mediator;
global using Headless.Messaging;
global using Headless.MultiTenancy;
global using Headless.Permissions;
global using Headless.Primitives;
global using Headless.Reliability;
global using Headless.Settings;
global using Headless.UnitOfWork;
global using Microsoft.AspNetCore.Builder;
global using Microsoft.AspNetCore.Http;
global using Microsoft.AspNetCore.Routing;
global using Microsoft.EntityFrameworkCore;
```

### Keys and definitions

<!-- snippet: demo/Headless.Feature.Demo.Orders/OrderKeys.cs#keys -->
```csharp
public static class OrderPermissions
{
    public static readonly Permission View = new("Orders.View");
    public static readonly Permission Place = new("Orders.Place");
}

public static class OrderSettings
{
    public static readonly Setting<int> MaxQuantity = new("Orders.MaxQuantity", SettingScope.Tenant);
}

public static class OrderCache
{
    // The cache is shared by every tenant, so the key of a tenant's value names the tenant.
    public static readonly CacheEntry<(string? TenantId, Guid OrderId), OrderView> View = new("orders", key =>
        $"{key.TenantId}/{key.OrderId}"
    );
}

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
}
```

<!-- snippet: demo/Headless.Feature.Demo.Orders/OrderKeys.cs#definitions -->
```csharp
public sealed class OrderPermissionDefinitions : IPermissionDefinitionProvider
{
    public void Define(IPermissionDefinitionContext context)
    {
        var orders = context.AddGroup("Orders");
        orders.AddChild(OrderPermissions.View);
        orders.AddChild(OrderPermissions.Place);
    }
}

public sealed class OrderSettingDefinitions : ISettingDefinitionProvider
{
    public void Define(ISettingDefinitionContext context) => context.Add(OrderSettings.MaxQuantity, 100);
}
```

- Define every permission and setting you declare. A key that nothing defines stops the start.
- No grant means deny. Grant with `IPermissionManager.GrantToRoleAndCommitAsync(...)`, and set a tenant's value with `ISettingManager.SetForTenantAndCommitAsync(key, value, tenant.Id!, ct)`.
- The scope of a setting (`Global`, `Tenant`, or `User`) says whose value `GetAsync(key)` can return.
- These names are stored. Renaming a permission, a setting, a topic, a consumer, or a job starts a new one and orphans the old rows.

### Errors

One JSON catalog for each language, `Resources/Orders.en.res.json` and `Resources/Orders.ar.res.json`. The build turns them into `OrderErrors.NotFound()` and the constant `OrderErrors.Codes.NotFound`:

<!-- snippet: demo/Headless.Feature.Demo.Orders/Resources/Orders.en.res.json -->
```json
{
  "name": "Order",
  "namespace": "Shop.Orders",
  "prefix": "orders",
  "errors": {
    "not_found": {
      "not_found": "The order was not found."
    },
    "conflict": {
      "duplicate_reference": "An order with this reference already exists."
    },
    "validation": {
      "quantity_over_limit": "An order cannot have more than {@limit} items.",
      "@quantity_over_limit": { "params": { "@limit": "int" } }
    }
  }
}
```

<!-- snippet: demo/Headless.Feature.Demo.Orders/Resources/Orders.ar.res.json -->
```json
{
  "errors": {
    "not_found": "الطلب غير موجود.",
    "duplicate_reference": "يوجد طلب آخر بهذا المرجع.",
    "quantity_over_limit": "لا يمكن أن يتجاوز الطلب {@limit} قطعة."
  }
}
```

The kind decides the status: `not_found` answers 404, `conflict` 409, `validation` 422, `forbidden` 403. `{@limit}` becomes a parameter of the method and a value the client can read.

### The entity and its context

<!-- snippet: demo/Headless.Feature.Demo.Orders/Order.cs#entity -->
```csharp
public sealed class Order : AggregateRoot<Guid>, IMultiTenant, IHasConcurrencyStamp
{
    public const int KeyMaxLength = 40;

    // EF Core creates every order it reads through this constructor, so it must not raise an event.
    private Order() { }

    public string? TenantId { get; private set; } // the save writes the current tenant

    public string? ConcurrencyStamp { get; } // the save writes it, and refuses to overwrite a newer row

    public required string Reference { get; init; }

    public required string ProductId { get; init; }

    public required int Quantity { get; init; }

    public bool IsConfirmed { get; private set; }

    public static Order Place(string reference, string productId, int quantity)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Reference = reference,
            ProductId = productId,
            Quantity = quantity,
        };
        order.AddDomainEvent(new OrderCreated(order.Id));

        return order;
    }

    public void Confirm() => IsConfirmed = true;
}
```

<!-- snippet: demo/Headless.Feature.Demo.Orders/ShopDbContext.cs#context -->
```csharp
public sealed class ShopDbContext(DbContextOptions<ShopDbContext> options) : HeadlessDbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<OrderHistoryEntry> OrderHistory => Set<OrderHistoryEntry>();

    public DbSet<ProductSales> ProductSales => Set<ProductSales>();

    public override string? DefaultSchema => null;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder); // adds the tenant filter, so a query never sees another tenant's rows

        modelBuilder.Entity<Order>(order =>
        {
            order.Property(x => x.Reference).HasMaxLength(Order.KeyMaxLength);
            order.Property(x => x.ProductId).HasMaxLength(Order.KeyMaxLength);
            order.HasIndex(x => new { x.TenantId, x.Reference }).IsUnique();
        });
        modelBuilder.Entity<ProductSales>(sales =>
        {
            sales.Property(x => x.ProductId).HasMaxLength(Order.KeyMaxLength);
            sales.HasIndex(x => new { x.TenantId, x.ProductId }).IsUnique();
        });
    }
}
```

- Give the context this one constructor.
- Implement `IMultiTenant` on every entity that belongs to a tenant, child entities included. The save writes the tenant, every query filters by it, and a write to another tenant's row throws. An entity without it is shared by all tenants. Nothing stops that: EF Core logs a warning at most, for a child without a filter whose parent has one.
- **Raise an event from a method such as `Place`, never from a constructor with parameters.** EF Core calls a constructor whose parameters match the properties, so an event raised there is raised again on every read.
- **Give `IHasConcurrencyStamp` to every row that two callers can change**, on a class that derives from `Entity<Guid>` or `AggregateRoot<Guid>`. Then a save cannot undo a change it did not see: it throws, a consumer or a job runs again, and a command answers 409. To run the block again instead, call `RunAsync(db, block, IsolationLevel.ReadCommitted, EntityFrameworkConflictRetry.Create(), ct)`.
- Start a unique index with `TenantId`.
- Give a string column and its validator one maximum length, as `KeyMaxLength` does.

### A command

<!-- snippet: demo/Headless.Feature.Demo.Orders/PlaceOrder.cs#command -->
```csharp
public sealed record PlaceOrder(string Reference, string ProductId, int Quantity) : IRequest<Result<OrderView>>;

public sealed class PlaceOrderValidator : AbstractValidator<PlaceOrder>
{
    public PlaceOrderValidator()
    {
        RuleFor(x => x.Reference).NotEmpty().MaximumLength(Order.KeyMaxLength);
        RuleFor(x => x.ProductId).NotEmpty().MaximumLength(Order.KeyMaxLength);
        RuleFor(x => x.Quantity).GreaterThan(0);
    }
}

public sealed class PlaceOrderHandler(ShopDbContext db, IUnitOfWorkFactory unitOfWork, ISettingManager settings)
    : IRequestHandler<PlaceOrder, Result<OrderView>>
{
    public async ValueTask<Result<OrderView>> Handle(PlaceOrder request, CancellationToken cancellationToken)
    {
        var limit = await settings.GetAsync(OrderSettings.MaxQuantity, cancellationToken);

        if (request.Quantity > limit)
        {
            return Error.Validation("quantity", OrderErrors.QuantityOverLimit(limit));
        }

        return await unitOfWork.RunAsync<Result<OrderView>>(
            db,
            async (unit, ct) =>
            {
                // Created inside the block, because the block can run again after a database fault.
                var order = Order.Place(request.Reference, request.ProductId, request.Quantity);
                db.Orders.Add(order);

                // The row, the message, and the job commit together. A failure below leaves none of them.
                await unit.Outbox.PublishAsync(
                    OrderTopics.Placed,
                    new OrderPlaced(order.Id, order.ProductId, order.Quantity),
                    ct
                );
                await unit.Jobs.EnqueueAsync(new ConfirmOrderArgs(order.Id), ct);

                // The unique index decides a duplicate, so two requests at the same moment cannot both pass.
                await db.SaveChangesOrConflictAsync(
                    violation =>
                        violation.Kind is ConstraintViolationKind.Unique ? OrderErrors.DuplicateReference() : null,
                    ct
                );

                return OrderView.From(order);
            },
            cancellationToken: cancellationToken
        );
    }
}
```

- A request with no value to return is `IRequest`, its handler is `IRequestHandler<CancelOrder>`, and it returns `Result.Success`, a property.
- Read a result with `if (!result.TryGetValue(out var order, out var error)) { return error; }`. It has no `.Value` and no `.Error`.
- Between two units on one context, call `db.ChangeTracker.Clear()`. `RunAsync` refuses a context that already tracks an entity.
- The caller is `ICurrentUser`, from `Headless.Context`.
- **The validator** checks the shape of the request, needs no database, and answers 422 before the handler runs. A rule that needs data is in the handler, as the limit is.
- **Decide a duplicate with a unique index**, not with a query before the insert, which two requests at the same moment both pass. On PostgreSQL and SQL Server, `db.SaveChangesOrConflictAsync("IX_Orders_TenantId_Reference", OrderErrors.DuplicateReference(), ct)` matches one index by name. SQLite reports no name.
- Send a command from other code with `ISender.Send(...)`, and never call a handler directly, because that skips its validator.

### A query with a cache entry

<!-- snippet: demo/Headless.Feature.Demo.Orders/GetOrder.cs#query -->
```csharp
public sealed record GetOrder(Guid Id) : IRequest<Result<OrderView>>;

public sealed record OrderView(Guid Id, string Reference, string ProductId, int Quantity, bool IsConfirmed)
{
    public static OrderView From(Order order) =>
        new(order.Id, order.Reference, order.ProductId, order.Quantity, order.IsConfirmed);
}

public sealed class GetOrderHandler(ShopDbContext db, ICache cache, ICurrentTenant tenant)
    : IRequestHandler<GetOrder, Result<OrderView>>
{
    public async ValueTask<Result<OrderView>> Handle(GetOrder request, CancellationToken cancellationToken)
    {
        var cached = await cache.GetOrAddAsync(
            OrderCache.View,
            (tenant.Id, request.Id),
            async ct =>
            {
                var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.Id, ct);
                return order is null ? null : OrderView.From(order);
            },
            // A read that loads the order while a writer removes the key can store the old view again, so the
            // expiry is the longest time that view can stay wrong.
            TimeSpan.FromMinutes(1),
            cancellationToken
        );

        // The tenant filter hid another tenant's order, so it answers exactly like a missing one.
        return cached.Value is { } view ? view : OrderErrors.NotFound();
    }
}
```

- The database filters by tenant, and the cache does not. Put the tenant in the key of every value that belongs to one, as `OrderCache.View` does.
- Remove the key after the commit that changes the value, never inside the block. The cache keeps a missing answer too, so when a client can ask for the key before the record exists, remove it after the create as well.
- `IgnoreMultiTenancyFilter()` turns the tenant filter off for one query. Use it only in code that serves every tenant on purpose.

### Endpoints

<!-- snippet: demo/Headless.Feature.Demo.Orders/OrderEndpoints.cs#endpoints -->
```csharp
public sealed class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var orders = endpoints.MapGroup("/orders").WithTags("Orders");

        orders
            .MapPost<PlaceOrder, OrderView>("/", order => $"/orders/{order.Id}")
            .RequirePermission(OrderPermissions.Place)
            .ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.DuplicateReference);

        orders
            .MapGet<GetOrder>("/{id:guid}")
            .RequirePermission(OrderPermissions.View)
            .ProducesErrorCode(StatusCodes.Status404NotFound, OrderErrors.Codes.NotFound);
    }
}
```

| The request | Map it with |
| --- | --- |
| Values from the route and the query string | `MapGet<GetOrder>("/{id:guid}")`, `MapDelete<CancelOrder>("/{id:guid}")` |
| Everything in the JSON body | `MapPost<PlaceOrder>("/")`, `MapPut`, `MapPatch` |
| An id from the route, with a JSON body or none | `MapPut<RenameOrder>("/{id:guid}")`, `MapPost`, `MapPatch`, for a request such as `RenameOrder(Guid Id, RenameOrderBody Body)`: the pattern names `Id`, so `Body` is the JSON body |

- It answers 200 with the value of a `Result<T>`, and 204 for an `IRequest`. `MapPost` with a location answers 201.
- Give every endpoint a permission. Only a test finds one without: see [Test it](#test-it). One that any signed-in user may call takes `.RequireAuthorization().ExemptFromPermissions("<reason>")` instead.
- Declare each conflict and not-found code with `ProducesErrorCode`. Validation codes need no declaration.

### A domain event

<!-- snippet: demo/Headless.Feature.Demo.Orders/OrderCreated.cs#domain-event -->
```csharp
public sealed record OrderCreated(Guid OrderId);

public sealed class OrderHistoryEntry : IMultiTenant
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string? TenantId { get; private set; }

    public required Guid OrderId { get; init; }

    public required string Text { get; init; }
}

public sealed class RecordOrderHistory(ShopDbContext db) : IDomainEventHandler<OrderCreated>
{
    public ValueTask HandleAsync(EventContext<OrderCreated> context, CancellationToken cancellationToken = default)
    {
        // The save that raised the event writes this row too, in the same transaction.
        db.OrderHistory.Add(new OrderHistoryEntry { OrderId = context.Payload.OrderId, Text = "Placed" });
        return ValueTask.CompletedTask;
    }
}
```

A handler runs inside the save that raised the event, in the same transaction and on the same `DbContext`, so it adds its rows and does not save. When it throws, the whole save rolls back. Use it for rows that must exist together. For work that may happen later, or that leaves the database, use a message or a job.

### A message and its consumer

<!-- snippet: demo/Headless.Feature.Demo.Orders/OrderPlaced.cs#consumer -->
```csharp
public sealed record OrderPlaced(Guid OrderId, string ProductId, int Quantity);

public sealed class ProductSales : Entity<Guid>, IMultiTenant, IHasConcurrencyStamp
{
    public string? TenantId { get; private set; }

    public string? ConcurrencyStamp { get; }

    public required string ProductId { get; init; }

    public int Quantity { get; set; }
}

[BusConsumer("orders.count-sales")]
public sealed class CountSales(ShopDbContext db) : IConsume<OrderPlaced>
{
    public async ValueTask ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken)
    {
        var message = context.Message;
        var sales = await db.ProductSales.FirstOrDefaultAsync(x => x.ProductId == message.ProductId, cancellationToken);

        if (sales is null)
        {
            sales = new ProductSales { Id = Guid.CreateVersion7(), ProductId = message.ProductId };
            db.ProductSales.Add(sales);
        }

        // When another message changed or added the row since the read, the save throws, and the retry reads it again.
        sales.Quantity += message.Quantity;
        await db.SaveChangesAsync(cancellationToken);
    }
}
```

- **Choose the lane by who reacts.** On the bus, every consumer gets its own copy: `[BusConsumer]` with `unit.Outbox.PublishAsync`. On a queue, one consumer handles each message: `[QueueConsumer]` with `unit.Outbox.EnqueueAsync`. A message announces what happened, so the bus is the usual choice.
- **Choose the topic by what the message means.** A `CommittedTopic<T>` states a change you saved, and only `unit.Outbox` takes it. A `SignalTopic<T>` is worth sending even when nothing was saved, and only `IBus` and `IQueue` take it.
- The runtime restores the publisher's tenant, so the consumer reads and writes that tenant's rows.
- A consumer can get a message more than once. On the deployed storage above, its writes commit with the record of the message, so a repeated message changes nothing. An effect outside that transaction, such as an email or an HTTP call, needs its own protection: pass the message id as its idempotency key.
- To publish or schedule from a consumer, call `RunAsync(db, ...)` as the command does, with every read and write of the consumer inside the block. On the deployed storage above it joins the transaction of the message. On the in-memory store it commits alone, so a retry can publish twice.
- Never put a secret in a message or in a job's arguments. Both are stored.

### A job

<!-- snippet: demo/Headless.Feature.Demo.Orders/ConfirmOrder.cs#job -->
```csharp
public sealed record ConfirmOrderArgs(Guid OrderId);

public sealed class OrderJobFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy.Delayed(retries: 5, initialDelay: TimeSpan.FromSeconds(30), maxDelay: TimeSpan.FromMinutes(15));
}

[Job("orders.confirm", FailurePolicy = typeof(OrderJobFailurePolicy))]
public sealed class ConfirmOrder(ShopDbContext db, ICache cache) : IJob<ConfirmOrderArgs>
{
    // A job can run more than once, so a second run must leave the same result as the first.
    public async ValueTask<Result> ExecuteAsync(
        JobContext<ConfirmOrderArgs> context,
        CancellationToken cancellationToken
    )
    {
        var order = await db.Orders.FirstAsync(x => x.Id == context.Request.OrderId, cancellationToken);
        order.Confirm();
        await db.SaveChangesAsync(cancellationToken);
        await cache.RemoveAsync(OrderCache.View, (order.TenantId, order.Id), cancellationToken);

        return Result.Success;
    }
}
```

- Schedule inside a unit with `unit.Jobs.EnqueueAsync(args, ct)`, or `ScheduleAfterAsync` for later. Outside a unit, inject `IJobScheduler`.
- A job on a schedule implements `IJob` and carries `[Job("orders.sweep", Cron = "0 0 2 * * *", FailurePolicy = ...)]`: six fields, seconds first. **It runs with no tenant**, so it reads no tenant's rows. Let it list the tenants and schedule one job for each, with `JobOptions.TenantId` and an idempotency key, as in [Cron fan-out](jobs/tenancy.md#cron-fan-out).
- The SQLite job store of the host above supports neither idempotency keys nor keyed scheduling, and the write throws `NotSupportedException`. Run such a job on the PostgreSQL or SQL Server store, in development and tests too.

## What happens when it fails

| Where | A failure | Who retries |
| --- | --- | --- |
| Command or query | A returned or thrown `Error` answers its own status. A write that lost to another one answers 409, and any other exception 500. | Nobody. Only the block in `RunAsync` runs again, after a fault of the database. |
| Domain event handler | The save fails and rolls back. | Nobody. The command fails with it. |
| Consumer | The attempt rolls back, and the message stays stored. | The framework: 2 times at once, then 5 times from 30 seconds up to 15 minutes. `FailurePolicy` on the attribute replaces it. |
| Job | The attempt fails. | Your `FailurePolicy`. There is no default: a job without one stops the start. |

- A job returns its error, and only an `UnavailableError` or a `RateLimitedError` retries.
- A consumer throws: call `GetValueOrThrow()` or `ThrowIfFailed()` on a result.
- Never write a retry loop in a handler. `NoRetryFailurePolicy` turns the retries off. A job whose host dies still runs again, unless you also set [`OnNodeDeath`](jobs/failures.md#node-death-policy-onnodedeath).
- To end a thrown error at once, add `.FailOn<ConflictException>()` to the policy.

## Test it

The packages of the test project:

<!-- packages: tests/Headless.Feature.Demo.Tests.Integration/Headless.Feature.Demo.Tests.Integration.csproj -->
```text
Headless.Messaging.Testing
Headless.Permissions.Testing
Headless.Testing
Headless.Testing.AspNetCore
Microsoft.AspNetCore.Mvc.Testing
xunit.v3.mtp-v2
```

<!-- snippet: tests/Headless.Feature.Demo.Tests.Integration/DemoFixture.cs#fixture -->
```csharp
using System.Net.Http.Headers;
using Headless.Hosting;
using Headless.Messaging.Testing;
using Headless.Permissions;
using Headless.Security;
using Headless.Testing.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shop.Orders;

namespace Tests;

[CollectionDefinition(nameof(DemoCollection))]
public sealed class DemoCollection : ICollectionFixture<DemoFixture>;

/// <summary>Runs the demo host as it ships, on its own SQLite file. Each test works in a tenant of its own.</summary>
public sealed class DemoFixture : IAsyncLifetime
{
    public const string ClerkRole = "clerk";

    private const string _Issuer = "tests";
    private static readonly SymmetricSecurityKey _SigningKey = new(new byte[32]);

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("headless-feature-demo-");

    public DemoFixture()
    {
        App = new HeadlessTestServer<Program>(
            services =>
            {
                services.AddMessagingTestHarness();
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidIssuer = _Issuer,
                        ValidAudience = _Issuer,
                        IssuerSigningKey = _SigningKey,
                        RoleClaimType = UserClaimTypes.Roles,
                    }
                );
            },
            web => web.UseSetting("ConnectionStrings:Shop", $"Data Source={Path.Join(_directory.FullName, "shop.db")}")
        )
        {
            // The job store compares a due time with the database's clock, which is the real one.
            InitialTimeProvider = TimeProvider.System,
        };
    }

    public HeadlessTestServer<Program> App { get; }

    public async ValueTask InitializeAsync() => await App.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }

    /// <summary>A client of a user who holds both order permissions.</summary>
    public async Task<HttpClient> CreateClerkAsync(string? tenantId, CancellationToken cancellationToken)
    {
        await App.ExecuteScopeAsync(
            services =>
                services
                    .GetRequiredService<IPermissionManager>()
                    .SetAndCommitAsync(
                        [OrderPermissions.View, OrderPermissions.Place],
                        PermissionGrantProviderNames.Role,
                        ClerkRole,
                        isGranted: true,
                        cancellationToken
                    ),
            tenantId
        );

        return CreateClient(tenantId, ClerkRole);
    }

    public HttpClient CreateClient(string? tenantId, string? role = null)
    {
        Dictionary<string, object> claims = new(StringComparer.Ordinal)
        {
            [UserClaimTypes.UserId] = Guid.NewGuid().ToString(),
        };

        if (tenantId is not null)
        {
            claims[UserClaimTypes.TenantId] = tenantId;
        }

        if (role is not null)
        {
            claims[UserClaimTypes.Roles] = role;
        }

        var token = new JsonWebTokenHandler().CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = _Issuer,
                Audience = _Issuer,
                Claims = claims,
                SigningCredentials = new SigningCredentials(_SigningKey, SecurityAlgorithms.HmacSha256),
            }
        );

        var client = App.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return client;
    }
}
```

The test project sets `<OutputType>Exe</OutputType>`, takes `xunit.v3.mtp-v2` 4.x, and has `Xunit` and `AwesomeAssertions` as global usings. The test class starts so:

<!-- snippet: tests/Headless.Feature.Demo.Tests.Integration/OrderFeatureTests.cs#test-class -->
```csharp
using System.Net;
using System.Net.Http.Json;
using Headless.Caching;
using Headless.Jobs;
using Headless.Messaging.Testing;
using Headless.Permissions.Testing;
using Headless.Settings;
using Headless.Testing;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticAssets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shop.Orders;

namespace Tests;

[Collection(nameof(DemoCollection))]
public sealed class OrderFeatureTests(DemoFixture fixture) : TestBase
{
    private readonly string _tenant = Guid.NewGuid().ToString("N");

    private HeadlessTestServer<Program> App => fixture.App;

    private MessagingTestHarness Messages => App.Services.GetRequiredService<MessagingTestHarness>();
```

`TestBase` gives `AbortToken`. `_GetAsync`, `_PlaceAsync`, `_ReadAsync`, and `_WaitUntilConfirmedAsync` are small helpers of the class: a request through the client, or a query through `App.ExecuteScopeAsync(..., tenantId)`.

<!-- snippet: tests/Headless.Feature.Demo.Tests.Integration/OrderFeatureTests.cs#feature-test -->
```csharp
[Fact]
public async Task should_run_every_part_of_the_feature_when_an_order_is_placed()
{
    using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);

    using var response = await clerk.PostAsJsonAsync("/orders", new PlaceOrder("A-1", "pen", 3), AbortToken);

    response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(AbortToken));
    var placed = (await response.Content.ReadFromJsonAsync<OrderView>(AbortToken))!;
    response.Headers.Location!.ToString().Should().EndWith($"/orders/{placed.Id}");

    // The job confirms the order.
    await _WaitUntilConfirmedAsync(placed.Id);
    (await _GetAsync(clerk, placed.Id, AbortToken)).IsConfirmed.Should().BeTrue();

    // The consumer counts the message.
    await Messages.WaitForConsumedAsync<OrderPlaced>(x => x.OrderId == placed.Id, cancellationToken: AbortToken);
    (await _ReadAsync(db => db.ProductSales.ToListAsync(AbortToken)))
        .Should()
        .ContainSingle()
        .Which.Quantity.Should()
        .Be(3);

    // The domain event handler wrote its row once, although the unit's block can run twice.
    (await _ReadAsync(db => db.OrderHistory.ToListAsync(AbortToken)))
        .Should()
        .ContainSingle()
        .Which.OrderId.Should()
        .Be(placed.Id);
}
```

Write this one for every endpoint that takes the id of a tenant's record:

<!-- snippet: tests/Headless.Feature.Demo.Tests.Integration/OrderFeatureTests.cs#tenant-test -->
```csharp
[Fact]
public async Task should_answer_another_tenants_order_exactly_like_a_missing_one()
{
    using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);
    using var stranger = await fixture.CreateClerkAsync($"{_tenant}-other", AbortToken);
    var order = await _PlaceAsync(clerk, new PlaceOrder("A-1", "pen", 1));
    await _GetAsync(clerk, order.Id, AbortToken); // the cache holds the owner's view

    await TenantIsolationHttpAssertions.ShouldAnswerNotFoundAcrossTenantsAsync(
        stranger,
        $"/orders/{order.Id}",
        $"/orders/{Guid.NewGuid()}",
        cancellationToken: AbortToken
    );

    using var response = await stranger.GetAsync($"/orders/{order.Id}", AbortToken);
    await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
        response,
        HttpStatusCode.NotFound,
        OrderErrors.Codes.NotFound,
        cancellationToken: AbortToken
    );
}
```

Write this one once for the host. It finds an endpoint without a permission, a request without a validator, and an error code no endpoint declares:

<!-- snippet: tests/Headless.Feature.Demo.Tests.Integration/OrderFeatureTests.cs#endpoint-test -->
```csharp
[Fact]
public async Task should_declare_what_every_endpoint_needs()
{
    // The host's own OpenAPI document and static files are behind its fallback policy.
    await EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(App.Services, options =>
        options.Exclude = endpoint =>
            endpoint.Metadata.GetMetadata<StaticAssetDescriptor>() is not null
            || endpoint is RouteEndpoint { RoutePattern.RawText: "/openapi/{documentName}.json" or "{**path:file}" }
    );
    EndpointAssertions.ShouldBeValid(App.Services, options =>
        options
            .RequireValidators(typeof(PlaceOrder).Assembly)
            .AllowWithoutValidator(typeof(GetOrder))
            .RequireErrorCodes(typeof(OrderErrors).Assembly)
    );
}
```

## Before you call it done

1. Build the host with `-p:UpdateAppMap=true` once, commit the `AppMap.txt` it writes, and read it: every class you wrote is a line in it. A class that is missing there is not registered. Later builds fail when the file and the code differ.
2. Fix each build error by its section in [Diagnostics](diagnostics.md). Never suppress one to get past it: the class it names is then not registered.
3. Run the tests. Beside the three above, write one that a command refused after it published leaves no message and no job: send a duplicate, then a good one, wait until the good one is consumed, and look for the duplicate's.
4. Run `dotnet Shop.Api.dll check`. It proves the wiring without serving a request.

[Wiring mistakes](diagnostics.md#wiring-mistakes) lists what goes wrong most, and what catches each.

## Where to read more

The guides of the installed version are on disk. `dotnet msbuild <project> -getProperty:HeadlessDocsPath` prints their folder.

| You need | Read |
| --- | --- |
| Anything not in this card | The [task router](index.md#task-router) |
| Tenants from a host name or route, or code that serves every tenant | [Multi-tenancy](multi-tenancy.md) |
| Sign-in, sessions, and tokens | [Authentication](authentication.md) |
| Paging, soft delete, audit fields, row locks, and concurrency | [ORM](orm.md) |
| A unit across two contexts, or one over raw SQL | [Unit of Work](unit-of-work.md) |
| Batches, ordering, or a message from another system | [Messaging](messaging.md) |
| Progress, chains, and overlap of jobs, or one you can move or cancel by a key | [Jobs](jobs.md) |
| A capability that is on or off for a tenant | [Features](features.md) |
| A lock, a lease, or an idempotent operation | [Choosing a coordination primitive](index.md#choosing-a-coordination-primitive) |
| MVC controllers instead of endpoint groups | [API](api.md) |
