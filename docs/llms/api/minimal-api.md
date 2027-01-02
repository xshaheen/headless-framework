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
- `result.ToHttpResult()` on a `Result<T>` or a `Result`, and `result.ToCreatedHttpResult(value => location)` on a `Result<T>`: on success, 200 with the value, 204 for a `Result`, or 201 with the value and a `Location` field. On failure, the error's problem-details response. They return `Results<Ok<T>, ApiErrorHttpResult>`, `Results<NoContent, ApiErrorHttpResult>`, and `Results<Created<T>, ApiErrorHttpResult>`, which publish only the success type to OpenAPI. `Headless.OpenApi` documents the error responses on every operation. See [openapi.md](../openapi.md#headlessopenapi).
  - The problem body is built when the result executes, from the request's `IProblemDetailsCreator`, so the endpoint never injects the creator.
  - `error.ToHttpResult()` answers an error you hold, with no result around it. It returns `ApiErrorHttpResult`, which also fits your own union: `Results<Ok<OrderView>, NotFound, ApiErrorHttpResult>`.
  - **Convert after the unit of work, not inside its block.** `Results<...>` hides its error, so a `RunAsync` block that returns `result.ToHttpResult()` commits a failure. The build warns about it ([`HF3003`](../diagnostics.md#hf3003)). Return the `Result` from the block. `ApiErrorHttpResult` alone implements `IResultOutcome`, so a block that returns one rolls back.
  - A test that calls a handler directly reads the response from the union's `Result`: `result.Result.Should().BeOfType<Ok<OrderView>>()`.
  - A custom error's `Params` reach the body as `error.params`, never as top-level extensions. A property your type adds stays on the server.
  - Before it executes, `ApiErrorHttpResult` reports `IStatusCodeHttpResult.StatusCode` for the framework's errors only. An application error reports `null`, because only the request's mappings know its status.
- `result.ToAcceptedHttpResult()`, `ToAcceptedHttpResult(value => location)`, and, for a `Result`, `ToAcceptedHttpResult(location)`: 202 Accepted for work that continues after the response, such as an enqueued job. It writes the value, or no body for a `Result`. The `location` overloads add a `Location` field. They return `Results<Accepted<T>, ApiErrorHttpResult>`, or `Results<Accepted, ApiErrorHttpResult>` for a `Result`, which publishes only the 202 response to OpenAPI. On failure they answer the error's problem with no `Location`, and the location callback never runs.
- `MapGet<TRequest>`, `MapDelete<TRequest>`, `MapPost<TRequest>`, `MapPut<TRequest>`, and `MapPatch<TRequest>`: map a route whose whole handler is bind, dispatch, respond, for an `IRequest` of [`Headless.Mediator`](../mediator.md). The success response follows the handler: 200 with the value of a `Result<T>`, or 204 for a `Result`.
- `.Created((T value) => location)`, `.Accepted()`, and `.Accepted((T value) => location)` on an endpoint mapped for a request, on any verb: answer 201 or 202 instead. Use 202 for a handler that only starts the work, such as enqueuing a job. The body is the value of a `Result<T>`, or nothing for a `Result`, and the location adds a `Location` field. A failure answers its problem with no `Location`. The OpenAPI document publishes the status you choose.
- `.WithDataEnvelope()` on a route group, `MapApiSurface(...)`, or an endpoint mapped for a request: answers the value of a mapped request as `{ "data": ... }`, a `DataEnvelope<T>`, with any success status. The handler keeps returning `Result<T>`, and `.Created((T value) => location)` still reads the value. The [design constraints](#design-constraints) say what it leaves as it is.
- `IEndpointGroup` and `app.MapEndpoints()`: one class declares a set of endpoints, and one call maps every such class of the added modules. See [Endpoint groups](#endpoint-groups).
- `MapGetLocaleValues<TEnum>(pattern)`: maps a GET route that reads `IEnumLocaleAccessor`, returns 200 OK with `CollectionEnvelope<EnumLocale<TEnum>>` (`{ "items": [...] }`), and applies `VaryByAcceptLanguage()` so shared caches vary by `Accept-Language`.
- `.ValidateArguments()` on a route group or endpoint: validates each handler argument that has a registered `IValidator<T>`. `.Validate<T>()` on one endpoint: validates one argument type with `MinimalApiValidatorFilter<T>`. Both answer 422. `.Validate<T>()` also answers 400 when the request leaves out an optional argument of that type, and throws `InvalidOperationException` when the handler takes no such argument. `Headless.OpenApi` documents the 400 on every operation that binds a value and the 422 on every operation.
- `.RejectEnumNumbers()` on a route group or endpoint: answers 400 `g:invalid_parameter_value` naming the value when an enum arrives as a number in a route, query, header, or form value. `MapApiSurface(...)` applies it to every surface endpoint.
- `.WithoutStandardProblemResponses()` and `.WithStandardProblemResponses()` on a route group, endpoint, or `MapApiSurface(...)`: leave the 404, 409, and 422 problem responses out of the OpenAPI document, or put them back. The innermost setting wins.
- `app.MapApiSurface(name)`: maps a surface's route group with its prefix, authorization, tenancy, and OpenAPI tag defaults.
- `.RequirePermission(permission)` on a route group or endpoint: refuses a caller who lacks the `Permission` with 403, and an anonymous one with 401. It needs `AddHeadlessPermissions(...)`. See [permissions.md](../permissions.md).
- `.ExemptFromPermissions("<reason>")` on a route group or endpoint: records that any signed-in user may call it, for the test that every endpoint declares a permission. It changes nothing at run time. See [permissions.md](../permissions.md#asserting-every-endpoint-declares-a-permission).
- `.RequireFeatures(features)` on a route group or endpoint: refuses every caller while the features are off. `.DisableFeatureCheck()` keeps an endpoint of a gated group reachable. It needs `AddHeadlessFeatures(...)`. See [features.md](../features.md#gating-http-endpoints).
- `.RunToCompletion()` on a route group or endpoint: lets the handler finish after the client disconnects. Its `CancellationToken` and `HttpContext.RequestAborted` are never cancelled once the arguments are bound.
- `.TreatBlankFormValuesAsMissing()` on a route group or endpoint: treats a form field sent empty or as white space as not sent, so an optional member binds `null` and a required one answers 400.
- `.WithEntityTag()` on a route group or endpoint, and `.RequireIfMatch()`: entity-tag concurrency filters. An endpoint that carries `RequireIfMatchAttribute` as metadata instead, through `.WithMetadata(new RequireIfMatchAttribute())`, its route group, or the attribute on the handler method, gets the same `If-Match` check once `AddHeadlessMinimalApiEntityTagConcurrency()` is registered. Combining both on one endpoint checks the request once.
- `group.WhereMetadata<T>()`, `WhereMetadata<T>(predicate)`, `WithoutMetadata<T>()`, and `WhereEndpoint(predicate)`, from `Headless.Api`: return a builder whose conventions reach only the matching endpoints of the group, such as `group.WhereMetadata<PaidFeatureAttribute>().RequireRateLimiting("paid")`. `T` is matched against the attributes on the handler method and the metadata of outer groups. Metadata that an inner group or the endpoint adds with `.WithMetadata(...)` comes later and is not matched. The same members work on `MapControllers()`, where they see action and controller attributes.
- The extensions and result types are in the `Headless.Api` namespace. Import `Headless.Api` and `Headless.Primitives` (for `Result<T>` and `Result`). Do not write a local bridge.

### Design constraints

- **A mapped request needs a registered handler.** The endpoint methods read the response type from it when the route is mapped. They throw `InvalidOperationException` when no handler is registered, or when the request has handlers for two response types. A test that substitutes `ISender` registers a handler too.
- **`Created` and `Accepted` fail where you call them.** They throw `InvalidOperationException` when the handler does not return the type the location is built from, or when the endpoint was not mapped for a request. In a handler you write, return `result.ToCreatedHttpResult(...)` or `result.ToAcceptedHttpResult()` instead.
- **A handler of your own sends the request and converts the result.** Write `(await sender.Send(request, ct)).ToHttpResult()`. Declare the body parameter non-nullable, so ASP.NET Core refuses an empty body with 400 before your handler runs.
- **A thrown `Error` and a returned one answer the same.** A handler returns its failures, and code it calls may throw. The Headless exception handler writes the problem response of a thrown one.
- **A `Result` has no 201 conversion.** A created resource has at least an id, so return `Result<T>` and use `ToCreatedHttpResult`.
- **Never return a raw `Result<T>` or `Result` from a handler.** ASP.NET Core cannot turn it into a response. Return `result.ToHttpResult()`, `ToCreatedHttpResult(...)`, or `ToAcceptedHttpResult()`. The build warns about a raw result in every project that reaches `Headless.Checks`, also through another package. [HE004](../diagnostics.md#he004) lists the handlers the rule cannot see and what each of those routes answers.
- **The response body is the value the handler returns, unless the group asks for an envelope.** A `Result<DataEnvelope<T>>`, `Result<CollectionEnvelope<T>>`, or `Result<MessageEnvelope>` answers that envelope as it is, and the OpenAPI document describes it. To put every value in `data`, call `.WithDataEnvelope()` on the route group instead of wrapping in each handler:
  - Every mapped request of the group and its inner groups is covered, whether you map it before or after the call. No inner group can leave it, so map a route that must answer the bare value outside the group.
  - An envelope or a page stays as it is: `DataEnvelope<T>`, `ValueEnvelope<T>`, `OperationsDataEnvelope<T>`, `CollectionEnvelope<T>`, `OperationsCollectionEnvelope<T>`, `IndexPage<T>`, `ContinuationPage<T>`, `IdEnvelope`, `MessageEnvelope`, and `IdMessageEnvelope`. A page type of your own is a value, so it goes in `data`. A bare list goes in `data` too.
  - A `Result` without a value still answers 204 or 202 with no body, and an error still answers its problem.
  - An endpoint with a handler you write is not changed. Return `result.Map(value => new DataEnvelope<T>(value)).ToHttpResult()` there.
  - With a source-generated `JsonSerializerContext`, add `[JsonSerializable(typeof(DataEnvelope<T>))]` for each value type.
- **The endpoint methods take the `IRequest` of `Headless.Mediator` only.** A message type of another mediator library does not compile with them.
- **The endpoint methods choose where a request binds from.** Write the request as one flat record.
  - GET and DELETE bind every member from the route and the query string, as `[AsParameters]` does.
  - POST, PUT, and PATCH bind the request from the JSON body, except that a member the route names comes from the route. `RenameOrder(Guid Id, string Name)` on `PUT /orders/{id}` takes `Id` from the route and reads `{ "name": "..." }`. A parameter in the prefix of a route group counts too.
  - The route wins. An `id` the client also sends in the body is ignored, so a caller cannot change one order through the address of another.
  - A route value is read as JSON reads the member's type. A value the member cannot hold answers 400, and an enum takes the names a JSON body takes. An optional route value (`{id?}`) that the URL leaves out binds a nullable member as `null`, never as the value the body sends.
  - A request whose members are all in the route reads no body, so it suits `POST /orders/{id}/archive`. Any other write needs a JSON body: a missing, empty, or `null` one answers 400, and another content type answers 415.
  - Every member that the route does not name comes from the client. Never put the caller's user id or tenant id in the request of a write, because a client can send any value in the JSON body. Read them in the handler: `ICurrentUser.GetRequiredUserId()` and `ICurrentTenant.GetRequiredId()`.
- **A binding attribute turns the flat rule off for the whole request.** With `[FromQuery]`, `[FromHeader]`, `[FromRoute]`, or `[FromBody]` on any member of a write, ASP.NET Core binds each member from its own source. Use it to keep the JSON of a request that holds its body in one member: in `RenameOrder(Guid Id, [FromBody] RenameOrderBody Body)`, `Body` is the whole JSON body. Without the attribute, the client has to send `{ "body": { ... } }`.
- **A write that would lose a value fails when the app builds its endpoints.** `InvalidOperationException` names the member in each case:
  - The JSON contract leaves out a member that the route names, because of `[JsonIgnore]`, or a custom `JsonConverter` reads the whole request.
  - A text or number member of a write with a binding attribute is neither in the route nor marked. Move it into the `[FromBody]` member, or mark it `[FromQuery]`. Mark an array the same way, because on a write ASP.NET Core reads an unmarked array from the body. Two complex members fail too.
- **`RunToCompletion()` stops at the handler.** Reading the request body still stops when the client disconnects, and the handler does not run then. A request timeout has no effect once the handler runs, so give a call that can hang its own timeout. Take the `CancellationToken` as a handler parameter: one held inside an `[AsParameters]` type throws `InvalidOperationException` when the app builds its endpoints. `MapControllers().RunToCompletion()` covers every MVC action. For one action, pass `CancellationToken.None` to the calls that must finish.
- **`TreatBlankFormValuesAsMissing()` cannot tell a cleared field from an absent one.** Leave it off where a client clears a value by sending it empty. An item of a collection whose fields are all blank stays as it was sent, because ASP.NET Core reads a collection up to its first missing index, so a blank `Ids[0]` of a `List<int>` still answers 400. A blank constructor parameter of a form type answers 400 even when it is nullable or has a default, as long as another field of its object is sent, because ASP.NET Core requires every one of an object it creates: declare the optional fields of a positional record as properties (`record Profile(string Name) { public string? Nickname { get; init; } }`). An object whose fields are all blank is usually `null`. ASP.NET Core can still create one that holds a collection, directly or in a nested object, for example from a blank item (`Filter.Tags[0]=`) or for an `IFormFileCollection`, which it binds without any file. Such an object answers 400 when a member it requires is blank, and a nullable property marked `required` is one. So in an optional object that holds a collection, declare every other member as a nullable property and mark none of them as required. Without the convention, a form in which no field matches a form parameter passes `null` to the handler, even when the parameter is non-nullable. With it, that request answers 400. An endpoint that reads `HttpRequest.Form` or the body itself is left alone.
- **A failed result's `Value` is `null`.** The problem body exists only once the result executes against a request. To assert a failure's body in a test, execute the result against an `HttpContext`.
- **`ValidateArguments()` decides once per endpoint, when endpoints are built.** It keeps the request-bound handler parameters whose type has an `IValidator<T>` registration, skipping DI-injected services (`[FromServices]`, `[FromKeyedServices]`, or inferred services) and special ASP.NET Core parameter types. An endpoint with none gets no filter. A validator registered after the endpoints are built is not seen. Do not also apply `.Validate<T>()` for the same argument, or its validators run twice.
- **An enum naming binds parameters by the host's spelling.** With [`AddHeadlessEnumNaming(...)`](../serialization.md#enum-naming), a plain enum parameter from the route, query, headers, or form binds the text a JSON body accepts, and an unknown name or a number answers 400 `g:invalid_parameter_value`, with no call on the endpoint. The handler sees the member name, not the client's text, in `HttpContext.Request.Query`, route values, headers, and form for that parameter.
- **Without an enum naming, `RejectEnumNumbers()` refuses only enum numbers.** Outside the body, ASP.NET Core binds an enum member name exactly as declared, answers its own generic 400 for anything else (other casing, an unknown name, a `[JsonStringEnumMemberName]` alias), and also binds a number. The convention refuses a value whose text, or any comma-separated part of a `[Flags]` value, starts with a digit or a sign. It checks route, query, and header values, a simple `[FromForm]` enum, the direct enum members of a `[FromForm]` type, and the members of an `[AsParameters]` type. An enum nested deeper in a form type is left to ASP.NET Core, which binds a number there. An endpoint with no enum parameter runs unchanged, and applying it twice has no further effect. Other bad simple values (`?page=abc`) and empty values get ASP.NET Core's generic bad-request. The Headless web preset writes enums by member name, so a value a client copies from a response or the OpenAPI document binds as it is. Do not alias an enum you bind from a route, query, header, or form value. Rename the member instead, because an alias binds only from the body.
- **A mediator request is validated by the send, not by the endpoint.** Its registered validators run once, in the mediator, and a refused request answers 422 (see [mediator.md](../mediator.md#what-one-send-does)). `ValidateArguments()` and `Validate<T>()` skip every argument that is a mediator request, so adding them to a group changes nothing for a route that maps a request. They validate the other arguments. An endpoint that takes a mediator request and never sends it validates nothing: send it, or declare the argument as a plain type.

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

// The mediator validates every request these routes send. ValidateArguments() validates the other arguments, such as
// the UpdateOrder body below.
var orders = app.MapGroup("/orders").WithTags("Orders").ValidateArguments();

// Bind, dispatch, respond: GetOrder binds {id} from the route, and CreateOrder is the JSON body.
orders.MapGet<GetOrder>("/{id:guid}").WithEntityTag();
orders.MapPost<CreateOrder>("/").Created((OrderView order) => $"/orders/{order.Id}");
orders.MapDelete<DeleteOrder>("/{id:guid}");

// Id comes from the route and Name from the JSON body.
orders.MapPut<RenameOrder>("/{id:guid}");

// A write with only a route value reads no body, and finishes even when the client disconnects.
orders.MapPost<ArchiveOrder>("/{id:guid}/archive").RunToCompletion();

// The handler only enqueues the job, so it answers 202 with the address where the caller follows it.
orders.MapPost<StartOrderExport>("/exports").Accepted((OrderExport export) => $"/orders/exports/{export.Id}");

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

public sealed record DeleteOrder(Guid Id) : IRequest;

public sealed record RenameOrder(Guid Id, string Name) : IRequest;

public sealed record ArchiveOrder(Guid Id) : IRequest;

public sealed record StartOrderExport(DateOnly From, DateOnly To) : IRequest<Result<OrderExport>>;

public sealed record OrderExport(Guid Id);
```

**Verify:** `POST /orders` with an invalid body answers 422 with `errors`, `GET /orders/{id}` answers with an `ETag` header, `PUT /orders/{id}` with an empty body answers 400, and `PUT /orders/{id}/lines` without `If-Match` answers 428 with `g:if_match_required`.

### Endpoint groups

Implement `IEndpointGroup` on a class to declare a set of endpoints. The build adds every group of a project to the [module that project declares](../core.md#generated-module). Declare it once (`public sealed partial class AppModule : IModule;`), then add it and call `MapEndpoints()`, each once:

```csharp
// Features/Orders/OrderEndpoints.cs, in the project MyApp
public sealed class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var orders = endpoints.MapGroup("/orders").WithTags("Orders");

        orders.MapGet<GetOrder>("/{id:guid}");
        orders.MapPost<CreateOrder>("/").Created((OrderView order) => $"/orders/{order.Id}");
    }
}

// AppModule.cs, in namespace MyApp: public sealed partial class AppModule : IModule;
// Program.cs
builder.Services.AddModule<MyApp.AppModule>();   // using Headless.Hosting;
// ...
app.MapHeadlessEndpoints();
app.MapEndpoints();
```

A new group needs no other edit: the next build adds it to the module, and `MapEndpoints()` maps it.

- **`MapEndpoints()` maps the groups of every added module.** For a second project with groups, add its module (`AddModule<Billing.BillingModule>()`). Do not call `MapEndpoints()` again: a second call throws `InvalidOperationException`, and so does a call when no added module has a group.
- **An added module with an unmapped group stops the start.** The exception names the groups and the missing `MapEndpoints()` call. A host with no web server, such as a worker that adds the same module, starts normally.
- **A project whose module you never add is not checked.** Its routes answer 404.
- **Keep `app.MapHeadlessEndpoints()`.** It maps the framework's own endpoints, and `MapEndpoints()` does not replace it.
- **Take services as handler parameters.** A group is never constructed, so it has no constructor injection. `Map` runs once at startup.
- **Map one surface from several groups.** Each group calls `endpoints.MapApiSurface("portal")` itself and gets the surface's prefix, policy, and defaults.
- Modules map in the order you added them, and the groups of one module in the ordinal order of their full type names. Route matching does not depend on that order.
- MVC controllers need no counterpart: `MapControllers()` finds them.

#### Put groups under a prefix or a policy

To put every group under one prefix or policy, call `MapEndpoints()` on that route group:

```csharp
app.MapGroup("/v1").RequireAuthorization().MapEndpoints();
```

- **For a prefix or policy on one group**, apply it inside that group's `Map`: `var admin = endpoints.MapGroup("/admin").RequireAuthorization("Admins");`, or `endpoints.MapApiSurface("admin")` for an [API surface](#api-surfaces).
- **To leave a group out in production, return from its own `Map`**: `if (!endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>().IsDevelopment()) return;`.
- **Never call `OrderEndpoints.Map(app)` yourself.** `MapEndpoints()` maps every group of the added modules once, so a direct call maps its routes a second time, outside the route group and policies of `MapEndpoints()`. The build does not report it.

#### Build errors

The build reports a mistake in a group or in how it is mapped. HE001 to HE003 are errors, and HE005 is a warning that leaves the group unmapped. [Headless diagnostics](../diagnostics.md#he001) explains each rule:

- [HE001](../diagnostics.md#he001) and [HE002](../diagnostics.md#he002): an abstract or generic group that nothing derives from.
- [HE003](../diagnostics.md#he003): a group that generated code cannot see.
- [HE005](../diagnostics.md#he005): a group that runs another type's `Map`.

A project that declares no module gets HE004 only.

If your application declares its own `IEndpointGroup`, delete it, make each `Map` method and each private helper it calls `static`, and replace the reflection scan with `AddModule` and `MapEndpoints()`.

**Verify:** the host starts, and a request to one route of each added module answers something other than 404. To compare every route, read the `RouteEndpoint`s of `app.Services.GetRequiredService<EndpointDataSource>()` before and after the change in a test.

### Configuration

#### API surfaces

After `AddHeadlessApiSurface(...)`, `app.MapApiSurface("portal")` returns a `RouteGroupBuilder` with the surface's prefix and named authorization policy. The optional callback and the returned builder take ordinary endpoint conventions, including `ValidateArguments()` and `WithoutStandardProblemResponses()` for the whole surface.

```csharp
var portal = app.MapApiSurface("portal").ValidateArguments();
portal.MapGet("profile", () => "profile");
portal.MapGet("bootstrap", () => "bootstrap").AllowMissingTenant();
portal.MapGet("status", () => "ready").AllowAnonymous();
portal.MapGroup("orders").WithTags("Orders").MapGet<ListOrders>("/");
```

**Verify:** `GET /api/portal/status` answers 200 anonymously when the surface's `RoutePrefix` is `api/portal`. An unknown surface name throws at `MapApiSurface`.

- Endpoint tenancy choices override surface defaults. Authorization policies add up, and `AllowAnonymous` bypasses them. `RequireTenant` metadata needs the policy and services described under [API surfaces](../api.md#api-surfaces-1) in `Headless.Api`.
- An endpoint with no OpenAPI tag of its own, from the endpoint or a nested group, is tagged with the surface's `OpenApi.Title` (default `"{SurfaceName} API"`).
- Nested groups with conflicting surfaces throw when endpoints are built. API Explorer version groups stay independent.

Representation validation is optional. The default accepts any strong entity tag. To require a specific representation format for every conditional write, configure the validator:

```csharp
builder.Services.AddHeadlessMinimalApiEntityTagConcurrency(options =>
    options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)
);
```

### Runtime behavior

- `MapApiSurface` adds the surface's route, authorization, tenancy, and default-tag conventions, and applies `RejectEnumNumbers()` to every surface endpoint.
- `ConfigureHeadlessMinimalApi` configures `JsonOptions` and request binding. It adds no middleware, exception handling, or validation.
- A converted `Result<T>` publishes its success response to OpenAPI with no `.Produces(...)` call. The error responses come from `Headless.OpenApi`, so no endpoint needs `.ProducesProblem(...)` for 404, 409, or 422.
- Single-error results (`InvalidRequestError`, `NotFoundError`, `ConflictError`, `UnauthenticatedError`, `ForbiddenError`, `PreconditionFailedError`, `RateLimitedError`, `UnavailableError`, and your own types derived from them) write their localized message (after `IErrorDescriptionLocalizer`) as the problem `detail`. Returning an error and throwing it produce, for a client that accepts JSON, the same status, body, and `Retry-After` header ([the response of each error kind](errors-and-localization.md#map-your-own-exceptions-and-errors)). Both 503 forms carry `Cache-Control: no-store`. ASP.NET Core's exception middleware marks every other thrown error response `no-store` too; every other returned error gets the caching of any other response: the endpoint's own cache headers, or the no-cache header `UseHeadless()` adds when there are none.
- A `ValidationError` answers with camelCase field paths, as a FluentValidation failure does: `Error.Validation((nameof(request.Name), "..."))` writes `errors.name`.
- For a client whose `Accept` header allows no JSON, a returned error keeps its status. So does a thrown one, with your `ExceptionHandlerPath` page when you set one.
- An empty body on a write that reads one, or a JSON `null`, answers a 400 problem before the mediator runs. A body that is not valid JSON gets ASP.NET Core's bare 400, which `UseStatusCodesRewriter()` turns into a problem.
- `ValidateArguments()` runs every validator of every validated argument in turn, each with its own validation context, and returns all failures as one 422. An optional argument the request omitted is skipped.
- The entity-tag filters write an `ETag` for a successful `IHasEntityTag` result, or for a `DataEnvelope<T>`, `ValueEnvelope<T>`, or `OperationsDataEnvelope<T>` whose value implements `IHasEntityTag`. They reject a missing or invalid `If-Match` before the handler runs, with the responses listed under [ETag concurrency](#etag-concurrency).
- On an endpoint that carries `RequireIfMatchAttribute` only as metadata, the `If-Match` check runs after the authorization middleware and before the handler's arguments bind, so a request that also has a malformed body answers 428 rather than 400. So does `.RequireIfMatch((RenameOrder x) => x.Version)`. `.RequireIfMatch()` checks after binding, as endpoint filters do.

## ETag concurrency

Register `AddHeadlessMinimalApiEntityTagConcurrency()`, then mark each endpoint:

- `.WithEntityTag()` writes an `ETag` for a successful result whose value implements `IHasEntityTag`. A `DataEnvelope<T>`, `ValueEnvelope<T>`, or `OperationsDataEnvelope<T>` sends the `ETag` of the value it wraps, and sends none when that value is not tagged.
- `.RequireIfMatch((RenameOrder x) => x.Version)` makes a route mapped for a mediator request conditional, and gives the member the version the tag names.
- `.RequireIfMatch()` makes any other write conditional. It accepts exactly one strong tag and exposes it through the scoped `IIfMatchContext`. Read it with `ifMatch.GetRequiredEntityTag()`.

A mapped request needs no handler of its own to read the version:

```csharp
orders.MapPut<RenameOrder>("/{id:guid}").RequireIfMatch((RenameOrder x) => x.Version);
orders.MapDelete<DeleteOrder>("/{id:guid}").RequireIfMatch((DeleteOrder x) => x.Version);

public sealed record RenameOrder(Guid Id, string Name, uint Version) : IRequest;   // body: { "name": "..." }
public sealed record DeleteOrder(Guid Id, uint Version) : IRequest;                // no body
```

- **Only the header fills the member.** A `version` the client also sends in the body or the query string is ignored, and the OpenAPI document publishes the `If-Match` header in its place.
- **Declare the member as `uint` or `string`.** A `uint` takes the version `EntityTag.FromUInt32(...)` wrote, such as PostgreSQL's `xmin`, and a tag that does not decode answers 400 `g:if_match_invalid`. A `string` takes the text of the tag. Any other type throws where you map the route. For those, and for a create-only write, write a handler that reads `IIfMatchContext`.
- **The check runs before the request binds**, so a missing tag answers 428 even when the body is malformed.

`RequireIfMatchAttribute` carried as metadata (`.WithMetadata(new RequireIfMatchAttribute())`, a route group's metadata, or `[RequireIfMatch]` on the handler) enforces the same check. So does `[RequireIfMatch]` on a controller or action, or a `MapControllers().WithMetadata(new RequireIfMatchAttribute())` convention. Nothing writes an `ETag` for a controller action: the action sets the header itself.

The setup registers `IProblemDetailsCreator` itself, so an app without `AddHeadlessProblemDetails()` still answers a missing or invalid `If-Match` with the 428 and 400 problems below, in the same body. The rows that come from a thrown exception (`GetRequiredEntityTag()`, `GetRequiredUInt32()`, `PreconditionFailedException`, `VersionMismatchException`, and `DbUpdateConcurrencyException`) need the exception handler: register `AddHeadlessProblemDetails()` and call `UseExceptionHandler()`, or use `AddHeadless()` and `UseHeadless()`.

To let a write create the resource only when none exists, use `.RequireIfMatch(allowCreateOnly: true)`, or `[RequireIfMatch(AllowCreateOnly = true)]`. On a Minimal API endpoint, the last `RequireIfMatch(...)` call decides. On a controller, the most specific requirement decides: an action's attribute over its controller's, and either over a `MapControllers()` convention. A request with `If-None-Match: *` and no `If-Match` then reaches the handler with `IIfMatchContext.IsCreateOnly` set to `true` and no tag.

When `IsCreateOnly` is `true` and the resource already exists, `throw Error.PreconditionFailed()`, or return it, instead of replacing the resource. Both answer 412 `g:precondition_failed`. Create the resource with an insert the store refuses on a duplicate key, never an upsert: two concurrent create-only requests can both pass an existence check, and an upsert lets the second silently replace the first. The losing insert answers 409 `g:unique_violation`. To answer it with 412 as well, catch the duplicate on the resource's own key and `throw Error.PreconditionFailed()`. Do not use `Error.Conflict(...)` here: a 409 tells the client a business rule failed, not that its precondition did.

| Condition | Response |
| --- | --- |
| `If-Match` missing (and no `If-None-Match: *` where the endpoint allows create-only) | 428 `g:if_match_required` |
| `If-Match` invalid | 400 `g:if_match_invalid` |
| Create-only endpoint: `If-None-Match` other than `*`, or sent beside `If-Match` | 400 `g:if_none_match_invalid` |
| `GetRequiredEntityTag()` or `GetRequiredUInt32()` on a request without a tag | 428 `g:if_match_required` |
| `GetRequiredUInt32()` on a tag that does not decode as a `uint` (`IfMatchInvalidException`) | 400 `g:if_match_invalid` |
| Create-only write whose resource already exists (`PreconditionFailedException`) | 412 `g:precondition_failed` |
| `DbUpdateConcurrencyException` on a request that sent an accepted `If-Match` tag (the tag is stale) | 412 `g:precondition_failed` |
| `DbUpdateConcurrencyException` on a request without an accepted `If-Match` tag | 409 `g:concurrency_failure` |
| A deadlock or serialization failure, with or without an accepted `If-Match` tag (the tag may still be current) | 409 `g:concurrency_failure` |
| `VersionMismatchException` on a request that sent an accepted `If-Match` tag (for example a stale `SetVersionedAndCommitAsync` save) | 412 `g:precondition_failed` |
| `VersionMismatchException` on a request without an accepted `If-Match` tag | 409 with the exception's `error` (such as `g:setting_version_mismatch`, `g:feature_version_mismatch`, or `g:permission_version_mismatch`) |

A 412 for `DbUpdateConcurrencyException` or `VersionMismatchException` means only that the request carried an accepted `If-Match` tag and the save lost a concurrency check. When one save writes several rows, a conflict on a row the tag does not guard also answers 412.

To check the tag's representation after it is parsed, pass `AddHeadlessMinimalApiEntityTagConcurrency(options => ...)`. For PostgreSQL `xmin`, set `options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)`. Then read the version in the handler with `ifMatch.GetRequiredUInt32()`; without the validator, the same call still answers a non-numeric tag with 400 `g:if_match_invalid`, only after the handler starts.

To answer 412 for a stale tag even when the request changes nothing, check the decoded version against the loaded row with [`RequireConcurrencyToken`](../orm.md#stale-tokens) before the handler returns early.

`EntityTag` is an HTTP representation value, independent of persistence. Keep database concurrency versions provider-native (`uint` for PostgreSQL `xmin`, `byte[]` for SQL Server `rowversion`) and convert them with `EntityTag.FromUInt32(...)` or `EntityTag.FromBytes(...)` at the response boundary.

## Moving from MVC to Minimal API

A controller action moved to a Minimal API endpoint keeps its route but not all of its behavior. Clients see the difference as renamed generated-client methods, new 400 answers, or a failing form endpoint. For each action you move, check every row and apply the fix in the last column.

| Area | MVC | Minimal API | Fix |
| --- | --- | --- | --- |
| Discovery | `MapControllers()` finds every controller | Only mapped endpoints exist | Implement `IEndpointGroup` on each set of endpoints, and call `services.AddModule<MyApp.AppModule>()` and `app.MapEndpoints()` once each. See [Endpoint groups](#endpoint-groups) |
| Operation id | `{Controller}_{Action}`, or the `[HttpGet(Name = ...)]` route name | The request or handler method name (`GetOrder`), or method plus path for a lambda (`GetOrdersById`), so every generated client method is renamed | `.WithOperationId("Orders_Get")` with the old id. Never `WithName`: see below |
| Missing query value | `[FromQuery]` binds the default, a property initializer included | `[AsParameters]` answers 400 when a non-nullable member is missing, even one a property initializer sets | Make the member nullable (`int? Size`), or give a positional record's constructor parameter a default (`int Take = 20`). [`EndpointAssertions`](../testing.md#request-binding) names every default that is ignored |
| Query collections | `List<T>` and `IReadOnlyCollection<T>` bind repeated values | `List<T>`, `IReadOnlyList<T>`, and `IReadOnlyCollection<T>` fail with `InvalidOperationException` when the app builds its endpoints, so the endpoint never serves. `IEnumerable<T>` starts but binds an empty sequence whatever the query holds | Declare an array (`string[] Tags`). A missing array binds empty, not 400. On POST, PUT, and PATCH mark it `[FromQuery]`, or it binds from the JSON body |
| Route value and JSON body in one request | `[FromRoute]` and `[FromBody]` members | A handler takes them as separate parameters | `MapPut<RenameOrder>("/{id}")`, `MapPost`, or `MapPatch` with one flat request: a member the route names comes from the route, and the others from the JSON body. Keep `[FromBody]` on a member that is the whole body |
| Blank form value | An empty text input binds `null` | An empty text input binds `""`, and an empty number or date answers 400 | `.TreatBlankFormValuesAsMissing()` on the endpoint or group |
| Missing form value | `[FromForm]` binds the default, a property initializer included | Answers 400 for a missing `required` member and for every missing constructor parameter, even a nullable or defaulted one, once any field of that object is sent. Any other member binds `null` or zero, never its initializer | Declare an optional field as a nullable property without `required`, not as a positional record parameter, and apply its default where the value is read. Nested types, `required` members, lists of records, and `IFormFile` members all bind, so keep the form type's shape. Take the form type as a parameter of the handler: as a member of an `[AsParameters]` type it fails when the app builds its endpoints |
| Form limits | `[RequestFormLimits(...)]` on the action. A form over them answers 400 | Per-endpoint limits come from endpoint metadata. A form over them answers a 413 `payload-too-large` problem, as [Map your own exceptions and errors](errors-and-localization.md#map-your-own-exceptions-and-errors) describes | `.WithFormOptions(...)` on the endpoint with the same limits |
| Body size limit | `[RequestSizeLimit]` and `[DisableRequestSizeLimit]` on the action or controller | The same metadata applies on both stacks. See [Request size limits](../api.md#request-size-limits) | The same attributes on the handler, or `.WithMetadata(new RequestSizeLimitAttribute(n))` on the endpoint or group |
| Antiforgery | An `[ApiController]` form action runs without a token | An endpoint that binds `[FromForm]` or `IFormFile` validates antiforgery. Without `app.UseAntiforgery()`, every request to it fails with `InvalidOperationException`. With it, a request without a token answers 400 | Bearer-token APIs chain `.DisableAntiforgery()` on the endpoint or its group, because `UseHeadless()` never adds the middleware. A cookie-authenticated app keeps the check and sends the token |
| Enum values outside the body | Bind by name in any casing, or by number | Bind only the name exactly as declared, and answer a generic 400 otherwise | Send names as declared, or set one [enum naming](../serialization.md#enum-naming) that both stacks bind alike. See the `RejectEnumNumbers()` constraint under [Headless.Api.MinimalApi](#headlessapiminimalapi) |
| Argument validation | An MVC filter runs the validators | No validation until the endpoint or group opts in | `.ValidateArguments()` on the route group |
| MVC filters and filter attributes | Run around the action | Never run: endpoints take endpoint filters and conventions. `RequireIfMatchAttribute` is the exception: as endpoint metadata it is enforced once `AddHeadlessMinimalApiEntityTagConcurrency()` is registered | Use the Minimal API convention, such as `.RequireIfMatch()` and `.WithEntityTag()` for [ETag concurrency](#etag-concurrency) |
| `Result<T>` | The action converts it to an action result | The endpoint converts it to an HTTP result | `ToHttpResult()`, or an endpoint method such as `MapGet<GetOrder>` |

- **Check every endpoint once, in a test.** Most rows above fail silently or only when a client leaves a value out. `EndpointAssertions.ShouldBeValid(app.Services)` from `Headless.Testing.AspNetCore` starts from the host's endpoints and names each member that does not bind as declared, and each pair of endpoints that ASP.NET Core cannot tell apart. See [testing.md](../testing.md#endpoint-checks).
- **Keep operation ids with `WithOperationId`, never `WithName`.** `WithName` registers an endpoint name for link generation, and ASP.NET Core requires endpoint names to be unique across the app: a repeated name fails every request with `InvalidOperationException` (`Duplicate endpoint name`). The same id therefore cannot appear in two surface documents through `WithName`. `WithOperationId(...)` registers nothing, wins over an endpoint name, and may repeat across documents, but not inside one: a repeat in one document fails that document. See [openapi.md § Operation ids](../openapi.md#operation-ids).
- **Output caching ignores `Vary` on both stacks.** `.CacheOutput()` and `[OutputCache]` key only on what the policy names. A response's `Vary: Accept-Language` header does not split the cache, so the first culture's response is served for every `Accept-Language`. Name the header in the policy: `.CacheOutput(policy => policy.SetVaryByHeader("Accept-Language"))`, or `[OutputCache(VaryByHeaderNames = ["Accept-Language"])]`.

```csharp
public sealed record ListOrders(int? Size, string[] Statuses, int Page = 1);

// The id comes from the route and the rest from the JSON body.
public sealed record RenameOrder(Guid Id, string Name) : IRequest<Result<OrderView>>;

var orders = app.MapGroup("/orders").ValidateArguments();

orders.MapGet("/", ([AsParameters] ListOrders query) => TypedResults.Ok(query)).WithOperationId("Orders_List");
orders.MapPut<RenameOrder>("/{id:guid}").WithOperationId("Orders_Rename");
orders.MapPost("/{id:guid}/attachments", (Guid id, IFormFile file) => TypedResults.NoContent())
    .WithFormOptions(multipartBodyLengthLimit: 10 * 1024 * 1024)
    .DisableAntiforgery()
    .WithOperationId("Orders_Attach");
```

**Verify:** diff the OpenAPI document from before the move against the one after it: every `operationId` and every parameter's `required` flag matches. Then call each moved endpoint without its optional query values, and expect the status the action answered.
