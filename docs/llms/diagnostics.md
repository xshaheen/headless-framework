---
domain: Diagnostics
packages:
---

# Headless diagnostics

> What each build diagnostic from a Headless generator or analyzer means, the code that causes it, and the code that fixes it.

Search this file for the ID in the build output. Each rule has one section headed by its ID, so `## HF001` is at `#hf001`, and every rule's help link points there.

| IDs | Reported by | Namespaces the snippets assume |
| --- | --- | --- |
| `HA003`–`HA035` | `Headless.Checks`, the module generator | `Headless.Api`, `Headless.Domain`, `Headless.Hosting`, `Headless.Mediator`, `Headless.Messaging`, `FluentValidation`, `Microsoft.Extensions.DependencyInjection` |
| `HE001`–`HE008` | `Headless.Checks`, the module generator and analyzers | `Headless.Api`, `Headless.Hosting`, `Headless.Primitives`, `Microsoft.AspNetCore.Builder`, `Microsoft.AspNetCore.Routing`, `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Hosting` |
| `HF001`–`HF027` | `Headless.Checks`, the module generator | `Headless.Jobs`, `Headless.Reliability` |
| `HF1000`–`HF1016` | `Headless.Primitives.Generator` | `Headless.Primitives.Generator`, `Headless.Primitives` |
| `HF2001`–`HF2010` | `Headless.Checks`, the unit-of-work analyzers | `Headless.UnitOfWork`, `Headless.Messaging`, `Headless.Jobs`, `Headless.DistributedLocks`, `Headless.Emails`, `Headless.Fencing`, `Headless.Idempotency`, `Headless.Permissions`, `Headless.Settings`, `Headless.Features`, `Microsoft.EntityFrameworkCore` |
| `HF3001`–`HF3008` | `Headless.Checks`, the analyzers | `Headless.Primitives`, `Headless.Api`, `Headless.Caching`, `Headless.DistributedLocks`, `Headless.Emails`, `Headless.Permissions`, `Headless.UnitOfWork`, `Microsoft.AspNetCore.Http`, `Microsoft.AspNetCore.Http.HttpResults`, `Microsoft.EntityFrameworkCore`, and the project's root namespace, where a catalog's classes are generated |
| `HM001`–`HM015` | `Headless.Checks`, the module generator | `Headless.Messaging`, `Headless.Reliability` |
| `HRESX001`–`HRESX101` | `Headless.Resources.Generator` | `Headless.Mediator`, `Headless.Primitives`, `FluentValidation`, and the project's root namespace, where a catalog's classes are generated |

The snippets also assume implicit usings. The first line of a `json` block names its file: leave that line out of the file, because a catalog takes no comments. Where a rule is about several projects, the first line of each block names the project and the file. A project has a [generated module](core.md#generated-module) only when it declares one. A snippet that shows no declaration assumes one; a snippet shows it where the code names the module.

`Headless.Checks` reaches every C# project that references a Headless package with these rules, also through another package. A project whose references hold none of a rule's types pays nothing for that rule. These rules need Roslyn 5.12 or later, the compiler of the .NET 11 SDK or Visual Studio 2026 18.12, which a `net11.0` project already builds with. An error means the build refuses a declaration, or the code throws. A warning means the code compiles and is likely wrong. Change a rule's severity per ID in `.editorconfig`: `dotnet_diagnostic.HF3001.severity = error`. HA020 to HA023 are about compiled references and have no place in your source, so a section such as `[*.cs]` does not reach them: write their line in a [global analyzer config](https://learn.microsoft.com/dotnet/fundamentals/code-analysis/configuration-files#global-analyzerconfig), a `.globalconfig` file.

A source generator leaves the declaration it rejects out of the code it writes, also when the rule is only a warning, as [HE005](#he005) is. `#pragma warning disable`, `NoWarn`, and `.editorconfig` hide the message and do not bring the declaration back, so suppressing such a rule leaves a registration missing with nothing to say so.

## Wiring mistakes

These are 22 mistakes that applications made in their registration code, their pipeline, and their setup. Every one compiled when it was made. The **Caught** column says what finds it today:

- **No longer possible:** the framework registers or orders the part itself.
- **Build**, **start**, or **first use:** a diagnostic, a host that refuses to start, or a first call that throws. The message names the fix.
- **Nothing:** a correct program can look the same, so a check would report it too. Look for these by hand when you review a host.

Of the 22, 3 are no longer possible, the build catches 3, 5 stop the start, 1 throws at first use, and 10 are caught by nothing. The build also catches a module that nobody adds: [HA021](#ha021).

| # | Mistake | Caught | Do this |
| --- | --- | --- | --- |
| 1 | A setting value provider is added before `AddHeadlessSettings`, and lands at the wrong place in the chain | No longer possible | Name its neighbor with `AddSettingValueProviderBelow`. The order of the two calls does not matter. |
| 2 | The application registers its authorization result handler after `AddHeadless`, and the 403 loses its reason | No longer possible | Register the handler anywhere. |
| 3 | Response caching runs before CORS, or compression runs inside idempotency | Build: [HE008](#he008), for two calls on one builder in one method. A cache before CORS counts only when `UseCors` has a policy. An order that is right for some host is not reported | Call `UseHeadless()` first, and add the rest in the [standard order](api.md#standard-middleware-order). |
| 4 | A connection string is read while the services are registered, so a test or an environment cannot replace it | Nothing: a value that decides what to register has to be read this early | Read it inside the options callback, as [the card](card.md#the-host) does. |
| 5 | `new Uri(value)` in registration code throws before the options validator runs | Nothing names the setting: the start fails with the message of .NET. The same call is right for an address that is fixed in the code | Bind the value to an options class with a validator, and build the `Uri` where it is used. |
| 6 | A hand-written bootstrap logger stays detached, so the failures of the start are lost | Nothing: an application may keep a logger of its own | Use [`HeadlessBootstrapLogger`](logging.md) with `AddHeadlessLogging()`. |
| 7 | A permission grant has a provider key that is longer than its column | First use: the write throws an `ArgumentException` that names the option to raise, before the database sees the row. The key comes from data, so no earlier check can know it | Set `PermissionGrantsProviderKeyMaxLength` to your longest key. Settings and features have the same limit and the same check. |
| 8 | A required child has no filter for its soft-deleted parent, so a query of the child still returns it | Nothing: EF Core logs a warning when it builds the model. A correct model can look the same, such as a role link without a tenant filter, because sign-in reads it before the tenant is known | Give the child the matching query filter, or make `PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning` throw with `ConfigureWarnings`. |
| 9 | A hand-written CORS policy does not expose `Location`, `Retry-After`, or `Idempotent-Replayed` | Nothing: a policy may leave them out on purpose | Use [`AddHeadlessCors`](api/cors.md#cors), or pass `HeadlessCorsOptions.FrameworkExposedHeaders`. |
| 10 | A validator of a command has its message as English text in `WithMessage`, so it has no translation | Build: the warning [HRESX101](#hresx101), when the catalogs of the project have two or more languages, and the rule has no `WithErrorCode`. In one language the text is a normal choice | Give the rule an error of the catalog with `WithError(() => OrderErrors.X())`. |
| 11 | The same, in the shared rules of a catalog or a lookup | Build, as in 10, when the rules are in a project with a catalog. Nothing in a project without one: the build cannot know that its callers translate | The same as in 10. |
| 12 | A validator misses a rule across two fields, or the maximum length of a column | Nothing: a rule that is missing says nothing, and the limit may hold for another reason. `EndpointAssertions` finds a request without any validator | Write one rule for each column limit, from the same constant that the mapping uses. |
| 13 | A dashboard has no sign-in outside development | Start: `AddHeadlessDashboard` throws and names every way to sign in | Pick one of the [dashboard](dashboards.md) sign-in modes. |
| 14 | A hand-written authorization policy provider is registered as transient, and its cache is lost on every request | Nothing: a provider without a cache is right as transient | Write none. `AddHeadlessPermissions` registers one. |
| 15 | A singleton keeps the `Host` header of the first request, and builds every later address from it | Nothing: the class only sees a string, and a host with one address is right | Read the public address from options. |
| 16 | A global filter that does nothing, or a second health check of one database, runs on every request or probe | Nothing: both are legal | Mark the endpoint instead of adding a global filter, and turn off the check of the client package. |
| 17 | The readiness check of a store that only the worker uses holds back the API | Nothing: another host may be right to wait for the same store | [Remove the check](utilities.md#health-checks) with `RemoveHealthChecks`, or register the store only in the worker. |
| 18 | An entity raises a domain event in a host that has no dispatcher | First use, for an application's own events: the save throws a message naming `AddDomainEvents()` before it writes | Call `.AddDomainEvents()` on `AddHeadlessDbContext`, as [the card](card.md#the-host) does. The module of a project with a domain event handler registers the dispatcher too. |
| 19 | An exception handler needs problem details that nobody registered | No longer possible | Call `AddHeadless()`, which registers them. |
| 20 | A test removes the hosted services that also create the tables | Start: a missing table stops it, and the message names `resources provision` | Use [`HeadlessTestServer`](testing.md), which runs the deploy steps itself. |
| 21 | A missing setting makes a deployed host fall back to the in-memory cache, locks, and transport | Start, for the locks and the transport: a [development-only rule](utilities.md#development-only-rules) stops the host. Nothing for a cache alone, which is a normal choice for one process | Throw when the setting is missing. Never fall back. |
| 22 | A blank broker address makes a deployed host fall back to in-memory messaging | Start, by the same rule | The same as in 21. |


## HA003

**Error.** Two classes of one project handle the same request with the same response type. Only one of them can be registered. Two classes in two different projects are [HA020](#ha020), in the build of the host that adds both.

**Wrong**

```csharp
public sealed record CancelOrder(Guid Id) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

public sealed class ForceCancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

Delete one, make it abstract if it is only a base class, or give it a request of its own.

```csharp
public sealed record CancelOrder(Guid Id) : IRequest;

public sealed record ForceCancelOrder(Guid Id) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

public sealed class ForceCancelOrderHandler : IRequestHandler<ForceCancelOrder>
{
    public ValueTask<Result> HandleAsync(ForceCancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The second class is not registered.

## HA004

**Error.** A request handler is generic, or is nested in a generic type, and no class of the project derives from it. Generated code has no type argument to register it with.

**Wrong**

```csharp
public sealed record DeleteEntity<TEntity>(Guid Id) : IRequest;

public sealed class DeleteHandler<TEntity> : IRequestHandler<DeleteEntity<TEntity>>
{
    public ValueTask<Result> HandleAsync(DeleteEntity<TEntity> request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

Make it non-generic, or make it abstract and derive one non-generic handler for each request.

```csharp
public sealed record DeleteEntity<TEntity>(Guid Id) : IRequest;

public abstract class DeleteHandler<TEntity> : IRequestHandler<DeleteEntity<TEntity>>
{
    public ValueTask<Result> HandleAsync(DeleteEntity<TEntity> request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

public sealed record Order(Guid Id);

public sealed class DeleteOrderHandler : DeleteHandler<Order>;
```

**Suppress:** never. The class is not registered. A base that only other projects derive from is declared `abstract`, which is not reported.

## HA005

**Error.** A request handler, its request, or its response is `private`, `protected`, or `file`-local, or is nested in such a type. Generated code cannot name it.

**Wrong**

```csharp
public sealed record CancelOrder(Guid Id) : IRequest;

file sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

Make each of them `public` or `internal`.

```csharp
public sealed record CancelOrder(Guid Id) : IRequest;

internal sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The handler is not registered. A project that [registers its handlers by hand](mediator.md#register-handlers-without-a-module) declares no `IModule` class instead.

## HA006

**Error.** A request or a request handler is a struct. The rule needs a handler, so a struct request with no handler is not reported.

**Wrong**

```csharp
public record struct CancelOrder(Guid Id) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

Declare it as a class or a record class.

```csharp
public sealed record CancelOrder(Guid Id) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The handler is not registered.

## HA008

**Warning.** The constructor of a [domain event handler](core.md#dispatching-domain-events) takes the same `IDomainEventHandler<T>` that the class implements, as a decorator does, or a collection of them, as a composite does. The container cannot choose the handler it wraps, so the module leaves the class out, and it does not run for that event. A class that takes a handler of another event is registered and not reported.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid Id);

public sealed class OrderPlacedHandler : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}

public sealed class LoggedHandler(IDomainEventHandler<OrderPlaced> inner) : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        inner.HandleAsync(context, cancellationToken);
}
```

**Right**

A class that wraps no handler does not need the parameter: take it away, and the module registers the class. Register a decorator by hand, after the module, and suppress the warning on the class. `TryDecorateWith` of `Headless.Hosting` wraps every handler registered for exactly that event and replaces its registration, so no handler runs twice.

```csharp
using Headless.Hosting;

public sealed record OrderPlaced(Guid Id);

public sealed class OrderPlacedHandler : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}

#pragma warning disable HA008 // AddOrders registers it
public sealed class LoggedHandler(IDomainEventHandler<OrderPlaced> inner) : IDomainEventHandler<OrderPlaced>
#pragma warning restore HA008
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        inner.HandleAsync(context, cancellationToken);
}

public sealed partial class OrdersModule : IModule;

public static class SetupOrders
{
    public static void AddOrders(IServiceCollection services)
    {
        services.AddModule<OrdersModule>();
        services.TryDecorateWith<IDomainEventHandler<OrderPlaced>>((inner, _) => new LoggedHandler(inner));
    }
}
```

`AddDomainEventHandler<OrderPlaced, LoggedHandler>()` is no way out. The class then depends on itself, and the first event throws the container's circular dependency error, which names `IDomainEventHandler<OrderPlaced>` and not the fix. When another handler of the event is registered after it, there is no error: the class wraps that handler, which then runs twice.

**Suppress:** fair when the class is a decorator that you register by hand, as above.

## HA009

**Error.** The build cannot complete a class that implements `IModule`. A [generated module](core.md#generated-module) is a top-level, non-generic, non-abstract `partial` class, `public` or `internal`, with no `Register` method of its own. A non-partial type that already writes its own `Register` method is treated as a hand-written module and left alone. The message names the class and says what is wrong. The project has no module until it is corrected, so nothing it declares is registered.

**Wrong**

```csharp
namespace Orders.Application;

public sealed class OrdersModule : IModule;
```

**Right**

```csharp
namespace Orders.Application;

public sealed partial class OrdersModule : IModule;
```

**Suppress:** never. Either fix the `partial` declaration for generation or remove `partial` and write `Register` by hand.

## HA010

**Error.** Two classes of one project implement `IModule`, and a project has one [generated module](core.md#generated-module). The build registers everything into the class whose full name sorts first, and nothing into the other one.

**Wrong**

```csharp
namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

public sealed partial class ReportingModule : IModule;
```

**Right**

Keep one. A feature that needs a module of its own goes into a project of its own.

```csharp
namespace Orders.Application;

public sealed partial class OrdersModule : IModule;
```

**Suppress:** never. Nothing is registered into the second class.

## HA014

**Error.** A domain event handler is generic, or is nested in a generic type, and no class of the project derives from it. Generated code has no type argument to register it with. The one generic handler the module does register is a handler of every event: a class with one type parameter `T` that implements `IDomainEventHandler<T>`. That class is reported when another handler derives from it, because it would run beside the derived one.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid Id);

public sealed class OrderPlacedHandler<TChannel> : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
```

**Right**

Make it non-generic, make it abstract and derive a non-generic handler from it, or handle every event.

```csharp
public sealed record OrderPlaced(Guid Id);

public abstract class OrderPlacedHandler<TChannel> : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}

public sealed class EmailChannel;

public sealed class OrderPlacedEmailHandler : OrderPlacedHandler<EmailChannel>;

// Handles every event.
public sealed class EventLog<T> : IDomainEventHandler<T>
    where T : class
{
    public ValueTask HandleAsync(EventContext<T> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
```

**Suppress:** never. The class is not registered. A base that only other projects derive from is declared `abstract`, which is not reported.

## HA015

**Error.** A domain event handler or its event is `private`, `protected`, or `file`-local, or is nested in such a type. Generated code cannot name it.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid Id);

file sealed class OrderPlacedHandler : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
```

**Right**

Make both of them `public` or `internal`.

```csharp
public sealed record OrderPlaced(Guid Id);

internal sealed class OrderPlacedHandler : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
```

**Suppress:** never. The handler is not registered. A project that [registers its handlers by hand](core.md#registering-a-handler-by-hand) declares no `IModule` class instead.

## HA016

**Error.** A domain event or a domain event handler is a struct. The compiler rejects a struct event too, with CS0452.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid Id);

public readonly struct OrderPlacedHandler : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
```

**Right**

Declare it as a class or a record class.

```csharp
public sealed record OrderPlaced(Guid Id);

public sealed class OrderPlacedHandler : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
```

**Suppress:** never. The handler is not registered.

## HA017

**Error.** A domain event handler handles an abstract class, an interface, or `object`. An event reaches only the handlers of its exact type, and no event has one of these types, so the handler would never run.

**Wrong**

```csharp
public abstract record OrderEvent(Guid Id);

public sealed record OrderPlaced(Guid Id) : OrderEvent(Id);

public sealed class OrderAudit : IDomainEventHandler<OrderEvent>
{
    public ValueTask HandleAsync(EventContext<OrderEvent> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
```

**Right**

Implement `IDomainEventHandler` for each concrete event, or give the class one type parameter and handle every event, as in [HA014](#ha014).

```csharp
public abstract record OrderEvent(Guid Id);

public sealed record OrderPlaced(Guid Id) : OrderEvent(Id);

public sealed record OrderCancelled(Guid Id) : OrderEvent(Id);

public sealed class OrderAudit : IDomainEventHandler<OrderPlaced>, IDomainEventHandler<OrderCancelled>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    public ValueTask HandleAsync(EventContext<OrderCancelled> context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
```

**Suppress:** never. The handler is not registered.

## HA019

**Warning.** The [generated module](core.md#generated-module) cannot register a validator of a mediator request, or a permission, setting, or feature definition provider. Generated code cannot name the class, the container cannot create it, or it wraps another validator of the same type and both would run. Without a registration the request is not validated, or the definitions are missing, and nothing fails.

**Wrong**

```csharp
public sealed record PlaceOrder(string ProductId) : IRequest;

public sealed class PlaceOrderValidator : AbstractValidator<PlaceOrder>
{
    public PlaceOrderValidator(int maximumLength) => RuleFor(x => x.ProductId).MaximumLength(maximumLength);
}
```

**Right**

Make the class `public` or `internal` and let its constructor take services only. Or create it in a registration of your own, as here. For a validator that wraps another, see [how to put a decorator around a validator](core.md#validators-and-definition-providers).

```csharp
public sealed record PlaceOrder(string ProductId) : IRequest;

public sealed class PlaceOrderValidator : AbstractValidator<PlaceOrder>
{
    public PlaceOrderValidator(int maximumLength) => RuleFor(x => x.ProductId).MaximumLength(maximumLength);
}

public static class OrderSetup
{
    public static IServiceCollection AddOrders(this IServiceCollection services) =>
        services.AddSingleton<IValidator<PlaceOrder>>(new PlaceOrderValidator(maximumLength: 40));
}
```

**Suppress:** fair when another validator or provider creates the class, such as a base set of rules that one validator includes, or when another project registers it. It is also fair in a test project whose tests create their own validators and providers. A test project that needs no module declares none.

## HA020

**Warning.** Two projects of this host both declare a job, a message consumer, or a request handler with one identity, and the host runs the modules of both. A job is also owned by its argument type, a queue message by its one consumer, and a request by its one handler. The application would refuse to start. [HF005](#hf005), [HF011](#hf011), [HM002](#hm002), [HM004](#hm004), and [HA003](#ha003) report the same mistake inside one project.

**Wrong**

Two teams chose the same identity.

```csharp
// Orders.Application/CleanUpOrders.cs
using Headless.Jobs;
using Headless.Primitives;

namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

[Job("shop.clean-up")]
public sealed class CleanUpOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

```csharp
// Billing.Application/CleanUpInvoices.cs
using Headless.Jobs;
using Headless.Primitives;

namespace Billing.Application;

public sealed partial class BillingModule : IModule;

[Job("shop.clean-up")]
public sealed class CleanUpInvoices : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
builder.Services.AddModule<Billing.Application.BillingModule>();
```

**Right**

Give each one an identity of its own, or delete one. The message names both classes and their projects.

The rule compares what modules declare. A handler that you register by hand beside the one of a module fails at startup instead.

```csharp
// Orders.Application/CleanUpOrders.cs
using Headless.Jobs;
using Headless.Primitives;

namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

[Job("orders.clean-up")]
public sealed class CleanUpOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

```csharp
// Billing.Application/CleanUpInvoices.cs
using Headless.Jobs;
using Headless.Primitives;

namespace Billing.Application;

public sealed partial class BillingModule : IModule;

[Job("billing.clean-up")]
public sealed class CleanUpInvoices : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
builder.Services.AddModule<Billing.Application.BillingModule>();
```

**Suppress:** fair when the host adds one module or the other and never both, such as in the two branches of an `if`: the rule reads that a module is added and not under which condition. Exempt that one identity with the `HostCheckExemption` line in the message, not the rule. See [host checks](core.md#host-checks).

## HA021

**Warning.** The host references a project that has a [generated module](core.md#generated-module), and no project adds that module. Its endpoints are not mapped, its jobs and consumers never run, and its handlers are missing. Nothing else would report it: the application starts. The rule also covers the host's own module, and an application that calls `UseHeadless()` and adds no module at all. A worker or a console application that adds no module at all is not checked, because a migration tool looks the same.

A module that holds only [permission, setting, or feature keys](core.md#keys-that-nothing-defines) does nothing in a host that cannot use them. The rule reports such a module only when the host references `Headless.Permissions`, `Headless.Settings`, or `Headless.Features`, whichever checks one of its keys. The message then says what is lost: the start does not check those keys. In the same way, a module that holds only [message topics](messaging/publishing.md#which-topics-a-host-knows) is reported only when the host references `Headless.Messaging`.

**Wrong**

```csharp
// Orders.Application/CancelOrder.cs
namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

public sealed record CancelOrder(Guid Id) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Billing.Application/PayInvoice.cs
namespace Billing.Application;

public sealed partial class BillingModule : IModule;

public sealed record PayInvoice(Guid Id) : IRequest;

public sealed class PayInvoiceHandler : IRequestHandler<PayInvoice>
{
    public ValueTask<Result> HandleAsync(PayInvoice request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
```

**Right**

Add the module, in the host or in a project that the host calls. The message names the line.

The rule can be wrong where the host does not reference every project it runs, such as with `DisableTransitiveProjectReferences`: an `AddModule` in such a project is out of its sight. Reference that project in the host.

```csharp
// Orders.Application/CancelOrder.cs
namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

public sealed record CancelOrder(Guid Id) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Billing.Application/PayInvoice.cs
namespace Billing.Application;

public sealed partial class BillingModule : IModule;

public sealed record PayInvoice(Guid Id) : IRequest;

public sealed class PayInvoiceHandler : IRequestHandler<PayInvoice>
{
    public ValueTask<Result> HandleAsync(PayInvoice request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
builder.Services.AddModule<Billing.Application.BillingModule>();
```

An `internal` module can be added by its own project only. Call `services.AddModule<BillingModule>()` in a setup method of that project, and call that method in the host.

**Suppress:** fair when this host leaves the feature out on purpose, such as a worker that runs the jobs and maps no endpoints. Exempt that one module, so the next forgotten one is still reported:

```csharp
[assembly: HostCheckExemption("HA021", typeof(Billing.Application.BillingModule), "The billing host runs it.")]
```

## HA022

**Warning.** A project of this host sends a request through `ISender`, or maps it to an endpoint with `MapPost<TRequest>` or a sibling, and no project that the host references handles it. The send throws when it runs.

**Wrong**

```csharp
// Orders.Contracts/CancelOrder.cs
namespace Orders.Contracts;

public sealed record CancelOrder(Guid Id) : IRequest;
```

```csharp
// Orders.Application/ExpireOrders.cs
using Orders.Contracts;

namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

public sealed record ExpireOrder(Guid Id) : IRequest;

public sealed class ExpireOrderHandler(ISender sender) : IRequestHandler<ExpireOrder>
{
    public ValueTask<Result> HandleAsync(ExpireOrder request, CancellationToken cancellationToken) =>
        sender.Send(new CancelOrder(request.Id), cancellationToken);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
```

**Right**

Write the handler, or reference the project that has it and add its module.

```csharp
// Orders.Contracts/CancelOrder.cs
namespace Orders.Contracts;

public sealed record CancelOrder(Guid Id) : IRequest;
```

```csharp
// Orders.Application/ExpireOrders.cs
using Orders.Contracts;

namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

public sealed record ExpireOrder(Guid Id) : IRequest;

public sealed class ExpireOrderHandler(ISender sender) : IRequestHandler<ExpireOrder>
{
    public ValueTask<Result> HandleAsync(ExpireOrder request, CancellationToken cancellationToken) =>
        sender.Send(new CancelOrder(request.Id), cancellationToken);
}

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
```

A handler counts wherever it is: in a module, in `AddRequestHandler<...>()`, or in a project that declares no module. A registration of the interface alone, such as `AddScoped<IRequestHandler<CancelOrder>, CancelOrderHandler>()`, does not count, because the send throws without `AddRequestHandler<CancelOrder, Result, CancelOrderHandler>()`. A handler of a module that nobody adds counts too: [HA021](#ha021) names that mistake, and an exemption from HA021 covers the module's requests with it.

The rule is silent about a request it cannot name, such as one that is sent as an `IRequest` parameter. It reads the request and not the response type, so a request with two response types counts as handled when one of them is.

The rule can be wrong where the host does not reference every project it runs, such as with `DisableTransitiveProjectReferences`: a handler in such a project is out of its sight. Reference that project in the host.

**Suppress:** fair when this host never runs the code that sends the request, or when a plugin loaded at run time handles it. Exempt that one request with the `HostCheckExemption` line in the message. See [host checks](core.md#host-checks).

## HA023

**Warning.** A referenced project was built with a version of the Headless packages that states its facts in a format this build cannot read. The host cannot see what that project declares, adds, or handles. So HA020 leaves it out, and HA021 and HA022 report nothing at all, because the missing line may be there.

No source code causes this rule. The message says which side is behind:

- **An older format:** update the Headless packages of the named project and build it again. For a package you do not own, install a newer version of it.
- **A newer format:** update the Headless packages of the host to the version the named project has.

Keep every project of a solution on one version of the Headless packages, for example in `Directory.Packages.props`, and the rule never reports.

**Suppress:** fair while you wait for a new version of a package you do not own. Exempt that one project with the `HostCheckExemption` line in the message. HA021 and HA022 stay silent until its facts can be read.

## HA024

**Warning.** A `HostCheckExemption` line excuses nothing: the check reports nothing of that name any more, no host check has that ID, the reason is empty, or the project is one where the [host checks](core.md#host-checks) do not run. A stale line would hide the next mistake about the same name.

**Wrong**

The host adds the module, so there is nothing to exempt.

```csharp
// Orders.Application/CancelOrder.cs
namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

public sealed record CancelOrder(Guid Id) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
[assembly: HostCheckExemption("HA021", typeof(Orders.Application.OrdersModule), "The orders host runs it.")]

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
```

**Right**

Delete the line, or correct its ID, name, or reason.

```csharp
// Orders.Application/CancelOrder.cs
namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

public sealed record CancelOrder(Guid Id) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
```

**Suppress:** never. Deleting the line changes nothing else.

## HA030

**Error.** A message topic carries an interface, an abstract class, or `object`. A message does not record which type was sent, so a consumer could not read it back.

**Wrong**

```csharp
public abstract record OrderEvent(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderEvent> Changed = new("orders.changed");
}
```

**Right**

Declare one topic for each concrete message. For one message with several shapes, use one concrete record that holds the abstract type as a property.

```csharp
public sealed record OrderPlaced(Guid OrderId);

public sealed record OrderCancelled(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
    public static readonly CommittedTopic<OrderCancelled> Cancelled = new("orders.cancelled");
}
```

**Suppress:** never. The topic throws when its class loads.

## HA031

**Error.** Two topics in one project carry the same message type. A consumer names only its message type and subscribes to one name, so it would never get what is published to the other.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
    public static readonly SignalTopic<OrderPlaced> PlacedHint = new("orders.placed-hint");
}
```

**Right**

Keep one topic and use it everywhere. When two destinations carry the same fields, declare a message type for each.

```csharp
public sealed record OrderPlaced(Guid OrderId);

public sealed record OrderPlacedHint(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
    public static readonly SignalTopic<OrderPlacedHint> PlacedHint = new("orders.placed-hint");
}
```

**Suppress:** never. The host refuses the second topic when it starts.

## HA032

**Error.** The [generated module](core.md#generated-module) cannot register a topic, so no consumer of its message would find the name. The message says why. Either the field or a class around it is private or protected, is `file`-local, or is generic, or the field has the type `object` or `dynamic`.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid OrderId);

public sealed class OrderService
{
    private static readonly CommittedTopic<OrderPlaced> _Placed = new("orders.placed");
}
```

**Right**

Give the field its topic type. Make it `internal`, or `public` when another project publishes or consumes the message. Put it in a class that is neither private nor generic.

```csharp
public sealed record OrderPlaced(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
}
```

**Suppress:** never. The topic is not registered, and a consumer of its message fails the start.

## HA033

**Warning.** Two projects of this host declare different topics for one message type. A consumer names only its message type and subscribes to one name, so the application does not start. [HA031](#ha031) reports two topics in one project.

**Wrong**

```csharp
// Orders.Contracts/OrderPlaced.cs
namespace Orders.Contracts;

public sealed partial class ContractsModule : IModule;

public sealed record OrderPlaced(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
}
```

```csharp
// Billing.Application/OnOrderPlaced.cs
using Orders.Contracts;

namespace Billing.Application;

public sealed partial class BillingModule : IModule;

public static class BillingTopics
{
    public static readonly CommittedTopic<OrderPlaced> OrderPlaced = new("order-placed");
}

[BusConsumer("orders.on-placed")]
public sealed class OnOrderPlaced : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Contracts.ContractsModule>();
builder.Services.AddModule<Billing.Application.BillingModule>();
```

**Right**

Keep the topic of the project that owns the message, and use that field everywhere.

```csharp
// Orders.Contracts/OrderPlaced.cs
namespace Orders.Contracts;

public sealed partial class ContractsModule : IModule;

public sealed record OrderPlaced(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
}
```

```csharp
// Billing.Application/OnOrderPlaced.cs
using Orders.Contracts;

namespace Billing.Application;

public sealed partial class BillingModule : IModule;

[BusConsumer("orders.on-placed")]
public sealed class OnOrderPlaced : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Contracts.ContractsModule>();
builder.Services.AddModule<Billing.Application.BillingModule>();
```

Two topics of the same kind with the same name are one topic, so the rule does not report them.

**Suppress:** fair when the host adds one of the two modules and never both. Exempt that one message with the `HostCheckExemption` line in the message. See [host checks](core.md#host-checks).

## HA035

**Warning.** A project of this host consumes a message, and no project that the host references declares a topic for it. The consumer cannot know the name to subscribe to, so the application does not start.

**Wrong**

```csharp
// Orders.Application/OnOrderPlaced.cs
namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("orders.on-placed")]
public sealed class OnOrderPlaced : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
```

**Right**

Declare the topic in the project that owns the message type. The error prints the line.

```csharp
// Orders.Application/OnOrderPlaced.cs
namespace Orders.Application;

public sealed partial class OrdersModule : IModule;

public sealed record OrderPlaced(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
}

[BusConsumer("orders.on-placed")]
public sealed class OnOrderPlaced : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

```csharp
// Shop.Api/Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddModule<Orders.Application.OrdersModule>();
```

When another service publishes the message and you share no project with it, declare the topic beside your consumer, with the publisher's name and kind.

A `Message(topic, ...)` contract counts as a declaration, in the host or in any project it references. So does a topic of a module that nobody adds, because [HA021](#ha021) names that mistake. The rule says nothing when a declaration may be out of its sight: a `Message(...)` call whose message type it cannot name, or a reference that [HA023](#ha023) reports.

**Suppress:** fair when a plugin that is loaded at run time names the message. Exempt that one message with the `HostCheckExemption` line in the message.

## HE001

**Error.** A type that lists `IEndpointGroup` is abstract or is an interface, and no class in the project derives from it. Its endpoints are mapped nowhere. A base that a group of the same project derives from is not reported.

**Wrong**

```csharp
public abstract class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints) { }
}
```

**Right**

Make it a concrete class, or derive one from it.

```csharp
public sealed class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints) { }
}
```

**Suppress:** fair when only other projects derive from it, as with a base class that a library ships: put `#pragma warning disable HE001 // <why>` around the declaration. Anywhere else, never, because the group's routes are not mapped.

## HE002

**Error.** An endpoint group is generic, or is nested in a generic type, and no class in the project derives from it. Generated code has no type argument to map it with.

**Wrong**

```csharp
public sealed class CrudEndpoints<TEntity> : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints) { }
}
```

**Right**

Declare one closed group per route set. A shared generic helper is fine as long as it does not list `IEndpointGroup` itself. A generic base that a non-generic group derives from is not reported either.

```csharp
public sealed class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints) => CrudRoutes<Order>.Map(endpoints);
}

public static class CrudRoutes<TEntity>
{
    public static void Map(IEndpointRouteBuilder endpoints) { }
}

public sealed record Order(Guid Id);
```

**Suppress:** fair when only other projects derive from it, as with a base class that a library ships: put `#pragma warning disable HE002 // <why>` around the declaration. Anywhere else, never, because the group's routes are not mapped.

## HE003

**Error.** An endpoint group, or a type that contains it, is `private`, `protected`, or `file`-local. Generated code cannot name it.

**Wrong**

```csharp
file sealed class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints) { }
}
```

**Right**

```csharp
internal sealed class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints) { }
}
```

**Suppress:** never. The group's routes are not mapped.

## HE004

**Warning.** A Minimal API handler returns a raw `Result` or `Result<T>` from `MapGet`, `MapPost`, `MapPut`, `MapPatch`, `MapDelete`, `MapMethods`, `Map`, or `MapFallback`. ASP.NET Core cannot turn a result into a response. The rule reads the lambda, the method group, or the delegate type at the call.

**Wrong**

```csharp
public sealed record Order(Guid Id);

public static class OrderRoutes
{
    public static void MapRoutes(WebApplication app) => app.MapGet("orders/{id:guid}", (Guid id) => Find(id));

    private static Result<Order> Find(Guid id) => new Order(id);
}
```

**Right**

Convert the result. [Minimal API](api/minimal-api.md#design-constraints) has `ToCreatedHttpResult` and the other conversions.

```csharp
public sealed record Order(Guid Id);

public static class OrderRoutes
{
    public static void MapRoutes(WebApplication app) =>
        app.MapGet("orders/{id:guid}", (Guid id) => Find(id).ToHttpResult());

    private static Result<Order> Find(Guid id) => new Order(id);
}
```

The rule cannot see a handler held in a variable or parameter of type `Delegate`, one passed to your own mapping method, or a result that a conditional, a `switch`, or a cast turns into `object`. Such a handler fails at run time instead:

- A declared `Result` return type that the rule cannot see stops ASP.NET Core from building any endpoint, so every route answers 500.
- A handler that returns the result as `object` answers 500 on its own route.
- A handler held as a `RequestDelegate` answers an empty 200, even for a failure. [HF3001](#hf3001) reports it where it becomes one.

A lambda that takes only the `HttpContext` becomes a `RequestDelegate` in the `Map*` call, so this rule and HF3001 both report it there, and the fix is the same. To discard or store a result there, assign it: `_ = await service.PingAsync()` is not reported when the handler returns nothing.

**Suppress:** never. The route cannot answer with the result.

## HE005

**Warning.** An endpoint group runs the `Map` method of another type. It inherits `Map` from a type that is mapped itself, or from a base that another group already inherits from, so the same routes would map twice. Or it declares a `Map` of its own that never runs, because its base list does not name `IEndpointGroup`. The generated module leaves that group out, so the build passes and the routes of the group are not mapped.

**Wrong**

```csharp
public class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints) { }
}

public sealed class ArchivedOrderEndpoints : OrderEndpoints
{
    public static new void Map(IEndpointRouteBuilder endpoints) { }
}
```

**Right**

Add `IEndpointGroup` to the base list of the derived group and give it a `Map` method of its own.

```csharp
public class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints) { }
}

public sealed class ArchivedOrderEndpoints : OrderEndpoints, IEndpointGroup
{
    public static new void Map(IEndpointRouteBuilder endpoints) { }
}
```

**Suppress:** never. The group's routes are not mapped, or are not the ones it declares.

## HE008

**Warning.** A middleware is added before one that has to see the request first. The message names both calls, says what goes wrong, and says which call to move. The rule knows these pairs:

| Call | Comes after | Otherwise |
| --- | --- | --- |
| `UseHeadlessTenancy()` | `UseAuthentication()` | No request gets the tenant of its user |
| `UseResponseCaching()`, `UseOutputCache()` | `UseCors(...)` with a policy | A response from the cache has no CORS headers, also when the cache varies by `Origin` |
| `UseHeadlessHttpIdempotency()` | `UseResponseCompression()` | A retry gets the encoding that the first request accepted |

**Wrong**

```csharp
public static class Pipeline
{
    public static void Configure(WebApplication app)
    {
        app.UseHeadlessTenancy();
        app.UseAuthentication();
    }
}
```

**Right**

```csharp
public static class Pipeline
{
    public static void Configure(WebApplication app)
    {
        app.UseAuthentication();
        app.UseHeadlessTenancy();
    }
}
```

The rule compares calls on one builder in one method, in the order they are written. It cannot see a call inside another method, and it says nothing about branches that exclude each other, or about `UseCors()` without a policy. It also says nothing about an order that is right for some hosts, so check these yourself:

- `UseAuthorization()` before `UseAuthentication()` refuses every caller, except on an endpoint whose policy names its authentication schemes.
- `UseHeadlessHttpIdempotency()` before `UseAuthentication()` never sees the user, and before `UseAuthorization()` it replays a stored response without an authorization check. Both are right only for anonymous endpoints whose key does not come from the user.
- `UseHeadlessTenancy()` after `UseAuthorization()` breaks authorization that depends on the tenant.

The [standard middleware order](api.md#standard-middleware-order) is right for every host.

**Suppress:** fair when no request can reach the difference, such as a cache whose endpoints all disable CORS: suppress at the call and give that reason.

## HF001

**Error.** A `[Job]` class or its `IJob<TArgs>` argument type (or a type that contains it) is `private`, `protected`, or `file`-local, or otherwise inaccessible to generated code. The [generated module](core.md#generated-module) cannot name it.

**Wrong**

```csharp
[Job("orders.cleanup")]
file sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.cleanup")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered and never runs.

## HF003

**Error.** `Cron` is not a valid expression. A Headless cron expression has six fields and starts with seconds. A value that starts with `%` names a configuration key and is not checked at build time.

Month and day names follow the [cron rules](jobs/recurring.md#cron-expressions-and-time-zones).

**Wrong**

```csharp
[Job("orders.cleanup", Cron = "0 * * * *")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.cleanup", Cron = "0 0 * * * *")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF004

**Error.** The job identity is not `owner.name`: at least two dot-separated segments, no empty segment, no surrounding whitespace or control character, and at most 200 characters. The identity is stored with every job, so choose it to outlive the class name.

**Wrong**

```csharp
[Job("cleanup")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.cleanup")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF005

**Error.** Two `[Job]` classes in one project use the same identity. The [generated module](core.md#generated-module) registers no job of the project until the clash is gone.

**Wrong**

```csharp
[Job("orders.cleanup")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}

[Job("orders.cleanup")]
public sealed class ArchiveOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

To version one job, change `ContractVersion` on it instead of adding a second identity.

```csharp
[Job("orders.cleanup")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}

[Job("orders.archive")]
public sealed class ArchiveOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. No job in the project is registered.

## HF007

**Error.** A `[Job]` class is abstract or generic. The generated code cannot construct it.

**Wrong**

```csharp
[Job("orders.export")]
public sealed class ExportJob<TRow> : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.export")]
public sealed class ExportOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF008

**Error.** A `[Job]` class is nested inside another type. A job must be a top-level class.

**Wrong**

```csharp
public static class OrderJobs
{
    [Job("orders.cleanup")]
    public sealed class Cleanup : IJob
    {
        public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
```

**Right**

```csharp
[Job("orders.cleanup")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF009

**Error.** A `[Job]` class does not implement exactly one of `IJob` or `IJob<TArgs>`. One class is one job with one entry point.

**Wrong**

```csharp
public sealed record SendReceiptArgs(Guid OrderId);

[Job("orders.send-receipt")]
public sealed class SendReceipt
{
    public ValueTask<Result> HandleAsync(JobContext<SendReceiptArgs> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record SendReceiptArgs(Guid OrderId);

[Job("orders.send-receipt")]
public sealed class SendReceipt : IJob<SendReceiptArgs>
{
    public ValueTask<Result> HandleAsync(JobContext<SendReceiptArgs> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF011

**Error.** Two jobs take the same `TArgs` type. Scheduling picks the job from the argument type, so each type belongs to one job. The [generated module](core.md#generated-module) registers no job of the project until the clash is gone.

**Wrong**

```csharp
public sealed record OrderArgs(Guid OrderId);

[Job("orders.send-receipt")]
public sealed class SendReceipt : IJob<OrderArgs>
{
    public ValueTask<Result> HandleAsync(JobContext<OrderArgs> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

[Job("orders.archive")]
public sealed class ArchiveOrder : IJob<OrderArgs>
{
    public ValueTask<Result> HandleAsync(JobContext<OrderArgs> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record SendReceiptArgs(Guid OrderId);

public sealed record ArchiveOrderArgs(Guid OrderId);

[Job("orders.send-receipt")]
public sealed class SendReceipt : IJob<SendReceiptArgs>
{
    public ValueTask<Result> HandleAsync(JobContext<SendReceiptArgs> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

[Job("orders.archive")]
public sealed class ArchiveOrder : IJob<ArchiveOrderArgs>
{
    public ValueTask<Result> HandleAsync(JobContext<ArchiveOrderArgs> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. No job in the project is registered.

## HF012

**Error.** `Priority` is not a `JobPriority` value.

**Wrong**

```csharp
[Job("orders.rebuild", Priority = (JobPriority)9)]
public sealed class RebuildOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.rebuild", Priority = JobPriority.LongRunning)]
public sealed class RebuildOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF013

**Error.** `MaxConcurrency` or `ClusterMaxConcurrency` is negative. Zero means no limit.

**Wrong**

```csharp
[Job("orders.rebuild", MaxConcurrency = -1)]
public sealed class RebuildOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.rebuild", MaxConcurrency = 1)]
public sealed class RebuildOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF014

**Error.** An assembly-level job middleware attribute sets `Function` to an identity that the [generated module](core.md#generated-module) of neither this project nor any referenced project registers. Check the spelling, that the declaring project is this project or a referenced one, and that it declares a module.

**Wrong**

```csharp
[assembly: JobExecuteMiddleware<AuditMiddleware>(Function = "orders.clenup")]

public sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Right**

The job lives in this project or a referenced one:

```csharp
[Job("orders.cleanup")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

The assembly-level attribute names its identity:

```csharp
[assembly: JobExecuteMiddleware<AuditMiddleware>(Function = "orders.cleanup")]

public sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Suppress:** never. The middleware is not registered for any job.

## HF015

**Error.** The same job middleware type is declared twice for the same stage, target, and priority.

**Wrong**

```csharp
[assembly: JobExecuteMiddleware<AuditMiddleware>]
[assembly: JobExecuteMiddleware<AuditMiddleware>]

public sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Right**

```csharp
[assembly: JobExecuteMiddleware<AuditMiddleware>]

public sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Suppress:** never. Remove the duplicate.

## HF016

**Error.** A class-level job middleware attribute is on a class that has no `[Job]`.

**Wrong**

```csharp
[JobExecuteMiddleware<AuditMiddleware>]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}

public sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Right**

```csharp
[Job("orders.cleanup")]
[JobExecuteMiddleware<AuditMiddleware>]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}

public sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Suppress:** never. The middleware is not registered.

## HF017

**Error.** A class-level job middleware attribute sets `Function`. On a class, the attribute already targets that job.

**Wrong**

```csharp
[Job("orders.cleanup")]
[JobExecuteMiddleware<AuditMiddleware>(Function = "orders.cleanup")]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}

public sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Right**

```csharp
[Job("orders.cleanup")]
[JobExecuteMiddleware<AuditMiddleware>]
public sealed class CleanupOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}

public sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Suppress:** never. The middleware is not registered.

## HF019

**Error.** A job middleware type, or a type that contains it, is `private`, `protected`, or `file`-local. The generated code cannot name it.

**Wrong**

```csharp
[assembly: JobExecuteMiddleware<AuditMiddleware>]

file sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Right**

```csharp
[assembly: JobExecuteMiddleware<AuditMiddleware>]

internal sealed class AuditMiddleware : IJobExecuteMiddleware
{
    public ValueTask<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}
```

**Suppress:** never. The middleware is not registered.

## HF020

**Error.** `OnMissedRun` is not `MissedRunPolicy.Coalesce` or `MissedRunPolicy.Skip`.

**Wrong**

```csharp
[Job("orders.report", Cron = "0 0 6 * * *", OnMissedRun = (MissedRunPolicy)7)]
public sealed class DailyReport : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.report", Cron = "0 0 6 * * *", OnMissedRun = MissedRunPolicy.Skip)]
public sealed class DailyReport : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF021

**Error.** `MissedRunGraceSeconds` is zero or negative. Leave it unset to use the scheduler's default.

**Wrong**

```csharp
[Job("orders.report", Cron = "0 0 6 * * *", MissedRunGraceSeconds = 0)]
public sealed class DailyReport : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.report", Cron = "0 0 6 * * *", MissedRunGraceSeconds = 300)]
public sealed class DailyReport : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF022

**Error.** `OnOverlap` is not `CronOverlapPolicy.Allow` or `CronOverlapPolicy.Skip`.

**Wrong**

```csharp
[Job("orders.report", Cron = "0 0 6 * * *", OnOverlap = (CronOverlapPolicy)7)]
public sealed class DailyReport : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.report", Cron = "0 0 6 * * *", OnOverlap = CronOverlapPolicy.Skip)]
public sealed class DailyReport : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF023

**Error.** A job's `FailurePolicy` type cannot be used. It must be a concrete, closed class that derives from `FailurePolicy`, is `public` or `internal` along with every type that contains it, and has a public parameterless constructor.

**Wrong**

```csharp
public sealed class ExportFailures(int retries) : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(retries);
}

[Job("orders.export", FailurePolicy = typeof(ExportFailures))]
public sealed class ExportOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed class ExportFailures : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(retries: 3);
}

[Job("orders.export", FailurePolicy = typeof(ExportFailures))]
public sealed class ExportOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF024

**Error.** `TimeoutSeconds` is negative or above 2,592,000 (30 days). `0` turns off any timeout the host sets by default, and leaving the property unset inherits that default.

**Wrong**

```csharp
[Job("orders.export", TimeoutSeconds = -1)]
public sealed class ExportOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.export", TimeoutSeconds = 600)]
public sealed class ExportOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF025

**Error.** `ContractVersion` is empty, longer than 100 characters, has leading or trailing white space, or contains a control character or invalid Unicode.

**Wrong**

```csharp
[Job("orders.export", ContractVersion = " 1 ")]
public sealed class ExportOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
[Job("orders.export", ContractVersion = "2")]
public sealed class ExportOrders : IJob
{
    public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The job is not registered.

## HF026

**Warning.** A job's request type, or one of its members, declares a custom `[JsonConverter]`. The generator cannot tell what the converter writes, so the job gets no request schema or example. The job is still registered and runs. A `JsonStringEnumConverter` on an enum is understood and does not warn.

**Wrong**

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

public sealed class CodeConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetString()!;

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

public sealed record ExportRequest([property: JsonConverter(typeof(CodeConverter))] string Code);

[Job("orders.export")]
public sealed class ExportOrders : IJob<ExportRequest>
{
    public ValueTask<Result> HandleAsync(JobContext<ExportRequest> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record ExportRequest(string Code);

[Job("orders.export")]
public sealed class ExportOrders : IJob<ExportRequest>
{
    public ValueTask<Result> HandleAsync(JobContext<ExportRequest> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** when the converter is needed. The job then has no schema, and the dashboard takes its request as raw JSON.

## HF027

**Warning.** A job's request type holds something JSON Schema cannot describe: `object`, `JsonElement` or a `JsonNode`, an interface or abstract class, a polymorphic type, a dictionary whose key is not a string, a type with no usable constructor, a constructor parameter that matches no member, or a framework type with no fixed JSON form. The job gets no request schema or example. It is still registered and runs.

**Wrong**

```csharp
public sealed record ExportRequest(object Filter);

[Job("orders.export")]
public sealed class ExportOrders : IJob<ExportRequest>
{
    public ValueTask<Result> HandleAsync(JobContext<ExportRequest> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record ExportRequest(string Filter);

[Job("orders.export")]
public sealed class ExportOrders : IJob<ExportRequest>
{
    public ValueTask<Result> HandleAsync(JobContext<ExportRequest> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
}
```

**Suppress:** when the request has to stay dynamic. The job then has no schema, and the dashboard takes its request as raw JSON.

## HF1000

**Error.** The primitives generator threw while writing code. The message carries the exception. No primitive in the project may have been generated, so the build usually reports many follow-up errors.

No source code is known to cause this rule. It reports a defect in the generator. Report it with the exception text and the primitive declarations.

**Suppress:** never. Suppressing it leaves only the follow-up errors.

## HF1001

**Error.** A primitive wraps a type the generator does not support, such as a custom class or a nullable value type. Wrap a string, `Guid`, `bool`, `char`, a numeric, date, or time type, or another primitive.

**Wrong**

```csharp
public sealed partial class AppVersion : IPrimitive<Version>
{
    public static PrimitiveValidationResult Validate(Version value) => PrimitiveValidationResult.Ok;
}
```

**Right**

```csharp
public sealed partial class AppVersion : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) =>
        Version.TryParse(value, out _)
            ? PrimitiveValidationResult.Ok
            : PrimitiveValidationResult.Error("Not a version number.");
}
```

**Suppress:** never. Nothing is generated for the type.

## HF1002

**Error.** A primitive is not declared `partial`, so the generator cannot add members to it.

**Wrong**

```csharp
public sealed class CustomerName : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}
```

**Right**

```csharp
public sealed partial class CustomerName : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}
```

**Suppress:** never. The generated members do not compile without `partial`.

## HF1004

**Error.** A primitive is nested inside another type. A primitive must be a top-level type.

**Wrong**

```csharp
public static class Catalog
{
    public sealed partial class Sku : IPrimitive<string>
    {
        public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
    }
}
```

**Right**

```csharp
public sealed partial class Sku : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}
```

**Suppress:** never. Nothing is generated for the type.

## HF1005

**Error.** A primitive is generic. Declare one primitive per meaning.

**Wrong**

```csharp
public sealed partial class Code<TOwner> : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}
```

**Right**

```csharp
public sealed partial class ProductCode : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}
```

**Suppress:** never. Nothing is generated for the type.

## HF1006

**Error.** `[IdPrefix]` is on a primitive that does not wrap `string` directly. The prefix is ignored.

**Wrong**

```csharp
public sealed partial class Reference : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}

[IdPrefix("ord-")]
public sealed partial class OrderId : IPrimitive<Reference>
{
    public static PrimitiveValidationResult Validate(Reference value) => PrimitiveValidationResult.Ok;
}
```

**Right**

```csharp
[IdPrefix("ord-")]
public sealed partial class OrderId : IPrimitive<string>;
```

**Suppress:** never. Without the prefix check, another type's ID is accepted.

## HF1007

**Error.** An `[IdPrefix]` value is empty or contains whitespace.

**Wrong**

```csharp
[IdPrefix("")]
public sealed partial class OrderId : IPrimitive<string>;
```

**Right**

```csharp
[IdPrefix("ord-")]
public sealed partial class OrderId : IPrimitive<string>;
```

**Suppress:** never. The type gets no prefix check.

## HF1008

**Error.** Two ID prefixes in one project are equal, or one starts with the other. The shorter prefix would accept the other type's values.

**Wrong**

```csharp
[IdPrefix("ord")]
public sealed partial class OrderId : IPrimitive<string>;

[IdPrefix("order")]
public sealed partial class OrderLineId : IPrimitive<string>;
```

**Right**

```csharp
[IdPrefix("ord-")]
public sealed partial class OrderId : IPrimitive<string>;

[IdPrefix("orl-")]
public sealed partial class OrderLineId : IPrimitive<string>;
```

**Suppress:** never. One type accepts the other's IDs, which is the mistake a prefix exists to stop.

## HF1012

**Error.** `[SerializationFormat]` is on a primitive that does not wrap `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, or `TimeSpan`. The format is ignored.

**Wrong**

```csharp
[SerializationFormat("yyyy")]
public sealed partial class FiscalYear : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}
```

**Right**

```csharp
[SerializationFormat("yyyy-MM-dd")]
public readonly partial struct FiscalYearStart : IPrimitive<DateOnly>
{
    public static PrimitiveValidationResult Validate(DateOnly value) => PrimitiveValidationResult.Ok;
}
```

**Suppress:** never. Remove the attribute; it has no effect here.

## HF1013

**Error.** `[SupportedOperations]` is on a primitive that does not wrap a numeric type. No operators are generated.

**Wrong**

```csharp
[SupportedOperations(Addition = true)]
public sealed partial class Label : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}
```

**Right**

```csharp
[SupportedOperations(Addition = true)]
public readonly partial struct Quantity : IPrimitive<int>
{
    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
}
```

**Suppress:** never. Remove the attribute; it has no effect here.

## HF1015

**Warning.** A `class` primitive wraps a value type, so every value is a heap allocation.

**Wrong**

```csharp
public sealed partial class Quantity : IPrimitive<int>
{
    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
}
```

**Right**

```csharp
public readonly partial struct Quantity : IPrimitive<int>
{
    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
}
```

**Suppress:** fair when you chose a class on purpose, for example because `null` must mean "not set" for a serializer that does not handle a nullable struct. Give that reason in the pragma.

## HF1016

**Warning.** A `struct` primitive wraps a reference type. `default` of the struct holds no value, and reading it throws `InvalidPrimitiveValueException`.

**Wrong**

```csharp
public readonly partial struct Sku : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}
```

**Right**

```csharp
public sealed partial class Sku : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
}
```

**Suppress:** fair when you chose a struct to avoid the allocation and no path can produce a `default` one, including arrays and unset fields. Give that reason in the pragma.

## HF2001

**Warning.** `IBus.PublishAsync` or `IQueue.EnqueueAsync` is called while a unit of work is in scope. The message is sent on its own, so it goes out even when the unit rolls back. In a block that leaves the unit out, `async ct =>`, take the unit first, `async (unit, ct) =>`.

There is no code fix, because `unit.Outbox` takes only a `CommittedTopic<T>`. Change the topic's declaration first, then the call.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid OrderId);

public static class OrderTopics
{
    public static readonly SignalTopic<OrderPlaced> Placed = new("orders.placed");
}

public sealed class PlaceOrder(IBus bus)
{
    public Task HandleAsync(IUnitOfWork unit, OrderPlaced placed, CancellationToken cancellationToken) =>
        bus.PublishAsync(OrderTopics.Placed, placed, cancellationToken);
}
```

**Right**

```csharp
public sealed record OrderPlaced(Guid OrderId);

public static class OrderTopics
{
    public static readonly CommittedTopic<OrderPlaced> Placed = new("orders.placed");
}

public sealed class PlaceOrder
{
    public Task HandleAsync(IUnitOfWork unit, OrderPlaced placed, CancellationToken cancellationToken) =>
        unit.Outbox.PublishAsync(OrderTopics.Placed, placed, cancellationToken);
}
```

**Suppress:** fair for a message that must go out even if the unit rolls back, such as a failed-payment alert. Write that reason: `#pragma warning disable HF2001 // <why>`. Also suppress it on a host whose unit uses a different database from the message storage, where `unit.Outbox` refuses the unit.

## HF2002

**Warning.** A job is scheduled through an injected `IJobScheduler`, `ITimeJobManager`, or `ICronJobManager` while a unit of work is in scope. The job can then exist for work that rolled back, or be missing for work that committed.

The members that the unit has too are reported: enqueue, schedule, schedule-after, recurring, keyed schedule, replace and cancel, workflow signal, and the managers' add members. Cancel, pause, resume, requeue, update, delete, and schedule-policy writes have no form on the unit, and [HF2008](#hf2008) reports them. The code fix swaps the receiver for `unit.Jobs`, `unit.TimeJobs`, or `unit.CronJobs`.

**Wrong**

```csharp
public sealed record SendReceiptArgs(Guid OrderId);

public sealed class PlaceOrder(IJobScheduler scheduler)
{
    public async Task HandleAsync(IUnitOfWork unit, Guid orderId, CancellationToken cancellationToken) =>
        await scheduler.EnqueueAsync(new SendReceiptArgs(orderId), cancellationToken);
}
```

**Right**

```csharp
public sealed record SendReceiptArgs(Guid OrderId);

public sealed class PlaceOrder
{
    public async Task HandleAsync(IUnitOfWork unit, Guid orderId, CancellationToken cancellationToken) =>
        await unit.Jobs.EnqueueAsync(new SendReceiptArgs(orderId), cancellationToken);
}
```

**Suppress:** fair when the job must run even if the unit rolls back. Write that reason: `#pragma warning disable HF2002 // <why>`.

## HF2003

**Warning.** A distributed lock is acquired through `IDistributedLock` or `IDistributedReadWriteLock` while a unit of work is in scope. The lock is not tied to the transaction.

The exclusive, shared, and mixed members of `unit.TransactionLocks` are the transaction-scoped form. Semaphore composites have none and are not reported. There is no code fix, because the transaction lock takes an acquire timeout and returns a different handle.

**Wrong**

```csharp
public sealed class PlaceOrder(IDistributedLock locks)
{
    public async Task HandleAsync(IUnitOfWork unit, CancellationToken cancellationToken)
    {
        await using var lease = await locks.AcquireAsync("orders:numbering", cancellationToken: cancellationToken);
    }
}
```

**Right**

The database releases a transaction lock when the unit commits or rolls back.

```csharp
public sealed class PlaceOrder
{
    public async Task HandleAsync(IUnitOfWork unit, CancellationToken cancellationToken) =>
        await unit.TransactionLocks.AcquireAsync("orders:numbering", cancellationToken: cancellationToken);
}
```

**Suppress:** fair when the lock must outlive the transaction, for example to cover a call to another system after the commit.

## HF2004

**Warning.** `IFencedLeases.GrantAsync`, `RenewAsync`, `SettleAsync`, or `ReleaseAsync` is called while a unit of work is in scope. The lease can be settled for work that rolled back, or stay held after the work committed.

`SweepExpiredAsync` and `PurgeAsync` have no enlisted form and are not reported. The code fix swaps the receiver for `unit.Leases`.

**Wrong**

```csharp
public sealed class ImportFile(IFencedLeases leases)
{
    public async Task HandleAsync(IUnitOfWork unit, FencedLease lease, CancellationToken cancellationToken) =>
        await leases.SettleAsync(lease, cancellationToken);
}
```

**Right**

```csharp
public sealed class ImportFile
{
    public async Task HandleAsync(IUnitOfWork unit, FencedLease lease, CancellationToken cancellationToken) =>
        await unit.Leases.SettleAsync(lease, cancellationToken);
}
```

**Suppress:** fair when the lease change must persist even if the unit rolls back, such as releasing a claim after a failure.

## HF2005

**Warning.** An `IIdempotentOperations` write (admit, complete, recovery point, tag, replace, or release) is called while a unit of work is in scope. A retry can then replay a result whose effect rolled back, or repeat an effect whose record was lost.

`RenewAsync`, `PeekAsync`, and `GetResultAsync` have no enlisted form and are not reported. The code fix swaps the receiver for `unit.Idempotency`.

**Wrong**

```csharp
public sealed class PlaceOrder(IIdempotentOperations idempotency)
{
    public async Task HandleAsync(
        IUnitOfWork unit,
        IdempotentAdmission admission,
        CancellationToken cancellationToken
    ) => await idempotency.CompleteAsync(admission, ReadOnlyMemory<byte>.Empty, "v1", cancellationToken: cancellationToken);
}
```

**Right**

```csharp
public sealed class PlaceOrder
{
    public async Task HandleAsync(
        IUnitOfWork unit,
        IdempotentAdmission admission,
        CancellationToken cancellationToken
    ) => await unit.Idempotency.CompleteAsync(admission, ReadOnlyMemory<byte>.Empty, "v1", cancellationToken: cancellationToken);
}
```

**Suppress:** fair when the record must persist even if the unit rolls back. Also suppress it on a host whose idempotency provider refuses enlistment, such as the cache provider.

## HF2006

**Warning.** `RunAsync(db, …)`, `RunOrConflictAsync`, or `RunOrResolveAsync` is called on a `DbContext` that the same method may already have left tracking entities. The call then throws `InvalidOperationException`, often only on the data that takes that path, such as an empty database.

These leave entities tracked: a write (`Add`, `Update`, `Remove`, `Attach`, and their range forms), `Find`, a save, a query that returns tracked entities, and an earlier block that does one of these, including the previous round of a loop. No code fix is offered, because only you know whether the tracked entities are still needed.

**Wrong**

```csharp
public sealed class Country
{
    public required string Id { get; init; }
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Country> Countries => Set<Country>();
}

public sealed class CountrySeeder(IUnitOfWorkFactory factory, AppDbContext db)
{
    public async Task SeedAsync(IReadOnlyList<Country> countries, CancellationToken cancellationToken)
    {
        foreach (var country in countries)
        {
            await factory.RunAsync(
                db,
                async (unit, ct) =>
                {
                    db.Countries.Add(country);
                    await db.SaveChangesAsync(ct);
                },
                cancellationToken
            );
        }
    }
}
```

**Right**

Load and change the entities inside the block, or read them with `AsNoTracking()`. Between two blocks on one context, clear the change tracker.

```csharp
public sealed class Country
{
    public required string Id { get; init; }
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Country> Countries => Set<Country>();
}

public sealed class CountrySeeder(IUnitOfWorkFactory factory, AppDbContext db)
{
    public async Task SeedAsync(IReadOnlyList<Country> countries, CancellationToken cancellationToken)
    {
        foreach (var country in countries)
        {
            await factory.RunAsync(
                db,
                async (unit, ct) =>
                {
                    db.Countries.Add(country);
                    await db.SaveChangesAsync(ct);
                },
                cancellationToken
            );
            db.ChangeTracker.Clear();
        }
    }
}
```

**Suppress:** fair where the rule cannot see that the call is safe: the context is set to `NoTracking` by default, or the caller already holds a unit that the block joins. Write that reason: `#pragma warning disable HF2006 // <why>`.

## HF2007

**Warning.** An email, SMS, or push send, or an HTTP write, runs inside a block that owns a transaction. The block can roll back, and it [runs again](unit-of-work.md#replay-per-runasync-overload) after a transient fault when a retry is configured. The send can then go out for work that rolled back, or go out twice.

Reported on the Headless email, SMS, and push senders, and on the `HttpClient` post, put, patch, and delete members. `HttpClient.Send` and `SendAsync` are reported only when the call, or the local it sends, builds the request with a method that writes. Reads are not reported. Neither is a send in an `OnCompleted` or `OnFailed` callback, in `RunAsync(operation)` with no database, which has no transaction, or in a block that calls `unit.PreventRetry(...)` before the send or after it. The call must be on every path through the send: one in another branch, or one that an earlier `return` can skip, does not count. The rule sees the block itself and no method the block calls. There is no code fix.

**Wrong**

```csharp
public sealed class PlaceOrder(IUnitOfWorkFactory factory, DbContext db, IEmailSender emails)
{
    public Task HandleAsync(SendSingleEmailRequest receipt, CancellationToken cancellationToken) =>
        factory.RunAsync(
            db,
            async (unit, ct) =>
            {
                await db.SaveChangesAsync(ct);
                _ = await emails.SendAsync(receipt, ct);
            },
            cancellationToken: cancellationToken
        );
}
```

**Right**

Enqueue a job or a message on the unit, and send from its handler. It commits with the work.

```csharp
public sealed record SendReceiptArgs(Guid OrderId);

public sealed class PlaceOrder(IUnitOfWorkFactory factory, DbContext db)
{
    public Task HandleAsync(Guid orderId, CancellationToken cancellationToken) =>
        factory.RunAsync(
            db,
            async (unit, ct) =>
            {
                await db.SaveChangesAsync(ct);
                await unit.Jobs.EnqueueAsync(new SendReceiptArgs(orderId), ct);
            },
            cancellationToken: cancellationToken
        );
}
```

**Suppress:** fair when the other system ignores a repeated request, such as a call with an idempotency key, and the call may stand if the work rolls back. Write that reason: `#pragma warning disable HF2007 // <why>`.

## HF2008

**Warning.** A job operation that has no transactional form is called while a unit of work is in scope. It commits at once on its own connection, so it stays when the unit rolls back. It can also wait on a row the unit has not committed until the command times out.

Reported on `IJobScheduler`: cancel, pause, resume, requeue, workflow repair, and schedule-policy upsert and delete. Reported on `ITimeJobManager` and `ICronJobManager`: update and delete. There is no code fix, because the unit has no such operation.

**Wrong**

```csharp
public sealed class CancelOrder(IUnitOfWorkFactory factory, DbContext db, IJobScheduler scheduler)
{
    public Task HandleAsync(Guid reminderId, CancellationToken cancellationToken) =>
        factory.RunAsync(
            db,
            async (unit, ct) =>
            {
                await db.SaveChangesAsync(ct);
                await scheduler.CancelAsync(reminderId, ct);
            },
            cancellationToken: cancellationToken
        );
}
```

**Right**

Move the call after the unit's block, where the unit has committed.

```csharp
public sealed class CancelOrder(IUnitOfWorkFactory factory, DbContext db, IJobScheduler scheduler)
{
    public async Task HandleAsync(Guid reminderId, CancellationToken cancellationToken)
    {
        await factory.RunAsync(
            db,
            async (unit, ct) => await db.SaveChangesAsync(ct),
            cancellationToken: cancellationToken
        );

        await scheduler.CancelAsync(reminderId, cancellationToken);
    }
}
```

**Suppress:** fair when the operation must happen even if the unit rolls back, such as pausing a schedule that keeps failing. Write that reason: `#pragma warning disable HF2008 // <why>`.

## HF2009

**Warning.** A message or a job is enqueued after a block that owned a transaction, in the same method. The work has committed. When the process stops or the call fails between the two, the message or the job never exists.

Reported on `IQueue.EnqueueAsync` and on the members of `IJobScheduler`, `ITimeJobManager`, and `ICronJobManager` that create a job. `IBus.PublishAsync` is not reported, because a signal that can be lost belongs after the block. The rule stays silent on a path where the block failed, and where a condition on the block's result can mean either. There is no code fix.

**Wrong**

```csharp
public sealed record SendReceiptArgs(Guid OrderId);

public sealed class PlaceOrder(IUnitOfWorkFactory factory, DbContext db, IJobScheduler scheduler)
{
    public async Task HandleAsync(Guid orderId, CancellationToken cancellationToken)
    {
        await factory.RunAsync(
            db,
            async (unit, ct) => await db.SaveChangesAsync(ct),
            cancellationToken: cancellationToken
        );

        await scheduler.EnqueueAsync(new SendReceiptArgs(orderId), cancellationToken);
    }
}
```

**Right**

```csharp
public sealed record SendReceiptArgs(Guid OrderId);

public sealed class PlaceOrder(IUnitOfWorkFactory factory, DbContext db)
{
    public Task HandleAsync(Guid orderId, CancellationToken cancellationToken) =>
        factory.RunAsync(
            db,
            async (unit, ct) =>
            {
                await db.SaveChangesAsync(ct);
                await unit.Jobs.EnqueueAsync(new SendReceiptArgs(orderId), ct);
            },
            cancellationToken: cancellationToken
        );
}
```

For a message, declare its topic as a `CommittedTopic<T>` and call `unit.Outbox.EnqueueAsync` in the block. When the message needs data that only exists after the block, enqueue a job inside the block that carries the ID, and get the data in its handler.

**Suppress:** fair when losing the message or the job is acceptable, or another process creates it again. Also suppress it on a host whose unit uses a different database from the message or job storage. Write that reason: `#pragma warning disable HF2009 // <why>`.

## HF2010

**Warning.** A permission, setting, or feature write whose name ends in `AndCommitAsync` is called on `IPermissionManager`, `ISettingManager`, or `IFeatureManager` while a unit of work is in scope. The write commits before it returns, so the change stays when the unit rolls back.

The helpers for a user, role, tenant, edition, or global value are reported too. Reads are not. The code fix swaps the receiver for `unit.Permissions`, `unit.Settings`, or `unit.Features` and drops `AndCommit` from the name.

**Wrong**

```csharp
public sealed class ChangePlan(IFeatureManager features)
{
    private static readonly Feature<int> _Seats = new("Billing.Seats");

    public async Task HandleAsync(IUnitOfWork unit, string tenantId, CancellationToken cancellationToken) =>
        await features.SetForTenantAndCommitAsync(_Seats, 20, tenantId, cancellationToken);
}
```

**Right**

```csharp
public sealed class ChangePlan
{
    private static readonly Feature<int> _Seats = new("Billing.Seats");

    public async Task HandleAsync(IUnitOfWork unit, string tenantId, CancellationToken cancellationToken) =>
        await unit.Features.SetForTenantAsync(_Seats, 20, tenantId, cancellationToken);
}
```

**Suppress:** fair when the change must stay even if the unit rolls back. Write that reason: `#pragma warning disable HF2010 // <why>`. Also suppress it on a host whose unit uses a different database from the permission, setting, or feature storage, where the write on the unit throws.

## HF3001

**Warning.** Nobody reads the value returned by a method marked with `[MustUse]`, or whose return type (directly or inside `Task<T>`, `ValueTask<T>`, or `Nullable<T>`) is marked with `[MustUse]`, awaited or not, with or without `ConfigureAwait`. Built-in marked symbols include `Result`, `Result<T>`, email, SMS, and push send responses (typed Firebase and APNs results included), `SqlFenced`, `SqlUpserted`, `LeaseRequestResolver.ValidateDuration`, and the EF/LINQ query-builder extensions. A refused operation or rejected send then looks like a success. Each arm of a conditional, a `??`, or a switch expression counts on its own. The rule also reports a marked call's `Task<T>` that is returned or passed as an argument as a plain `Task`, as in `RunAsync(() => orders.CancelAsync(id))` where `RunAsync` takes a `Func<Task>`, or `orders.CancelAsync(id).Forget()`.

**Wrong**

```csharp
public interface IOrders
{
    Task<Result> CancelAsync(Guid id);
}

public sealed class CancelOrder(IOrders orders)
{
    public async Task HandleAsync(Guid id)
    {
        await orders.CancelAsync(id);
    }
}
```

**Right**

Follow the guidance in the error message: return the `Result`, check `TryGetError`, throw with `ThrowIfFailed()` (`GetValueOrThrow()` on `Result<T>`), check `Success` or `Status` on a send response, or assign the returned query. A job and a consumer return the error.

```csharp
public interface IOrders
{
    Task<Result> CancelAsync(Guid id);
}

public sealed class CancelOrder(IOrders orders)
{
    public async Task HandleAsync(Guid id)
    {
        (await orders.CancelAsync(id)).ThrowIfFailed();
    }
}
```

To drop a marked value on purpose, assign it: `_ = await orders.CancelAsync(id);`. For a task passed on as a plain `Task`, await it first: `RunAsync(async () => { _ = await orders.CancelAsync(id); })`.

`HF3001` does not see the following, so check these yourself:

- a value stored in a variable, a list, or a tuple, or one inside `Task.WhenAll(...)`;
- a `Task<T>` stored as a `Task` or waited on with `.Wait()`;
- a `Func<Task<T>>` variable passed as a `Func<Task>`;
- a task that an unmarked guard clause hands back, as in `await Argument.IsNotNull(pending)`;
- code in a `.razor` or `.cshtml` file.

Waiting for a task that other code can still read is not reported either: one held in a field, a property, or an array, or in a local variable that the code below uses again.

In a test, a lambda that is expected to throw drops its result too. Declare it with `var` (`var act = () => orders.CancelAsync(id);`), so its type keeps the result. An NSubstitute check or setup, such as `await sender.Received(1).SendAsync(...)`, is not reported.

**Suppress:** never at the call, because `_ =` says the same thing and is visible to a reader. To lower the rule for a whole folder, set `dotnet_diagnostic.HF3001.severity` in `.editorconfig`.

## HF3003

**Warning.** A unit-of-work block, which is any delegate that receives an `IUnitOfWork` or the block of a `RunAsync` that leaves the unit out, returns ASP.NET Core's `Results<...>` or an MVC action result (`IActionResult`, `ActionResult<T>`). The unit cannot see an error inside these types, so a block that answers with one commits. `ToHttpResult()` on a `Result` returns such a union, so a block that ends with it is reported too.

**Wrong**

```csharp
public sealed class CancelOrder(IUnitOfWorkFactory factory, DbContext db)
{
    public Task<Results<Ok, NotFound>> HandleAsync(CancellationToken ct) =>
        factory.RunAsync<Results<Ok, NotFound>>(
            db,
            async (unit, token) =>
            {
                await db.SaveChangesAsync(token);

                return TypedResults.NotFound();
            },
            ct
        );
}
```

**Right**

Return the `Result` from the block, and call `ToHttpResult()` on it after `RunAsync`. See [Return an error from a block](unit-of-work.md#return-an-error-from-a-block).

```json
// Orders.en.res.json
{ "name": "Order", "prefix": "order", "errors": { "not_found": { "missing": "The order does not exist." } } }
```

```csharp
public sealed class CancelOrder(IUnitOfWorkFactory factory, DbContext db)
{
    public async Task<Results<NoContent, ApiErrorHttpResult>> HandleAsync(Guid id, CancellationToken ct)
    {
        var result = await factory.RunAsync<Result>(
            db,
            async (unit, token) =>
            {
                if (await db.SaveChangesAsync(token) == 0)
                {
                    return OrderErrors.Missing();
                }

                return Result.Success;
            },
            ct
        );

        return result.ToHttpResult();
    }
}
```

**Suppress:** never. The writes of a failed block commit.

## HF3005

**Error.** A `Permission`, `Setting<T>`, `Feature<T>`, `CacheEntry`, `LockKey`, `CommittedTopic<T>`, or `SignalTopic<T>` is declared in a way its constructor always refuses, which would otherwise appear as a `TypeInitializationException` on first use:

- the name is a constant that is `null`, empty, or white space;
- a topic's name has more than 200 characters, a character that is not an ASCII letter, a digit, a dot, a hyphen, or an underscore, a dot at either end, or two dots together;
- a setting's scope is not a member of `SettingScope`;
- a cache entry or lock that takes no key has `:` in its name;
- a key type has no text form and no function formats it;
- the function that formats the key is `null` or `default`.

**Wrong**

```csharp
public static class SeedKeys
{
    public static readonly Permission Run = new("");
    public static readonly LockKey Legacy = new("legacy:seed");
}
```

**Right**

Give the key a name with text, or the setting a defined scope. For a cache entry or lock, use another separator, pass a function that formats the key, or remove a `null` one when the key type has a text form.

```csharp
public static class SeedKeys
{
    public static readonly Permission Run = new("Seed.Run");
    public static readonly LockKey Legacy = new("legacy.seed");
}
```

**Suppress:** never. The declaration throws when its class loads.

## HF3007

**Warning.** One validation rule is returned as a `Result`, passed to `Result.Failure`, thrown, or converted with `ToHttpResult()`. A rule is a method that an error catalog files under `validation`, or `new ValidationError(code, message)`. It does not say which field broke it, so the 422 would list it under an empty field name. Each arm of a conditional, a `??`, or a switch expression counts on its own.

**Wrong**

```json
// Orders.en.res.json
{ "name": "Order", "prefix": "order", "errors": { "validation": { "quantity_too_small": "Order at least one item." } } }
```

```csharp
public sealed class PlaceOrder
{
    public Result Handle(int quantity)
    {
        if (quantity < 1)
        {
            return OrderErrors.QuantityTooSmall();
        }

        return Result.Success;
    }
}
```

**Right**

Name the field with `Error.Validation(field, rule)`. In a FluentValidation validator, pass the rule to `WithError`, which knows the field.

```json
// Orders.en.res.json
{ "name": "Order", "prefix": "order", "errors": { "validation": { "quantity_too_small": "Order at least one item." } } }
```

```csharp
public sealed class PlaceOrder
{
    public Result Handle(int quantity)
    {
        if (quantity < 1)
        {
            return Error.Validation("quantity", OrderErrors.QuantityTooSmall());
        }

        return Result.Success;
    }
}
```

The rule does not see a validation rule held in a variable or returned by your own helper method, so check those yourself.

**Suppress:** never. The client gets a 422 that names no field.

## HF3008

**Warning.** `WithParam` or `WithParams` adds a value under a literal key, and the catalog entry of the error does not declare that key under `params`. The client still receives the value, but the OpenAPI document publishes the code without it, so a typed client cannot read it. The key is compared without case.

The rule knows the entry also when the catalog is in another project, and when a method you wrote in the partial class wraps the generated one. It checks each arm of a conditional, a `??`, or a switch expression, and reports an entry that several arms create once.

**Wrong**

```json
// Funds.en.res.json
{ "name": "Fund", "prefix": "fund", "errors": { "conflict": { "insufficient_balance": "The fund cannot cover this amount." } } }
```

```csharp
public static class Withdrawals
{
    public static Error Refuse(decimal available) =>
        FundErrors.InsufficientBalance().WithParam("available", available);
}
```

**Right**

Declare the value in the entry. The generated method then takes it as a typed argument.

```json
// Funds.en.res.json
{
  "name": "Fund",
  "prefix": "fund",
  "errors": {
    "conflict": {
      "insufficient_balance": "The fund cannot cover this amount.",
      "@insufficient_balance": { "params": { "@available": "decimal" } }
    }
  }
}
```

```csharp
public static class Withdrawals
{
    public static Error Refuse(decimal available) => FundErrors.InsufficientBalance(available);
}
```

When the message already shows the value as a plain `{available}`, write `{@available}` in every language file as well: a plain placeholder fills the text and is not sent as a param. When the text shows a formatted form of the value and the client needs the raw one, give the placeholder another name in every language file, such as `{windowText}`, and declare the raw value: `"@window": "TimeSpan"`. For the count of a plural, write `"$plural": "@count"` and declare nothing. The entry declares a name in camelCase, so `"@order_id"` declares `orderId`, and `WithParam("order_id", value)` adds a second name.

The rule takes a method you wrote over an entry to return that entry. It does not check a key that is a constant, `nameof`, or a variable, an error held in a variable, or an error you build from a code yourself. It also says nothing about a catalog in a package that was built before this rule existed. Check those by hand.

**Suppress:** fair when the value is for your own logs and tests and no client should rely on it. The client still receives it, so it can hold no secret. Also fair when a method you wrote over an entry returns another error, whose params the rule cannot know. Give that reason in the pragma.

## HM001

**Error.** A consumer identity is not a constant `owner.name` string: at least two dot-separated segments, no empty segment, no surrounding whitespace or control character, and at most 200 characters.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("billing")]
public sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("billing.order-placed")]
public sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The consumer is not registered.

## HM002

**Error.** One identity names two consumers on the same lane (both `[BusConsumer]`, or both `[QueueConsumer]`). The [generated module](core.md#generated-module) registers no consumer of the project until the clash is gone.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid OrderId);

public sealed record OrderPaid(Guid OrderId);

[BusConsumer("billing.orders")]
public sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

[BusConsumer("billing.orders")]
public sealed class OrderPaidConsumer : IConsume<OrderPaid>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPaid> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

One class can consume both messages under one identity, or each class takes its own.

```csharp
public sealed record OrderPlaced(Guid OrderId);

public sealed record OrderPaid(Guid OrderId);

[BusConsumer("billing.orders")]
public sealed class OrderConsumer : IConsume<OrderPlaced>, IConsume<OrderPaid>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);

    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPaid> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. No consumer in the project is registered.

## HM003

**Error.** A `[BusConsumer]` or `[QueueConsumer]` class implements no `IConsume<T>`, `IConsumeBatch<T>`, or `IRespond<TRequest, TResponse>`, so it receives nothing.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("billing.order-placed")]
public sealed class OrderPlacedConsumer
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("billing.order-placed")]
public sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The consumer is not registered.

## HM004

**Error.** Two Queue consumers, responders, or batch consumers in one project handle the same message type. A queue message goes to one handler. The [generated module](core.md#generated-module) registers no consumer of the project until the clash is gone.

**Wrong**

```csharp
public sealed record ShipOrder(Guid OrderId);

[QueueConsumer("warehouse.ship")]
public sealed class ShipOrderConsumer : IConsume<ShipOrder>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<ShipOrder> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

[QueueConsumer("warehouse.ship-audit")]
public sealed class ShipOrderAuditor : IConsume<ShipOrder>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<ShipOrder> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

When two handlers must each receive the message, publish it on the Bus and make both `[BusConsumer]`.

```csharp
public sealed record ShipOrder(Guid OrderId);

[BusConsumer("warehouse.ship")]
public sealed class ShipOrderConsumer : IConsume<ShipOrder>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<ShipOrder> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

[BusConsumer("warehouse.ship-audit")]
public sealed class ShipOrderAuditor : IConsume<ShipOrder>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<ShipOrder> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. No consumer in the project is registered.

## HM005

**Error.** A consumer's `FailurePolicy` type cannot be used. It must be a concrete, closed class that derives from `FailurePolicy`, is `public` or `internal` along with every type that contains it, and has a public parameterless constructor.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid OrderId);

public sealed class BillingFailures(int retries) : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(retries);
}

[BusConsumer("billing.order-placed", FailurePolicy = typeof(BillingFailures))]
public sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record OrderPlaced(Guid OrderId);

public sealed class BillingFailures : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(retries: 3);
}

[BusConsumer("billing.order-placed", FailurePolicy = typeof(BillingFailures))]
public sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The consumer is not registered.

## HM006

**Warning.** A consumer implements `IOnSubscriptionEstablished` but is not `[BusConsumer(..., EveryInstance = true)]`, so the method is never called.

**Wrong**

```csharp
public sealed record PriceChanged(Guid ProductId);

[BusConsumer("catalog.price-cache")]
public sealed class PriceCacheInvalidator : IConsume<PriceChanged>, IOnSubscriptionEstablished
{
    public ValueTask<Result> HandleAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);

    public ValueTask OnSubscriptionEstablishedAsync(
        SubscriptionEstablishedContext context,
        CancellationToken cancellationToken
    ) => ValueTask.CompletedTask;
}
```

**Right**

```csharp
public sealed record PriceChanged(Guid ProductId);

[BusConsumer("catalog.price-cache", EveryInstance = true)]
public sealed class PriceCacheInvalidator : IConsume<PriceChanged>, IOnSubscriptionEstablished
{
    public ValueTask<Result> HandleAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);

    public ValueTask OnSubscriptionEstablishedAsync(
        SubscriptionEstablishedContext context,
        CancellationToken cancellationToken
    ) => ValueTask.CompletedTask;
}
```

**Suppress:** never. Remove the interface, or the method stays dead code.

## HM007

**Error.** A consumer, a type that contains it, or a message, request, or response type it handles is `private`, `protected`, `file`-local, or `protected internal` in another assembly without `InternalsVisibleTo`. The generated module cannot name it.

**Wrong**

```csharp
file sealed record OrderPlaced(Guid OrderId);

[BusConsumer("billing.order-placed")]
file sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("billing.order-placed")]
internal sealed class OrderPlacedConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The consumer is not registered.

## HM008

**Error.** A consumer is abstract, generic, or nested in a generic type. The generated module cannot construct it.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("audit.events")]
public abstract class AuditConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("audit.events")]
public sealed class AuditConsumer : IConsume<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The consumer is not registered.

## HM009

**Error.** One class declares both `[BusConsumer]` and `[QueueConsumer]`. A class consumes from one lane. The [generated module](core.md#generated-module) registers no consumer of the project until one attribute is gone.

**Wrong**

```csharp
public sealed record ShipOrder(Guid OrderId);

[BusConsumer("warehouse.ship")]
[QueueConsumer("warehouse.ship")]
public sealed class ShipOrderConsumer : IConsume<ShipOrder>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<ShipOrder> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record ShipOrder(Guid OrderId);

[QueueConsumer("warehouse.ship")]
public sealed class ShipOrderConsumer : IConsume<ShipOrder>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<ShipOrder> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. No consumer in the project is registered.

## HM010

**Error.** A consumer with `EveryInstance = true` sets a `FailurePolicy`. Each instance's subscription is temporary and keeps no retry state.

**Wrong**

```csharp
public sealed record PriceChanged(Guid ProductId);

public sealed class CacheFailures : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) => policy.Immediate(retries: 3);
}

[BusConsumer("catalog.price-cache", EveryInstance = true, FailurePolicy = typeof(CacheFailures))]
public sealed class PriceCacheInvalidator : IConsume<PriceChanged>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record PriceChanged(Guid ProductId);

[BusConsumer("catalog.price-cache", EveryInstance = true)]
public sealed class PriceCacheInvalidator : IConsume<PriceChanged>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The consumer is not registered.

## HM011

**Error.** An `IRespond<TRequest, TResponse>` class declares `[BusConsumer]`. A request goes to one responder, over a queue.

**Wrong**

```csharp
public sealed record GetOrder(Guid OrderId);

public sealed record OrderSummary(Guid OrderId);

[BusConsumer("orders.get")]
public sealed class GetOrderResponder : IRespond<GetOrder, OrderSummary>
{
    public ValueTask<Result<OrderSummary>> HandleAsync(
        ConsumeContext<GetOrder> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<OrderSummary>>(new OrderSummary(context.Message.OrderId));
}
```

**Right**

```csharp
public sealed record GetOrder(Guid OrderId);

public sealed record OrderSummary(Guid OrderId);

[QueueConsumer("orders.get")]
public sealed class GetOrderResponder : IRespond<GetOrder, OrderSummary>
{
    public ValueTask<Result<OrderSummary>> HandleAsync(
        ConsumeContext<GetOrder> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<OrderSummary>>(new OrderSummary(context.Message.OrderId));
}
```

**Suppress:** never. The responder is not registered.

## HM012

**Error.** One class implements both `IConsume<T>` (or `IConsumeBatch<T>`) and `IRespond<T, TResponse>` for the same `T`, so the message has two handlers in one class.

**Wrong**

```csharp
public sealed record GetOrder(Guid OrderId);

public sealed record OrderSummary(Guid OrderId);

[QueueConsumer("orders.get")]
public sealed class GetOrderHandler : IConsume<GetOrder>, IRespond<GetOrder, OrderSummary>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<GetOrder> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);

    public ValueTask<Result<OrderSummary>> HandleAsync(
        ConsumeContext<GetOrder> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<OrderSummary>>(new OrderSummary(context.Message.OrderId));
}
```

**Right**

```csharp
public sealed record GetOrder(Guid OrderId);

public sealed record OrderSummary(Guid OrderId);

[QueueConsumer("orders.get")]
public sealed class GetOrderResponder : IRespond<GetOrder, OrderSummary>
{
    public ValueTask<Result<OrderSummary>> HandleAsync(
        ConsumeContext<GetOrder> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<OrderSummary>>(new OrderSummary(context.Message.OrderId));
}
```

**Suppress:** never. The class is not registered.

## HM013

**Error.** One class declares two response types for one request type. The caller could not tell which reply it gets.

**Wrong**

```csharp
public sealed record GetOrder(Guid OrderId);

public sealed record OrderSummary(Guid OrderId);

public sealed record OrderDetails(Guid OrderId);

[QueueConsumer("orders.get")]
public sealed class GetOrderResponder : IRespond<GetOrder, OrderSummary>, IRespond<GetOrder, OrderDetails>
{
    ValueTask<Result<OrderSummary>> IRespond<GetOrder, OrderSummary>.HandleAsync(
        ConsumeContext<GetOrder> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<OrderSummary>>(new OrderSummary(context.Message.OrderId));

    ValueTask<Result<OrderDetails>> IRespond<GetOrder, OrderDetails>.HandleAsync(
        ConsumeContext<GetOrder> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<OrderDetails>>(new OrderDetails(context.Message.OrderId));
}
```

**Right**

Give each response its own request type.

```csharp
public sealed record GetOrderSummary(Guid OrderId);

public sealed record OrderSummary(Guid OrderId);

[QueueConsumer("orders.get-summary")]
public sealed class GetOrderSummaryResponder : IRespond<GetOrderSummary, OrderSummary>
{
    public ValueTask<Result<OrderSummary>> HandleAsync(
        ConsumeContext<GetOrderSummary> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<OrderSummary>>(new OrderSummary(context.Message.OrderId));
}
```

**Suppress:** never. The class is not registered.

## HM014

**Warning.** `RequestAsync<TRequest, TResponse>` or `GetReplyAsync<TRequest, TResponse>` names a response type that none of the responders the build can see returns for that request. The build sees the responders of the project and of every referenced project whose [generated module](core.md#generated-module) registers them. When such a reply arrives under another message contract name or version, the call throws `ResponseContractMismatchException`.

**Wrong**

```csharp
public sealed record GetOrder(Guid OrderId);

public static class OrderTopics
{
    public static readonly SignalTopic<GetOrder> Get = new("orders.get");
}

public sealed record OrderSummary(Guid OrderId);

public sealed record OrderDetails(Guid OrderId);

[QueueConsumer("orders.get")]
public sealed class GetOrderResponder : IRespond<GetOrder, OrderSummary>
{
    public ValueTask<Result<OrderSummary>> HandleAsync(
        ConsumeContext<GetOrder> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<OrderSummary>>(new OrderSummary(context.Message.OrderId));
}

public sealed class OrderReader(IRequestClient client)
{
    public Task<Result<OrderDetails>> ReadAsync(Guid orderId, CancellationToken cancellationToken) =>
        client.RequestAsync<GetOrder, OrderDetails>(
            OrderTopics.Get,
            new GetOrder(orderId),
            cancellationToken: cancellationToken
        );
}
```

**Right**

```csharp
public sealed record GetOrder(Guid OrderId);

public static class OrderTopics
{
    public static readonly SignalTopic<GetOrder> Get = new("orders.get");
}

public sealed record OrderSummary(Guid OrderId);

[QueueConsumer("orders.get")]
public sealed class GetOrderResponder : IRespond<GetOrder, OrderSummary>
{
    public ValueTask<Result<OrderSummary>> HandleAsync(
        ConsumeContext<GetOrder> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<OrderSummary>>(new OrderSummary(context.Message.OrderId));
}

public sealed class OrderReader(IRequestClient client)
{
    public Task<Result<OrderSummary>> ReadAsync(Guid orderId, CancellationToken cancellationToken) =>
        client.RequestAsync<GetOrder, OrderSummary>(
            OrderTopics.Get,
            new GetOrder(orderId),
            cancellationToken: cancellationToken
        );
}
```

**Suppress:** fair when the call deliberately reads the reply into another type registered under the same message contract name and version, or reaches a responder in a project this one does not reference that returns your response type. Give that reason in the pragma.

## HM015

**Error.** One class mixes single-message handling (`IConsume<T>` or `IRespond<TRequest, TResponse>`) with `IConsumeBatch<T>`, for the same message type or different ones. Concurrency, the circuit breaker, and the rate limiter apply to a consumer identity as a whole, so one identity cannot handle both. Startup refuses the same mix across classes or modules that share one identity. Move the batch handling to its own class with its own identity.

**Wrong**

```csharp
public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("analytics.order-placed")]
public sealed class OrderPlacedConsumer : IConsume<OrderPlaced>, IConsumeBatch<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);

    public ValueTask<Result> HandleAsync(ConsumeBatchContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Right**

```csharp
public sealed record OrderPlaced(Guid OrderId);

[BusConsumer("analytics.order-placed")]
public sealed class OrderPlacedConsumer : IConsumeBatch<OrderPlaced>
{
    public ValueTask<Result> HandleAsync(ConsumeBatchContext<OrderPlaced> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

**Suppress:** never. The class is not registered.

## HRESX001

**Error.** A resource catalog file is not valid JSON (including nesting deeper than 64, unpaired UTF-16 surrogates, or non-ASCII digits), duplicates a culture file in the same catalog group, uses an invalid `visibility` value, uses an unsupported or misplaced `$`-prefixed directive key (keys starting with `$` are reserved; only `$schema` at root and `$plural` inside a plural object are supported), or has a value with the wrong shape: a section must be an object, and a key must be a string, a plural object, or a nested object. The only root properties are `errors`, `messages`, `text`, `name`, `prefix`, `namespace`, `visibility`, `separator`, and `$schema`.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "conflict": { "paid": "Order is paid." "closed": "Order is closed." } } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "conflict": { "paid": "Order is paid.", "closed": "Order is closed." } } } }
```

**Suppress:** never. What is wrong in the file is left out of the generated code.

## HRESX002

**Error.** A catalog has localized files but no neutral file. The neutral file is `<Name>.res.json`, or the file for the neutral culture (`en` by default).

**Wrong**

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "missing": "الطلب غير موجود." } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "missing": "الطلب غير موجود." } } }
```

**Suppress:** never. Nothing is generated for the catalog.

## HRESX003

**Warning.** A locale file is missing a key that the neutral file has. A regional file such as `ar-EG` may omit keys that its parent `ar` file has.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." }, "conflict": { "closed": "Order is closed." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "missing": "الطلب غير موجود." } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." }, "conflict": { "closed": "Order is closed." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "missing": "الطلب غير موجود.", "closed": "الطلب مغلق." } } }
```

**Suppress:** never. Users of that language get the neutral text with no warning at run time.

## HRESX004

**Warning.** A locale file has a key, section, or root property that the neutral file does not. Nothing reads it, and it is usually a renamed or misspelled key.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "missing": "الطلب غير موجود.", "mising": "الطلب غير موجود." } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "missing": "الطلب غير موجود." } } }
```

**Suppress:** never. Delete or rename the key.

## HRESX005

**Error.** A translation does not use the same placeholders as the neutral text, including the `@` capture prefix.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "validation": { "limit": "At most {maxItems} items." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "limit": "الحد الأقصى {max} عناصر." } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "validation": { "limit": "At most {maxItems} items." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "limit": "الحد الأقصى {maxItems} عناصر." } } }
```

**Suppress:** never. The entry's translation is dropped.

## HRESX006

**Error.** A placeholder is malformed: positional (`{0}`), empty, underscore-only (`{_}`), unclosed, colliding with another placeholder after camelCase normalization (`{Name}` and `{name}`), with a bad alignment or format, or using a fractional or scaling format specifier (such as `{count:N1}`, `{count:0.0}`, or `{count:P}`) on a `$plural` count where CLDR plural selection is integer-only. Use named placeholders, integer formats like `{count:N0}` or `{count:D}` on plural counts, and write a literal brace as `{{` or `}}`.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "validation": { "limit": "At most {0} items." } } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "validation": { "limit": "At most {maxItems} items." } } } }
```

**Suppress:** never. The entry is skipped: a neutral entry gets no method, and a locale entry gets no translation.

## HRESX007

**Warning.** An entry's text is empty or only whitespace, so the generated method returns an empty string.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "" } } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

**Suppress:** never. Write the text, or remove the key.

## HRESX008

**Error.** `{@name}` is used outside the `errors` section. It captures a value into `Error.Params`, which only errors have.

**Wrong**

```json
// Orders.en.res.json
{ "messages": { "shipped": "Order {@orderNumber} shipped." } }
```

**Right**

```json
// Orders.en.res.json
{ "messages": { "shipped": "Order {orderNumber} shipped." } }
```

**Suppress:** never. The entry is skipped: a neutral entry gets no method, and a locale entry gets no translation.

## HRESX009

**Error.** A plural entry is invalid: `$plural` must name a parameter, the locale must have a built-in Unicode CLDR 48 cardinal plural rule, the categories are `zero`, `one`, `two`, `few`, `many`, and `other`, each category must be supported by the locale's CLDR rule (with `zero` allowed on every locale as an exact-`0` override), each value must be a string, and `other` is required.

**Wrong**

```json
// Orders.en.res.json
{ "text": { "items": { "$plural": "count", "one": "1 item." } } }
```

**Right**

```json
// Orders.en.res.json
{ "text": { "items": { "$plural": "count", "one": "1 item.", "other": "{count} items." } } }
```

**Suppress:** never. The entry is skipped: a neutral entry gets no method, and a locale entry gets no translation.

## HRESX010

**Error.** Two entries produce the same wire code: from two catalogs, from the same key under `errors` and `messages`, from a catalog and a hand-written `*ErrorCodes` class, or from two hand-written constants. Clients could not tell the two errors apart.

**Wrong**

```json
// Orders.en.res.json
{ "name": "Order", "prefix": "order", "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

```json
// Billing.en.res.json
{ "name": "Billing", "prefix": "order", "errors": { "checkout": { "not_found": { "missing": "No order to bill." } } } }
```

**Right**

```json
// Orders.en.res.json
{ "name": "Order", "prefix": "order", "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

```json
// Billing.en.res.json
{ "name": "Billing", "prefix": "billing", "errors": { "checkout": { "not_found": { "missing": "No order to bill." } } } }
```

**Suppress:** never. Rename one code or its prefix.

## HRESX011

**Error.** A key produces a C# name that clashes with another key (including across catalogs sharing a namespace and base name), with its enclosing class, or with the reserved `Codes` class, or that is not a valid identifier. Two entries clash also when they are under different [error kinds](#hresx016).

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "conflict": { "already_paid": "Order is paid.", "alreadyPaid": "Order is paid." } } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "conflict": { "already_paid": "Order is paid." } } } }
```

**Suppress:** never. No member is generated for the second key.

## HRESX012

**Warning.** A locale file sets JSON or `AdditionalFiles` metadata (`Namespace`, `ClassName`, `Prefix`, `Visibility`, `CodeSeparator`, or `Isolate`) differently from the neutral file's effective value. Only the neutral file's value is used.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "missing": "الطلب غير موجود." } } }
```

```xml
<ItemGroup>
  <AdditionalFiles Include="Orders.ar.res.json" Prefix="sales" />
</ItemGroup>
```

**Right**

Set the value in the neutral file's JSON, or with `Include` on the neutral file's item. The package adds the other catalog files during the build, so `<AdditionalFiles Update="…">` matches nothing and changes nothing.

```json
// Orders.en.res.json
{ "prefix": "sales", "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "missing": "الطلب غير موجود." } } }
```

**Suppress:** never. The value on the locale file does nothing.

## HRESX013

**Error.** A catalog has an `errors` or `messages` section, but the project does not reference `Headless.Primitives`, which defines the types those methods return.

**Wrong**

A project without `Headless.Primitives`:

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

**Right**

Add the package, or keep only a `text` section.

```xml
<ItemGroup>
  <PackageReference Include="Headless.Primitives" />
</ItemGroup>
```

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

**Suppress:** never. Nothing is generated for the section.

## HRESX014

**Error.** `[GenerateErrorLocalizer]` is on a class that is not a top-level, non-static, non-generic `partial` class.

**Wrong**

```csharp
[GenerateErrorLocalizer]
public static partial class AppErrorLocalizer;
```

**Right**

```csharp
[GenerateErrorLocalizer]
public sealed partial class AppErrorLocalizer;
```

**Suppress:** never. No localizer is generated.

## HRESX015

**Error.** `[GenerateErrorLocalizer]` needs `IErrorDescriptionLocalizer`, but the project does not reference `Headless.Api.Abstractions`.

**Wrong**

A project without `Headless.Api.Abstractions`:

```csharp
[GenerateErrorLocalizer]
public sealed partial class AppErrorLocalizer;
```

**Right**

```xml
<ItemGroup>
  <PackageReference Include="Headless.Api.Abstractions" />
</ItemGroup>
```

```csharp
[GenerateErrorLocalizer]
public sealed partial class AppErrorLocalizer;
```

**Suppress:** never. No localizer is generated.

## HRESX016

**Error.** An `errors` entry in the neutral file is not directly under a kind, or the kind is unknown or misspelled. The kinds are `invalid_request`, `validation`, `unauthenticated`, `forbidden`, `not_found`, `conflict`, `precondition_failed`, `rate_limited`, and `unavailable`. A neutral entry is `errors.<group>.<kind>.<name>`, and the group is optional.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "missing": "Order was not found." } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

The kind is not part of the wire code or the generated member, so adding it changes neither. See [the error catalog rules](utilities.md#headlessresourcesgenerator).

**Suppress:** never. No member is generated for the entry.

## HRESX017

**Error.** An error kind contains a group, another kind, or a plural entry without `"$plural"`. A kind holds entries only, so it goes inside the group.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "not_found": { "checkout": { "missing": "Order was not found." } } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

**Suppress:** never. No member is generated for what the inner object holds.

## HRESX018

**Error.** A translation file repeats the kind level. Only the neutral file states kinds.

**Wrong**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "not_found": { "missing": "الطلب غير موجود." } } } }
```

**Right**

```json
// Orders.en.res.json
{ "errors": { "checkout": { "not_found": { "missing": "Order was not found." } } } }
```

```json
// Orders.ar.res.json
{ "errors": { "checkout": { "missing": "الطلب غير موجود." } } }
```

**Suppress:** never. Move the entries of the kind up one level.

## HRESX019

**Error.** An error entry is missing required parameter types in `@<key>.params`, or an `@<key>` metadata block is invalid. In the neutral catalog, a sibling `"@<key>"` object may declare optional `"description"` (non-empty string) and `"isolate"` (`true` or `false`) in `errors`, `messages`, or `text`, and `"params"` in `errors` only (inside the same error kind). Every `{@name}` placeholder (except `"$plural": "@count"`, which is always `long`) and every wire-only parameter in `errors` must declare its type in `"params": { "@name": "<type>" }`. Every key in `params` must start with `@`, map to a supported scalar type (`string`, `bool`, `int`, `long`, `decimal`, `double`, `Guid`, `DateOnly`, `DateTimeOffset`, `TimeSpan`, or `any`; wire-only non-`any` types may end with `?`), and cannot duplicate or collide case-insensitively with another `params` entry, a non-captured placeholder, or a `$plural` parameter. Metadata keys cannot attach to groups, and translation files omit `@<key>` blocks.

**Wrong**

```json
// Orders.en.res.json
{
  "errors": {
    "conflict": {
      "duplicate_reference": "An order with this reference already exists.",
      "@duplicate_reference": {
        "params": ["existingOrderId"]
      }
    }
  }
}
```

**Right**

```json
// Orders.en.res.json
{
  "errors": {
    "conflict": {
      "duplicate_reference": "An order with this reference already exists.",
      "@duplicate_reference": {
        "params": {
          "@existingOrderId": "Guid"
        }
      }
    }
  }
}
```

**Suppress:** never. An entry whose own metadata is missing or invalid gets no method. An orphan, misplaced, or translation metadata block is ignored, and its entry is still generated.

## HRESX020

**Warning.** A plural entry omits one or more CLDR cardinal plural categories expected for its locale, so counts in those categories fall back to `other` and read grammatically wrong (for example, an Arabic plural with only `one` and `other` falls back to `other` for `2`–`99`). Exact-`0` `zero` forms and millions-only `many` forms (French, Portuguese, Spanish, Italian, Catalan, Breton, Ladin, Sicilian, Venetian) are exempt; Latvian `zero` is required because it matches `10`–`20`, `30`, `100`, and similar counts.

**Wrong**

```json
// Orders.en.res.json
{ "text": { "items": { "$plural": "count", "one": "1 item.", "other": "{count} items." } } }
```

```json
// Orders.ar.res.json
{ "text": { "items": { "one": "عنصر واحد.", "other": "{count} عنصر." } } }
```

**Right**

```json
// Orders.en.res.json
{ "text": { "items": { "$plural": "count", "one": "1 item.", "other": "{count} items." } } }
```

```json
// Orders.ar.res.json
{
  "text": {
    "items": {
      "one": "عنصر واحد.",
      "two": "عنصران.",
      "few": "{count} عناصر.",
      "many": "{count} عنصراً.",
      "other": "{count} عنصر."
    }
  }
}
```

**Suppress:** only if the phrasing is intentionally identical to `other` for the omitted categories; otherwise add the missing forms.

## HRESX100

**Warning.** An error gets its code from a string literal: in an `Error` factory such as `Error.Conflict(code, message)`, in the constructor of an error type, in the base call of your own error type, or in a `Code` set by an initializer or `with`. A code typed by hand has no translation and can drift from the codes clients know.

**Wrong**

```csharp
public static class OrderFailures
{
    public static ConflictError Closed() => Error.Conflict("order:closed", "Order is closed.");
}
```

**Right**

Add the entry to a catalog and use the generated member.

```json
// Orders.en.res.json
{ "name": "Order", "prefix": "order", "errors": { "checkout": { "conflict": { "closed": "Order is closed." } } } }
```

```csharp
public static class OrderFailures
{
    public static ConflictError Closed() => OrderErrors.Checkout.Closed();
}
```

**Suppress:** fair when the code belongs to another system and you pass it through unchanged. Give that reason in the pragma.

## HRESX101

**Warning.** A validation rule of a request has its text in `WithMessage`, and the catalogs of the project have two or more languages. Every client reads that text in the one language it was written in. The rule covers a literal, a constant, an interpolated string, and a lambda that returns one.

It looks at the validators of `Headless.Mediator` requests, and in the same project at the shared rules they call, the nested validators they create, and their base validators. It says nothing about a validator of options, whose text is for the person who runs the host, or about a rule that also calls `WithErrorCode`, because an [`IErrorDescriptionLocalizer`](api/errors-and-localization.md#what-clients-branch-on-and-what-is-localized) can translate by that code.

**Wrong**

```json
// Orders.en.res.json
{ "name": "Order", "prefix": "order", "errors": { "validation": { "name_too_long": "The name is too long." } } }
```

```json
// Orders.ar.res.json
{ "errors": { "name_too_long": "الاسم طويل جدا." } }
```

```csharp
public sealed record CreateOrder(string Name) : IRequest;

public sealed class CreateOrderValidator : AbstractValidator<CreateOrder>
{
    public CreateOrderValidator() => RuleFor(x => x.Name).MaximumLength(100).WithMessage("The name is too long.");
}
```

**Right**

Attach the entry of the catalog, which also gives the client a code.

```json
// Orders.en.res.json
{ "name": "Order", "prefix": "order", "errors": { "validation": { "name_too_long": "The name is too long." } } }
```

```json
// Orders.ar.res.json
{ "errors": { "name_too_long": "الاسم طويل جدا." } }
```

```csharp
public sealed record CreateOrder(string Name) : IRequest;

public sealed class CreateOrderValidator : AbstractValidator<CreateOrder>
{
    public CreateOrderValidator() =>
        RuleFor(x => x.Name).MaximumLength(100).WithError(() => OrderErrors.NameTooLong());
}
```

Pass a lambda, never the string itself: a validator is built once, so `WithMessage(OrderText.NameHint())` keeps the language of the first request.

The rule cannot see a shared rule in a project that has no catalog of its own, or a nested validator that arrives through the constructor as `IValidator<T>`. Check that text by hand.

**Suppress:** fair when only your own code sends the request, such as a job, so no client reads the text. Give that reason in the pragma.
