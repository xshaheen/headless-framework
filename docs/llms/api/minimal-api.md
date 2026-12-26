---
domain: API & Web
packages: Api.MinimalApi
---

# Minimal API

> Part of [API & Web](../api.md). Mediator dispatch, `Result<T>` responses, endpoint groups, group validation, and API surfaces for Minimal API endpoints, and what changes when you move an MVC action to one.

## Headless.Api.MinimalApi

ASP.NET Core Minimal API integration: JSON configuration, mediator dispatch, `Result<T>` responses with complete OpenAPI metadata, FluentValidation filters, and entity-tag concurrency.

### API and behavior

- `ConfigureHeadlessMinimalApi()`: applies the Headless JSON conventions to Minimal API `JsonOptions`, indented in Development and Test. It also binds an enum outside the body by the host's `EnumNaming`, when it has one, and refuses a content type only after authorization. See [the 415 order](../api.md#standard-middleware-order). Exception handling comes from `AddHeadlessProblemDetails()`, and validation is per endpoint or per group.
- `result.ToHttpResult()` on a `Result<T>` or a `Result`, and `result.ToCreatedHttpResult(value => location)` on a `Result<T>`: on success, 200 with the value, 204 for a `Result`, or 201 with the value and a `Location` field. On failure, the error's problem-details response. They return `ApiHttpResult<T>`, `ApiHttpResult`, and `ApiCreatedHttpResult<T>`, which publish only the success type to OpenAPI. `Headless.OpenApi` documents the error responses on every operation. See [openapi.md](../openapi.md#headlessopenapi).
  - The problem body is built when the result executes, from the request's `IProblemDetailsCreator`, so the endpoint never injects the creator.
  - `error.ToHttpResult()` answers an error you hold, with no result around it. It returns `ApiErrorHttpResult`, which also fits your own union: `Results<Ok<OrderView>, ApiErrorHttpResult>`.
  - All of these types implement `IResultOutcome`, so code that receives any value can ask whether it is a failure. A `RunAsync` block that returns a failed one rolls back. `Results<...>` and ASP.NET Core's own results do not implement it: to let such code see the failure, return the Headless type to it and build the union afterwards. A block that returns `Results<...>` fails the build ([`HF3003`](../core.md#hf3003)).
  - A custom error's `Metadata` reaches the body as its descriptor's `params` (`error.params`), never as top-level extensions.
  - Before it executes, a result reports `IStatusCodeHttpResult.StatusCode` for the framework's errors only. An application error reports `null`, because only the request's mappings know its status.
- `result.ToAcceptedHttpResult()`, `ToAcceptedHttpResult(value => location)`, and, for a `Result`, `ToAcceptedHttpResult(location)`: 202 Accepted for work that continues after the response, such as an enqueued job. It writes the value, or no body for a `Result`. The `location` overloads add a `Location` field. They return `ApiAcceptedHttpResult<T>`, or `ApiAcceptedHttpResult` for a `Result`, which publishes only the 202 response to OpenAPI. On failure they answer the error's problem with no `Location`, and the location callback never runs.
- `ISender.DispatchAsync(request, ct)`, `ISender.DispatchCreatedAsync(request, value => location, ct)`, and `ISender.DispatchAcceptedAsync(request, ct)` or `DispatchAcceptedAsync(request, location, ct)`: send a `Mediator` `IRequest` whose handler returns `Result<T>` or `Result`, and return the matching HTTP result. A `null` request answers 400 without reaching the mediator.
- `MapGetRequest`, `MapDeleteRequest`, `MapPostRequest`, `MapPutRequest`, and `MapPatchRequest`: map a route whose whole handler is bind, dispatch, respond, for a `Mediator` `IRequest`. `MapPostRequestFromParameters`, `MapPutRequestFromParameters`, and `MapPatchRequestFromParameters` bind a write from the route, the query string, and one body member. `<TRequest, TResponse>` returns 200 with the value. `<TRequest>` returns 204. The `MapPost*<TRequest, TResponse>(pattern, value => location)` overloads return 201. The request's handler may return `Result<TResponse>` or `Result`, or the plain `TResponse` or Mediator `Unit`: the same call maps either, because the compiler picks the overload whose constraint the request's response type meets. A plain handler reports a failure by throwing, and the Headless exception handler writes the problem response.
- `IEndpointGroup` and `app.MapEndpoints()`: one class declares a set of endpoints, and one call maps every such class of the added modules. `MapEndpoints<TGroup>()` maps one of them under a prefix or a policy. See [Endpoint groups](#endpoint-groups).
- `MapGetLocaleValues<TEnum>(pattern)`: maps a GET route that reads `IEnumLocaleAccessor`, returns 200 OK with `CollectionEnvelope<EnumLocale<TEnum>>` (`{ "items": [...] }`), and applies `VaryByAcceptLanguage()` so shared caches vary by `Accept-Language`.
- `.ValidateArguments()` on a route group or endpoint: validates each handler argument that has a registered `IValidator<T>`. `.Validate<T>()` on one endpoint: validates one argument type with `MinimalApiValidatorFilter<T>`. Both answer 422. `.Validate<T>()` also answers 400 when the argument is missing. `Headless.OpenApi` documents the 400 on every operation that binds a value and the 422 on every operation.
- `.RejectEnumNumbers()` on a route group or endpoint: answers 400 `g:invalid_parameter_value` naming the value when an enum arrives as a number in a route, query, header, or form value. `MapApiSurface(...)` applies it to every surface endpoint.
- `.WithoutStandardProblemResponses()` and `.WithStandardProblemResponses()` on a route group, endpoint, or `MapApiSurface(...)`: leave the 404, 409, and 422 problem responses out of the OpenAPI document, or put them back. The innermost setting wins.
- `app.MapApiSurface(name)`: maps a surface's route group with its prefix, authorization, tenancy, and OpenAPI tag defaults.
- `.RequirePermission(permission)` on a route group or endpoint: refuses a caller who lacks the `Permission` with 403, and an anonymous one with 401. It needs `AddHeadlessPermissions(...)`. See [permissions.md](../permissions.md).
- `.RunToCompletion()` on a route group or endpoint: lets the handler finish after the client disconnects. Its `CancellationToken` and `HttpContext.RequestAborted` are never cancelled once the arguments are bound.
- `.TreatBlankFormValuesAsMissing()` on a route group or endpoint: treats a form field sent empty or as white space as not sent, so an optional member binds `null` and a required one answers 400.
- `.WithEntityTag()` on a route group or endpoint, and `.RequireIfMatch()`: entity-tag concurrency filters. An endpoint that carries `RequireIfMatchAttribute` as metadata instead, through `.WithMetadata(new RequireIfMatchAttribute())`, its route group, or the attribute on the handler method, gets the same `If-Match` check once `AddHeadlessMinimalApiEntityTagConcurrency()` is registered. Combining both on one endpoint checks the request once.
- The extensions and result types are in the `Headless.Api` namespace. Import `Headless.Api` and `Headless.Primitives` (for `Result<T>` and `Result`). Do not write a local bridge.

### Design constraints

- **The `ISender.Dispatch*Async` helpers require `Result<T>` or `Result`.** In your own handler, send a `Mediator` request that returns a plain value with `sender.Send(...)` and return `TypedResults.Ok(value)`, or map the route with a `Map*` helper.
- **The `Map*` helpers answer what the plain handler returned.** A `null` value answers 200 with no body. They never turn a value into an error, so for a missing entity `throw Error.NotFound("Order", id)` rather than returning `null`. The location callback of a 201 route receives the value as the handler returned it. Naming `Result<T>` as the `TResponse` of a plain call throws `InvalidOperationException` when the route is mapped: name `T` instead. Naming `Result` throws too: use the `<TRequest>` form.
- **A `Result` has no 201 conversion.** A created resource has at least an id, so return `Result<T>` and use `ToCreatedHttpResult`.
- **Never return a raw `Result<T>` or `Result` from a handler.** ASP.NET Core cannot turn it into a response. Convert it, or the build fails with [HE004](../core.md#he004), in every project that reaches `Headless.Checks`, also through another package. The rule reads the lambda, the method group, or the delegate type at the `MapGet`, `MapPost`, `MapPut`, `MapPatch`, `MapDelete`, `MapMethods`, `Map`, or `MapFallback` call, and the fix is to return `result.ToHttpResult()`, `ToCreatedHttpResult(...)`, or `ToAcceptedHttpResult()`. It cannot see a handler held in a variable or parameter of type `Delegate`, one passed to your own mapping method, or a result that a conditional, a `switch`, or a cast turns into `object`. A declared `Result` return type it cannot see then stops ASP.NET Core from building any endpoint, so every route answers 500. A handler that returns the result as `object` answers 500 on its own route. A handler held as a `RequestDelegate` answers an empty 200, even for a failure; [HF3001](../core.md#hf3001) reports it where it becomes one. A lambda that takes only the `HttpContext` becomes a `RequestDelegate` in the `Map*` call, so both rules report it there, and the fix is the same. To discard or store a result there, assign it: `_ = await service.PingAsync()` is not reported when the handler returns nothing.
- **No envelope-specific dispatch.** A handler that returns `Result<DataEnvelope<T>>`, `Result<CollectionEnvelope<T>>`, or `Result<MessageEnvelope>` gets that envelope as the 200 body and the OpenAPI schema.
- **The helpers and `Dispatch*Async` take `IRequest` only.** A message declared as Mediator's `ICommand` or `IQuery` does not compile with them: declare it as `IRequest`, and its handler as `IRequestHandler`. A pipeline behavior of yours constrained to `ICommand` or `IQuery` then stops running for that message, with no error: constrain it to an interface the message still implements, such as a marker of your own.
- **The `Map*Request` helpers bind the whole request from one source.** GET and DELETE use `[AsParameters]` (route values and the query string). POST, PUT, and PATCH use the JSON body, so a route value in the pattern never reaches the request.
- **The `FromParameters` helpers bind a write like a GET, plus one body member.** For `RenameOrder(Guid Id, RenameOrderBody Body)` on `PUT /orders/{id}`, `Id` comes from the route and `Body` is the JSON body. A missing, empty, or `null` body answers 400 unless the member is nullable. A request with no complex member reads no body, so it suits `POST /orders/{id}/archive`. Mark an array that comes from the query string `[FromQuery]`, because on a write ASP.NET Core reads an unmarked array from the body. Two complex members fail when the app builds its endpoints.
- **`RunToCompletion()` stops at the handler.** Reading the request body still stops when the client disconnects, and the handler does not run then. A request timeout has no effect once the handler runs, so give a call that can hang its own timeout. Take the `CancellationToken` as a handler parameter: one held inside an `[AsParameters]` type throws `InvalidOperationException` when the app builds its endpoints. `MapControllers().RunToCompletion()` covers every MVC action. For one action, pass `CancellationToken.None` to the calls that must finish.
- **`TreatBlankFormValuesAsMissing()` cannot tell a cleared field from an absent one.** Leave it off where a client clears a value by sending it empty. An item of a collection whose fields are all blank stays as it was sent, because ASP.NET Core reads a collection up to its first missing index, so a blank `Ids[0]` of a `List<int>` still answers 400. A blank constructor parameter of a form type answers 400 even when it is nullable or has a default, as long as another field of its object is sent, because ASP.NET Core requires every one of an object it creates: declare the optional fields of a positional record as properties (`record Profile(string Name) { public string? Nickname { get; init; } }`). An object whose fields are all blank is usually `null`. ASP.NET Core can still create one that holds a collection, directly or in a nested object, for example from a blank item (`Filter.Tags[0]=`) or for an `IFormFileCollection`, which it binds without any file. Such an object answers 400 when a member it requires is blank, and a nullable property marked `required` is one. So in an optional object that holds a collection, declare every other member as a nullable property and mark none of them as required. Without the convention, a form in which no field matches a form parameter passes `null` to the handler, even when the parameter is non-nullable. With it, that request answers 400. An endpoint that reads `HttpRequest.Form` or the body itself is left alone.
- **A failed result's `Value` is `null`.** The problem body exists only once the result executes against a request. To assert a failure's body in a test, execute the result against an `HttpContext`.
- **`ValidateArguments()` decides once per endpoint, when endpoints are built.** It keeps the handler parameters whose type has an `IValidator<T>` registration. An endpoint with none gets no filter. A validator registered after the endpoints are built is not seen. Do not also apply `.Validate<T>()` for the same argument, or its validators run twice.
- **An enum naming binds parameters by the host's spelling.** With [`AddHeadlessEnumNaming(...)`](../serialization.md#enum-naming), a plain enum parameter from the route, query, headers, or form binds the text a JSON body accepts, and an unknown name or a number answers 400 `g:invalid_parameter_value`, with no call on the endpoint. The handler sees the member name, not the client's text, in `HttpContext.Request.Query`, route values, headers, and form for that parameter.
- **Without an enum naming, `RejectEnumNumbers()` refuses only enum numbers.** Outside the body, ASP.NET Core binds an enum member name exactly as declared, answers its own generic 400 for anything else (other casing, an unknown name, a `[JsonStringEnumMemberName]` alias), and also binds a number. The convention refuses a value whose text, or any comma-separated part of a `[Flags]` value, starts with a digit or a sign. It checks route, query, and header values, a simple `[FromForm]` enum, the direct enum members of a `[FromForm]` type, and the members of an `[AsParameters]` type. An enum nested deeper in a form type is left to ASP.NET Core, which binds a number there. An endpoint with no enum parameter runs unchanged, and applying it twice has no further effect. Other bad simple values (`?page=abc`) and empty values get ASP.NET Core's generic bad-request. The Headless web preset writes enums by member name, so a value a client copies from a response or the OpenAPI document binds as it is. Do not alias an enum you bind from a route, query, header, or form value. Rename the member instead, because an alias binds only from the body.
- **Validate a mediator request in one place.** With `AddMediatorValidationRequestBehavior()` registered (see [mediator.md](../mediator.md)), the validators of a request that a `Map*Request` route or `DispatchAsync` sends run twice: once in the `ValidateArguments()` filter, which answers 422, and again in the mediator, which throws `ValidationException`. An MVC action under `AddHeadlessMvcArgumentValidation()` does the same. An async validator that queries a database doubles its I/O. Pick one. Validate in the mediator when requests also come from message consumers or jobs, and leave HTTP validation off. Otherwise leave the mediator behavior unregistered and validate at the endpoint. Both answer the same 422. The framework does not detect the overlap.

### Install

```bash
dotnet add package Headless.Api.MinimalApi
```

### Setup and use

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.AddHeadless().ConfigureHeadlessMinimalApi();
builder.Services.AddHeadlessMinimalApiEntityTagConcurrency();

var app = builder.Build();

app.UseHeadless();
app.MapHeadlessEndpoints();

// This app validates at the endpoint and does not register AddMediatorValidationRequestBehavior(); an app that
// does should drop ValidateArguments() here, or each request's validators run twice.
var orders = app.MapGroup("/orders").WithTags("Orders").ValidateArguments();

// Bind, dispatch, respond: GetOrder binds {id} with [AsParameters]; CreateOrder binds from the body.
orders.MapGetRequest<GetOrder, OrderView>("/{id:guid}").WithEntityTag();
orders.MapPostRequest<CreateOrder, OrderView>("/", order => $"/orders/{order.Id}");
orders.MapDeleteRequest<DeleteOrder>("/{id:guid}");

// A handler that returns the value itself maps the same way, and throws to report a failure.
orders.MapGetRequest<GetOrderLines, IReadOnlyList<OrderLineView>>("/{id:guid}/lines");

// Id binds from the route and Body from the JSON body.
orders.MapPutRequestFromParameters<RenameOrder>("/{id:guid}");

// A write with only a route value reads no body, and finishes even when the client disconnects.
orders.MapPostRequestFromParameters<ArchiveOrder>("/{id:guid}/archive").RunToCompletion();

// Without the mediator, convert the service's Result<T> directly.
orders.MapGet(
    "/{id:guid}/summary",
    async (Guid id, IOrderService service, CancellationToken ct) => (await service.GetSummaryAsync(id, ct)).ToHttpResult()
);

app.MapPut(
    "/orders/{id:guid}/lines",
    async (Guid id, UpdateOrder request, IIfMatchContext ifMatch, IOrderService service, CancellationToken ct) =>
        await service.UpdateAsync(id, request, ifMatch.GetRequiredEntityTag(), ct)
).RequireIfMatch();

// Create the notes only when none exist (If-None-Match: *), or replace them at the version the client read.
// CreateNotesAsync inserts, never upserts, and throws Error.PreconditionFailed() (412) when the notes already exist.
app.MapPut(
    "/orders/{id:guid}/notes",
    async (Guid id, UpdateOrder request, IIfMatchContext ifMatch, IOrderService service, CancellationToken ct) =>
        ifMatch.IsCreateOnly
            ? await service.CreateNotesAsync(id, request, ct)
            : await service.UpdateNotesAsync(id, request, ifMatch.GetRequiredEntityTag(), ct)
).RequireIfMatch(allowCreateOnly: true);

app.Run();

public sealed record GetOrder(Guid Id) : IRequest<Result<OrderView>>;

public sealed record CreateOrder(string Name) : IRequest<Result<OrderView>>;

public sealed record DeleteOrder(Guid Id) : IRequest<Result>;

public sealed record GetOrderLines(Guid Id) : IRequest<IReadOnlyList<OrderLineView>>;

public sealed record RenameOrderBody(string Name);

public sealed record RenameOrder(Guid Id, RenameOrderBody Body) : IRequest<Result>;

public sealed record ArchiveOrder(Guid Id) : IRequest<Result>;
```

**Verify:** `POST /orders` with an invalid body answers 422 with `errors`, `GET /orders/{id}` answers with an `ETag` header, `PUT /orders/{id}` with an empty body answers 400, and `PUT /orders/{id}/lines` without `If-Match` answers 428 with `g:if_match_required`.

### Endpoint groups

Implement `IEndpointGroup` on a class to declare a set of endpoints. The build adds every group of a project to that project's [generated `AppModule`](../core.md#generated-module). Add the module and call `MapEndpoints()`, each once:

```csharp
// Features/Orders/OrderEndpoints.cs, in the project MyApp
public sealed class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var orders = endpoints.MapGroup("/orders").WithTags("Orders");

        orders.MapGetRequest<GetOrder, OrderView>("/{id:guid}");
        orders.MapPostRequest<CreateOrder, OrderView>("/", order => $"/orders/{order.Id}");
    }
}

// Program.cs
builder.Services.AddModule<MyApp.AppModule>();   // using Headless.Hosting;
// ...
app.MapHeadlessEndpoints();
app.MapEndpoints();
```

A new group needs no other edit: the next build adds it to the module, and `MapEndpoints()` maps it.

- **`MapEndpoints()` maps the groups of every added module.** For a second project with groups, add its module (`AddModule<Billing.AppModule>()`). Do not call `MapEndpoints()` again: a second call throws `InvalidOperationException`, and so does a call when no added module has a group.
- **An added module with an unmapped group stops the start.** The exception names the groups and the missing `MapEndpoints()` call. A host with no web server, such as a worker that adds the same module, starts normally.
- **A project whose module you never add is not checked.** Its routes answer 404.
- **Keep `app.MapHeadlessEndpoints()`.** It maps the framework's own endpoints, and `MapEndpoints()` does not replace it.
- **Take services as handler parameters.** A group is never constructed, so it has no constructor injection. `Map` runs once at startup.
- **Map one surface from several groups.** Each group calls `endpoints.MapApiSurface("portal")` itself and gets the surface's prefix, policy, and defaults.
- Modules map in the order you added them, and the groups of one module in the ordinal order of their full type names. Route matching does not depend on that order.
- MVC controllers need no counterpart: `MapControllers()` finds them.

#### Put groups under a prefix or a policy

Map them on a route group first, then let `MapEndpoints()` map the rest:

```csharp
app.MapGroup("/admin").RequireAuthorization("Admins").MapEndpoints<AdminEndpoints>();     // one group
app.MapGroup("/billing").RequireAuthorization().MapEndpoints<Billing.AppModule>();        // the groups of one project
app.MapEndpoints();                                                                       // every other group
```

- **A group maps once per application**, so `MapEndpoints()` never adds a second copy of its routes outside the policy. Groups that inherit one `Map` from the same base type count as one.
- **To leave a group out in production, return from its own `Map`**: `if (!endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>().IsDevelopment()) return;`. A condition around `MapEndpoints<TGroup>()` does not leave it out, because `MapEndpoints()` then maps it with no prefix or policy. The build reports that as HE007 when it sees both calls. It cannot see a condition in another method or an `#if`, so never put one around the call there either.
- **Keep the order.** `MapEndpoints<AdminEndpoints>()` throws `InvalidOperationException` when the group is already mapped, because its policy could no longer apply. `MapEndpoints<Billing.AppModule>()` skips the groups that an earlier call mapped on its own.
- **For one policy on every group**, map them all on the route group: `app.MapGroup("/v1").RequireAuthorization().MapEndpoints()`.
- **Never call `OrderEndpoints.Map(app)` yourself.** The application then does not know that the group is mapped, and `MapEndpoints()` maps it again without your prefix and policy. The build reports it as HE006.
- **A group that maps another group** calls `endpoints.MapEndpoints<InnerEndpoints>()` in its `Map`. Map the outer group by name before `MapEndpoints()`, or the start fails when the inner one happened to map first.
- **In a test host**, `app.MapEndpoints<OrderEndpoints>()` maps one group alone and needs no module.

#### Build errors

| Error | Cause | Fix |
| --- | --- | --- |
| <a id="he001"></a>HE001 | An abstract class or an interface is an `IEndpointGroup`, and nothing in the project derives from it. | Make it a concrete class, or derive a group from it. For a library whose base type only other projects derive from, suppress the rule on that type. |
| <a id="he002"></a>HE002 | A group is generic, or nested in a generic type, and nothing in the project derives from it. | Make it non-generic, or derive a non-generic group from it. For a base type of a library, suppress the rule as for HE001. |
| <a id="he003"></a>HE003 | The group, or a type that contains it, is `private`, `protected`, or `file`-local. | Make each of them `public` or `internal`. |
| <a id="he005"></a>HE005 | The group inherits its `Map` from a type that is itself mapped or that another group already inherits it from, so the group adds no endpoint of its own. Or the group, or a base between them, declares a `Map` that never runs, because the inherited one implements the interface. | Add `IEndpointGroup` to the group's own base list and give it its own `Map`. |
| <a id="he006"></a>HE006 | Code calls the `Map` method of a group directly, or passes it as a delegate. | Call `endpoints.MapEndpoints<TGroup>()`. A group may still call the `Map` of its own abstract or generic base type. |
| <a id="he007"></a>HE007 | `MapEndpoints<TGroup>()` runs on some paths only, by an `if`, a `switch`, a `?:`, or an early `return`, and `MapEndpoints()` in the same method maps the group on the others. The same holds for a module type, and for a group that maps another group under a condition. | Call it on every path, such as in the `if` and in the `else`. To leave a group out, return early in its own `Map`. To leave a module out, put `AddModule` under the same condition, in the same method. If the module is added under that condition elsewhere, suppress the rule at the call. |

A project that sets `GenerateHeadlessAppModule` to `false` gets HE004, HE006, and HE007 only. HE007 then covers the groups of the other projects whose modules it maps.

If your application declares its own `IEndpointGroup`, delete it, make each `Map` method and each private helper it calls `static`, and replace the reflection scan with `AddModule` and `MapEndpoints()`.

**Verify:** the host starts, and a request to one route of each added module answers something other than 404. To compare every route, read the `RouteEndpoint`s of `app.Services.GetRequiredService<EndpointDataSource>()` before and after the change in a test.

### Configuration

#### API surfaces

After `AddHeadlessApiSurface(...)`, `app.MapApiSurface("portal")` returns a `RouteGroupBuilder` with the surface's prefix and named authorization policy. The optional callback and the returned builder take ordinary endpoint conventions, including `ValidateArguments()` and `WithoutStandardProblemResponses()` for the whole surface. The example assumes the app does not register `AddMediatorValidationRequestBehavior()`.

```csharp
var portal = app.MapApiSurface("portal").ValidateArguments();
portal.MapGet("profile", () => "profile");
portal.MapGet("bootstrap", () => "bootstrap").AllowMissingTenant();
portal.MapGet("status", () => "ready").AllowAnonymous();
portal.MapGroup("orders").WithTags("Orders").MapGetRequest<ListOrders, CollectionEnvelope<OrderView>>("/");
```

**Verify:** `GET /api/portal/status` answers 200 anonymously when the surface's `RoutePrefix` is `api/portal`. An unknown surface name throws at `MapApiSurface`.

- Endpoint tenancy choices override surface defaults. Authorization policies add up, and `AllowAnonymous` bypasses them. `RequireTenant` metadata needs the policy and services described under [API surfaces](../api.md#api-surfaces-1) in `Headless.Api`.
- An endpoint with no OpenAPI tag of its own, from the endpoint or a nested group, is tagged with the surface's `OpenApi.Title` (default `"{SurfaceName} API"`).
- Nested groups with conflicting surfaces throw when endpoints are built. API Explorer version groups stay independent.

Representation validation is optional. The default accepts any strong entity tag. To require a specific representation format for every conditional write, configure the validator that MVC and Minimal API share:

```csharp
builder.Services.AddHeadlessMinimalApiEntityTagConcurrency(options =>
    options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)
);
```

### Runtime behavior

- `MapApiSurface` adds the surface's route, authorization, tenancy, and default-tag conventions, and applies `RejectEnumNumbers()` to every surface endpoint.
- `ConfigureHeadlessMinimalApi` configures `JsonOptions` and request binding. It adds no middleware, exception handling, or validation.
- A converted `Result<T>` publishes its success response to OpenAPI with no `.Produces(...)` call. The error responses come from `Headless.OpenApi`, so no endpoint needs `.ProducesProblem(...)` for 404, 409, or 422.
- Single-error results (`ConflictError`, `UnauthenticatedError`, `ForbiddenError`, `PreconditionFailedError`, `RateLimitedError`, `UnavailableError`, and custom mapped errors) write their descriptor's localized message (after `IErrorDescriptionLocalizer`) as the problem `detail`. Returning an error and throwing it produce, for a client that accepts JSON, the same status, body, and `Retry-After` header ([the response of each error kind](errors-and-localization.md#map-your-own-exceptions-and-errors)). MVC `ToActionResult` shares the mapping. Both 503 forms carry `Cache-Control: no-store`. ASP.NET Core's exception middleware marks every other thrown error response `no-store` too; every other returned error gets the caching of any other response: the endpoint's own cache headers, or the no-cache header `UseHeadless()` adds when there are none.
- A `ValidationError` answers with camelCase field paths, as a FluentValidation failure does: `Error.Validation((nameof(request.Name), "..."))` writes `errors.name`.
- For a client whose `Accept` header allows no JSON, a returned error keeps its status on a Minimal API endpoint and answers MVC's bare 406 on an action. A thrown one keeps its status on both, with your `ExceptionHandlerPath` page when you set one.
- An empty body on a `Map{Post,Put,Patch}Request` route, or a JSON `null`, answers a 400 problem before the mediator runs. A body that is not valid JSON gets ASP.NET Core's bare 400, which `UseStatusCodesRewriter()` turns into a problem.
- `ValidateArguments()` runs every validator of every validated argument in turn, each with its own validation context, and returns all failures as one 422. An optional argument the request omitted is skipped.
- The entity-tag filters write an `ETag` for a successful `IHasEntityTag` result, or for a `DataEnvelope<T>`, `ValueEnvelope<T>`, or `OperationsDataEnvelope<T>` whose value implements `IHasEntityTag`. They reject a missing or invalid `If-Match` before the handler runs, with the responses listed under [ETag concurrency](mvc.md#etag-concurrency).
- On an endpoint that carries `RequireIfMatchAttribute` only as metadata, the `If-Match` check runs after the authorization middleware and before the handler's arguments bind, so a request that also has a malformed body answers 428 rather than 400. `.RequireIfMatch()` checks after binding, as endpoint filters do.

## Moving from MVC to Minimal API

A controller action moved to a Minimal API endpoint keeps its route but not all of its behavior. Clients see the difference as renamed generated-client methods, new 400 answers, or a failing form endpoint. For each action you move, check every row and apply the fix in the last column.

| Area | MVC | Minimal API | Fix |
| --- | --- | --- | --- |
| Discovery | `MapControllers()` finds every controller | Only mapped endpoints exist | Implement `IEndpointGroup` on each set of endpoints, and call `services.AddModule<MyApp.AppModule>()` and `app.MapEndpoints()` once each. See [Endpoint groups](#endpoint-groups) |
| Operation id | `{Controller}_{Action}`, or the `[HttpGet(Name = ...)]` route name | Method plus path (`GetOrdersById`), so every generated client method is renamed | `.WithOperationId("Orders_Get")` with the old id. Never `WithName`: see below |
| Missing query value | `[FromQuery]` binds the default, a property initializer included | `[AsParameters]` answers 400 when a non-nullable member is missing, even one a property initializer sets | Make the member nullable (`int? Size`), or give a positional record's constructor parameter a default (`int Take = 20`). [`EndpointAssertions`](../testing.md#request-binding) names every default that is ignored |
| Query collections | `List<T>` and `IReadOnlyCollection<T>` bind repeated values | `List<T>`, `IReadOnlyList<T>`, and `IReadOnlyCollection<T>` fail with `InvalidOperationException` when the app builds its endpoints, so the endpoint never serves. `IEnumerable<T>` starts but binds an empty sequence whatever the query holds | Declare an array (`string[] Tags`). A missing array binds empty, not 400. On POST, PUT, and PATCH mark it `[FromQuery]`, or it binds from the JSON body |
| Route value and JSON body in one request | `[FromRoute]` and `[FromBody]` members | A `Map*Request` write binds the whole request from the body | `MapPutRequestFromParameters<RenameOrder, OrderView>("/{id}")` and its siblings: route and query values by name, and the member of a complex type from the body |
| Blank form value | An empty text input binds `null` | An empty text input binds `""`, and an empty number or date answers 400 | `.TreatBlankFormValuesAsMissing()` on the endpoint or group |
| Missing form value | `[FromForm]` binds the default, a property initializer included | Answers 400 for a missing `required` member and for every missing constructor parameter, even a nullable or defaulted one, once any field of that object is sent. Any other member binds `null` or zero, never its initializer | Declare an optional field as a nullable property without `required`, not as a positional record parameter, and apply its default where the value is read. Nested types, `required` members, lists of records, and `IFormFile` members all bind, so keep the form type's shape. Take the form type as a parameter of the handler: as a member of an `[AsParameters]` type it fails when the app builds its endpoints |
| Form limits | `[RequestFormLimits(...)]` on the action | Per-endpoint limits come from endpoint metadata. A form over them answers the same 413 `payload-too-large` problem on both stacks, as [Map your own exceptions and errors](errors-and-localization.md#map-your-own-exceptions-and-errors) describes | `.WithFormOptions(...)` on the endpoint with the same limits |
| Antiforgery | An `[ApiController]` form action runs without a token | An endpoint that binds `[FromForm]` or `IFormFile` validates antiforgery. Without `app.UseAntiforgery()`, every request to it fails with `InvalidOperationException`. With it, a request without a token answers 400 | Bearer-token APIs chain `.DisableAntiforgery()` on the endpoint or its group, because `UseHeadless()` never adds the middleware. A cookie-authenticated app keeps the check and sends the token |
| Enum values outside the body | Bind by name in any casing | Bind only the name exactly as declared, and answer a generic 400 otherwise | Send names as declared, or set one [enum naming](../serialization.md#enum-naming) that both stacks bind alike. See the `RejectEnumNumbers()` constraint under [Headless.Api.MinimalApi](#headlessapiminimalapi) |
| Argument validation | `AddHeadlessMvcArgumentValidation()` | No validation until the endpoint or group opts in | `.ValidateArguments()` on the route group |
| MVC filters and filter attributes | Run around the action | Never run: endpoints take endpoint filters and conventions. `RequireIfMatchAttribute` is the exception: as endpoint metadata it is enforced once `AddHeadlessMinimalApiEntityTagConcurrency()` is registered | Use the Minimal API convention, such as `.RequireIfMatch()` and `.WithEntityTag()` for [ETag concurrency](mvc.md#etag-concurrency) |
| API surfaces | `[ApiSurface("portal")]` with `AddHeadlessMvcApiSurfaces()` | Endpoints join no surface on their own | `app.MapApiSurface("portal")` |
| `Result<T>` | `ToActionResult(this, problems)` | Not an action result | `ToHttpResult()`, `sender.DispatchAsync(...)`, or a `Map*Request` helper |

- **Check every endpoint once, in a test.** Most rows above fail silently or only when a client leaves a value out. `EndpointAssertions.ShouldBeValid(app.Services)` from `Headless.Testing.AspNetCore` starts from the host's endpoints and names each member that does not bind as declared, and each pair of endpoints that ASP.NET Core cannot tell apart. See [testing.md](../testing.md#endpoint-checks).
- **Keep operation ids with `WithOperationId`, never `WithName`.** `WithName` registers an endpoint name for link generation, and ASP.NET Core requires endpoint names to be unique across the app: a repeated name fails every request with `InvalidOperationException` (`Duplicate endpoint name`). The same id therefore cannot appear in two surface documents through `WithName`. `WithOperationId(...)` registers nothing, wins over an endpoint name, and may repeat across documents, but not inside one: a repeat in one document fails that document. See [openapi.md § Operation ids](../openapi.md#operation-ids).
- **Output caching ignores `Vary` on both stacks.** `.CacheOutput()` and `[OutputCache]` key only on what the policy names. A response's `Vary: Accept-Language` header does not split the cache, so the first culture's response is served for every `Accept-Language`. Name the header in the policy: `.CacheOutput(policy => policy.SetVaryByHeader("Accept-Language"))`, or `[OutputCache(VaryByHeaderNames = ["Accept-Language"])]`.

```csharp
public sealed record ListOrders(int? Size, string[] Statuses, int Page = 1);

// The id comes from the route and Body from the request.
public sealed record RenameOrder(Guid Id, RenameOrderBody Body) : IRequest<OrderView>;

var orders = app.MapGroup("/orders").ValidateArguments();

orders.MapGet("/", ([AsParameters] ListOrders query) => TypedResults.Ok(query)).WithOperationId("Orders_List");
orders.MapPutRequestFromParameters<RenameOrder, OrderView>("/{id:guid}").WithOperationId("Orders_Rename");
orders.MapPost("/{id:guid}/attachments", (Guid id, IFormFile file) => TypedResults.NoContent())
    .WithFormOptions(multipartBodyLengthLimit: 10 * 1024 * 1024)
    .DisableAntiforgery()
    .WithOperationId("Orders_Attach");
```

**Verify:** diff the OpenAPI document from before the move against the one after it: every `operationId` and every parameter's `required` flag matches. Then call each moved endpoint without its optional query values, and expect the status the action answered.
