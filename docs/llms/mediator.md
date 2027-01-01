---
domain: Mediator
packages: Mediator
---

# Mediator

> Requests, one handler each, built-in validation, and behaviors around every send, usable from any host.

## Orientation

`Headless.Mediator` sends a request to the one class that handles it, in the same process and the same scope.

- **Declare** a request as `IRequest<Result<T>>`, or as `IRequest` when it has no value to return, and its handler as `IRequestHandler<TRequest, Result<T>>` or `IRequestHandler<TRequest>`. Every handler returns a [`Result`](extensions.md#headlessprimitives).
- **Register** nothing per handler. The build adds every handler of a project to the module that project declares (`public sealed partial class AppModule : IModule;`), and the host adds the module once. See [Generated module](core.md#generated-module).
- **Send** through the scoped `ISender`.
- **Validate** by writing a FluentValidation `IValidator<TRequest>` beside the request. The module registers it, and every send runs it.
- **Wrap** every send with an `IRequestBehavior`.

It has no notifications, no streams, and no `Unit` type. For an event with several receivers, or for work in another process, use [Messaging](messaging.md). For work that runs later, use [Jobs](jobs.md).

This domain has one package and no provider choice.

## Agent Rules

- Do not install `Mediator`, `Mediator.SourceGenerator`, or `MediatR` beside this package. Their `IRequest` and `IRequestHandler` are other types, and the generated module does not register their handlers.
- Never register a handler by hand in a project that declares a module. Write the class, and keep the one `services.AddModule<...>()` call.
- Inject `ISender`, not a handler. A handler resolved directly skips validation and every behavior.
- Do not declare a request that only one job or one consumer sends, unless it needs a validator or a behavior. Put the work in that class. See [Send outside HTTP](#send-outside-http).
- Return `OrderErrors.NotFound()` from a handler for a failure you expect. Code that a handler calls may still throw an `Error`. The mediator does not catch it, and an endpoint answers both the same way.
- For a request with no value, declare `IRequest` and `IRequestHandler<TRequest>`, and return `Result.Success`. Do not invent an empty response type.
- Check the result of every `Send`. A failed validation is a returned failure, not an exception. A job returns it ([Return an error](jobs/failures.md#return-an-error)), and so does a consumer ([Classification](messaging/retries.md#classification)).
- Declare requests as classes or record classes. A handler of a struct request is the build error [HA006](diagnostics.md#ha006).
- Give a derived request a handler of its own. A handler serves the exact type of its request, never a type that derives from it.
- Do not register a validator by hand, and do not call `AddValidatorsFromAssembly`. The module registers every validator of its project. [Validators and definition providers](core.md#validators-and-definition-providers) covers a decorator, an open generic validator, and one that needs an argument.
- Do not register anything that runs validators, and do not add `ValidateArguments()` or `Validate<T>()` to an endpoint for the sake of a request it sends: endpoint validation skips every mediator request.
- Do not take a mediator request as an endpoint argument without sending it. Nothing validates it then.
- Write a behavior for all requests and test the request inside it, such as `if (request is not IAudited)`. A narrower constraint on `InvokeAsync` does not compile (CS0425).
- Keep authentication and authorization out of behaviors. Use `app.UseAuthentication()`, `app.UseAuthorization()`, and `[Authorize]` or `RequireAuthorization()` on the endpoint. A behavior runs after model binding, so an abusive payload is already deserialized, and it runs on every internal `Send()`, so handler-to-handler calls fail with spurious 401 or 403 errors.
- Keep tenancy enforcement out of behaviors. Use the `RequireTenant()` endpoint convention or `[RequireTenant]` from `Headless.Api`. On a worker, console, or consumer path, set the tenant explicitly with `using (currentTenant.Change(tenantId))` around `sender.Send()`.
- Do not write an idempotency behavior. A behavior sees only the typed response, so it cannot replay the original status code, headers, or body, and it fires on internal `Send()` calls too. Use `Headless.Idempotency.ResponseReplay`: `services.AddHeadlessHttpIdempotency(configuration)` and `app.UseHeadlessHttpIdempotency()`. A handler that must fence its own writes reads `HttpContext.GetHttpIdempotencyContext()` and calls `unit.Idempotency.FenceAsync(context.Admission)` inside its own unit of work.
- Keep HTTP response shaping out of behaviors. Exception handlers, problem-details factories, and response compression belong in `Headless.Api` or ASP.NET Core middleware.
- Expect request and response payloads in logs only in the Development environment. See [Logged fields and payloads](#logged-fields-and-payloads). A validator message that embeds `{PropertyValue}` writes the rejected value into the validation entry in every environment, so keep such messages off sensitive properties.

## Core Concepts

### What one send does

1. `ISender` finds the handler registered for the exact type of the request and the response type asked for. With none it throws `InvalidOperationException`, whose message names the request.
2. Every registered `IValidator<TRequest>` runs once, one at a time, in registration order. Any failure returns one failed result with the failures of all of them. Its error is a `ValidationError`: each field in camelCase, with the code, message, and params of every rule it breaks. No behavior and no handler runs then.
3. The behaviors run, the first one registered outermost.
4. The handler runs. It is scoped, and so is everything it injects.

Validation comes before the behaviors, so it runs exactly once per send, also when a behavior answers without the handler or calls `next` twice. A request that a behavior replaces is not validated again.

A send adds no allocation of its own while the request has no validator and every behavior is a singleton registered by its type, as in `AddSingleton<IRequestBehavior, MyBehavior>()`.

An endpoint that maps the request answers a refused one with 422 and problem details.

### Built-in behaviors

The types are internal. Register them through the extensions. Each call is idempotent.

| Extension | Runs | Logs |
| --- | --- | --- |
| `AddMediatorRequestResponseLoggingBehaviors` | Before the handler, and after it returns | Debug `Mediator:Message`, then Debug `Mediator:Response` |
| `AddMediatorSlowRequestsLoggingBehaviors` | Around the handler | Warning `Mediator:SlowMessage` when the handler takes 1 second or longer |
| `AddMediatorLoggingBehaviors` | Both of the above | |

`{@Response}` is the value of a successful result, or the error of a failed one. The response type name is the name of the value type, and `Result` for a request without a value.

They log the user ID of the scope's `ICurrentUser`, and none when the host registers no `ICurrentUser`.

### Logged fields and payloads

| Event (ID) | Level | Fields outside Development | Added in Development |
| --- | --- | --- | --- |
| `Mediator:Message` (1) | Debug | user ID, request type name | `{@Message}` |
| `Mediator:Response` (2) | Debug | user ID, request and response type names | `{@Message}`, `{@Response}` |
| `Mediator:SlowMessage` (3) | Warning | user ID, elapsed time, request and response type names | none |
| `Mediator:Validation` (4) | Debug | request type name, each failure as `Property: message` | `{@Message}` |
| `Mediator:SlowMessagePayload` (5) | Debug | not written | request and response type names, `{@Message}`, `{@Response}` |

`Mediator:Validation` needs no registration. It is the only entry of a refused request, because the logging behaviors never see one.

Payloads appear only when `IHostEnvironment.IsDevelopment()` is true. A host with no `IHostEnvironment` registered counts as Production. The 1-second slow-request threshold is fixed. Treat `Mediator:SlowMessage` as an alert for unusually slow handlers, not as a performance monitor.

### Put each concern at the right layer

A cross-cutting concern works on the typed request and behaves the same from an API, a queue consumer, a job, or a CLI. A boundary concern depends on the HTTP request, the wire bytes, or the security context set before model binding. A behavior cannot run before the body is deserialized and cannot see the raw HTTP response, so a boundary concern cannot live there.

| Concern | Where it lives | Why |
| --- | --- | --- |
| Validation | Every send, built in | Works on the typed request. |
| Request and response logging | Behavior | Works on the typed request and response. |
| Slow-request alerts | Behavior | Works on the typed request. |
| Typed response transforms | Behavior | Works on the typed response. |
| Authentication and authorization | ASP.NET Core middleware | Decided before model binding; needs `HttpContext`. |
| Tenant enforcement | ASP.NET Core authorization (`Headless.Api`) | Decided before model binding; needs `HttpContext`. |
| Idempotency replay | `Headless.Idempotency.ResponseReplay` middleware | Replays status, headers, and body bytes; caps the body before binding. |
| Response compression | ASP.NET Core middleware | Transforms bytes after serialization. |
| Problem-details shaping | `Headless.Api` factories and exception handler | Shapes the HTTP response. |

---

## Headless.Mediator

Requests, handlers, validation, and behaviors for application code that runs in one process.

### Setup

```bash
dotnet add package Headless.Mediator
```

Declare a request, its handler, and a validator:

```csharp
using FluentValidation;
using Headless.Mediator;
using Headless.Primitives;

public sealed record CreateOrder(string ProductId) : IRequest<Result<CreateOrderResponse>>;

public sealed record CreateOrderResponse(Guid OrderId);

public sealed class CreateOrderHandler : IRequestHandler<CreateOrder, Result<CreateOrderResponse>>
{
    public ValueTask<Result<CreateOrderResponse>> HandleAsync(CreateOrder request, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult<Result<CreateOrderResponse>>(new CreateOrderResponse(Guid.NewGuid()));
    }
}

public sealed class CreateOrderValidator : AbstractValidator<CreateOrder>
{
    public CreateOrderValidator()
    {
        RuleFor(x => x.ProductId).NotEmpty();
    }
}
```

Add the module of the project that declares them, once. It registers the handler and the validator:

```csharp
using Headless.Hosting;

// The project declares it once, in namespace MyApp: public sealed partial class AppModule : IModule;
builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddMediatorLoggingBehaviors(); // optional
```

Send it from any service of the scope:

```csharp
public sealed class Checkout(ISender sender)
{
    public async Task<Result<Guid>> PlaceAsync(string productId, CancellationToken cancellationToken)
    {
        var result = await sender.Send(new CreateOrder(productId), cancellationToken);

        return result.Map(response => response.OrderId);
    }
}
```

An HTTP endpoint needs no such service: map the request to a route with [the Minimal API mapping](api/minimal-api.md).

**Verify:** in a test, `sender.Send(new CreateOrder(""))` returns a failed result with a `ValidationError`, and `sender.Send(new CreateOrder("sku-1"))` returns a successful one. A send that throws "No handler is registered for the request" means that the module of the handler's project is not added. So does an error that `ISender` is not registered, or a Minimal API endpoint that infers its `ISender` parameter as the body: a host that adds no handler has an `ISender` only after `ConfigureHeadlessMinimalApi` or a logging behavior extension.

### Requests without a value

```csharp
public sealed record CancelOrder(Guid OrderId) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}
```

`IRequest` is short for `IRequest<Result>`, and `IRequestHandler<CancelOrder>` for `IRequestHandler<CancelOrder, Result>`.

One class may handle several requests. It implements the interface once for each.

### Write a behavior

A behavior is one class for all requests:

```csharp
builder.Services.AddSingleton<IRequestBehavior, AuditBehavior>();

public interface IAudited;

public sealed class AuditBehavior(ILogger<AuditBehavior> logger) : IRequestBehavior
{
    public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request,
        RequestNext<TRequest, TResponse> next,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
        where TResponse : IResultFactory<TResponse>
    {
        if (request is not IAudited)
        {
            return await next.Invoke(request, cancellationToken);
        }

        var response = await next.Invoke(request, cancellationToken);
        logger.LogInformation("Audited {Request}", typeof(TRequest).Name);

        return response;
    }
}
```

- **Order.** The first behavior registered is the outermost.
- **Lifetime.** Prefer a singleton. It reads a scoped service from `next.Services`, never from its constructor. A transient, or an instance instead of a type, costs an allocation per send.
- **Refuse a request** by returning `TResponse.Failure(error)`, such as `return TResponse.Failure(Error.Conflict("order:closed", "The order is closed."));`, and not calling `next`.
- **Read the outcome** of any response with `response.TryGetError(out var error)`.
- **Retry** by calling `next` again. The later behaviors and the handler run again in the same scope, and the validators do not.

### Test a handler, a behavior, or a caller

- **A handler:** construct it and call `HandleAsync`.
- **A behavior:** call `InvokeAsync` with a `RequestNext` that you create from a delegate.
- **A caller:** register another handler after the module. The last registration of `IRequestHandler<CreateOrder, Result<CreateOrderResponse>>` wins, and validation and behaviors still run. Name both type arguments, also for a request without a value: the sender asks for `IRequestHandler<CancelOrder, Result>`. A handler registered as `IRequestHandler<CancelOrder>` makes the first send or mapped endpoint throw `InvalidOperationException`.

```csharp
var next = new RequestNext<CreateOrder, Result<CreateOrderResponse>>(
    (request, ct) => ValueTask.FromResult<Result<CreateOrderResponse>>(new CreateOrderResponse(Guid.Empty)),
    provider
);
```

### Send outside HTTP

A worker, a job, or a consumer sends in the scope it runs in. Set the tenant around the send. A job and a consumer return a result too, so they can return the command's error as their own:

```csharp
using (currentTenant.Change(tenantId))
{
    var result = await sender.Send(new CancelOrder(Guid.Empty), cancellationToken);
}
```

Send a request from a job or a consumer when other code sends it too, such as an endpoint, or when the work needs its validator or a behavior. Otherwise write the work in the job or the consumer itself, and declare no request and no handler. Each attempt runs in its own scope, so the class injects the same services as a handler, and it returns the same `Result`.

Before you move the work of an existing request into its job or consumer, check what the send did for it:

- **Validators and behaviors** run only on a send. Check the values of a message or of job arguments in the class itself, and move a concern that every run needs to [jobs middleware](jobs/declaring.md#middleware) or [messaging middleware](messaging/middleware.md).
- **The identity stays.** Keep the identity in `[Job]`, `[BusConsumer]`, or `[QueueConsumer]` as it is, because stored runs, schedules, and inbox rows use it. The class name is free to change.

### Register handlers without a module

A project that declares no module registers each handler with one call. The module makes the same calls. The build of the host counts the project's handlers and does not check that you registered each one, and the project gets none of the build rules below.

```csharp
services.AddRequestHandler<CreateOrder, Result<CreateOrderResponse>, CreateOrderHandler>();
services.AddRequestHandler<CancelOrder, Result, CancelOrderHandler>();
```

Adding the same class twice changes nothing. Adding a second class for one request throws `InvalidOperationException` at registration, and the message names both classes. Two modules with a handler for the same request are reported by the build of the host, as [HA020](diagnostics.md#ha020).

### Build rules

A mistake in a handler fails the build. [Headless diagnostics](diagnostics.md#ha003) explains each rule:

- [HA003](diagnostics.md#ha003): two handlers of one request in one project.
- [HA004](diagnostics.md#ha004): a generic handler that nothing derives from.
- [HA005](diagnostics.md#ha005): a handler, request, or response that generated code cannot see.
- [HA006](diagnostics.md#ha006): a struct request or handler.

The build of the host then checks all projects together: [HA020](diagnostics.md#ha020) reports a request that two projects handle, and [HA022](diagnostics.md#ha022) one that a project sends and nobody handles.

One source generator cannot see what another one writes. When a generator writes the request or response type itself, the build can fail with CS0246 in `<Module>.RequestHandlers.g.cs`. Declare that type by hand, or move it to a project that this one references.

### Metrics

The mediator times every send under the `Headless.Mediator` meter (`MediatorDiagnostics.MeterName`). Subscribe with `metrics.AddMediatorInstrumentation()` (namespace `OpenTelemetry.Metrics`), or with `AddMeter` and the constant. `builder.AddHeadless()` with `OpenTelemetry.Enabled` already subscribes to every `Headless.*` meter. Nothing is recorded until something subscribes, and a send then reads no clock.

`headless.mediator.request.duration` is a histogram in seconds. One point covers one `Send`: its validators, its behaviors, and its handler. A request sent from inside another handler records its own point, and its time is also part of the outer one.

| Attribute | Value |
| --- | --- |
| `headless.mediator.request` | The full name of the request type. |
| `headless.mediator.outcome` | `success`, `failure` for a returned error (a failed validation included), `exception` for anything thrown, or `canceled` when the caller's token ended the send. |
| `error.type` | The error code of a returned or thrown `Error`, or the full type name of any other exception. Absent on `success` and `canceled`. |

No point carries a value of the request or the response, a user, or a tenant. The mediator adds no span: the endpoint, job, or consumer that sends the request already has one. A send that finds no handler throws before anything is timed.

An error code is a metric dimension, so keep codes fixed and put changing values in the error's params.

**Verify:** in a test, record one host with `TelemetryRecorder.ForMeterFactory(provider.GetRequiredService<IMeterFactory>(), MediatorDiagnostics.MeterName)` from `Headless.Testing`, send one request, and read one point from `recorder.Of("headless.mediator.request.duration")`.

### Design and runtime behavior

- `ISender` and the handlers are scoped. Resolve `ISender` from a scope, not from the root provider.
- A request may implement `IRequest<TResponse>` for several response types, with a handler for each. Name the one you want: `sender.Send<Result<string>>(request)`. An endpoint method, such as `MapGet<TRequest>`, refuses such a request.
- Exceptions from validators, behaviors, and handlers reach the caller unchanged, a thrown `Error` included. Nothing turns one into a result, and nothing retries.
- Nothing scans assemblies and nothing emits code at run time, so the package works with trimming and ahead-of-time compilation.
