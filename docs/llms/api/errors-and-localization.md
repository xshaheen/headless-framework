---
domain: API & Web
packages:
---

# Errors and localization

> Part of [API & Web](../api.md). The problem-details contract clients read, which parts are localized, how to map your own exceptions and errors, and how a response varies by request language.

## Problem details and error codes

`AddHeadlessProblemDetails()`, which `AddHeadless()` calls, registers `IProblemDetailsCreator` and one exception handler for every exception the framework knows (see [the exception table](#map-your-own-exceptions-and-errors)). Every problem body carries the extensions `traceId`, `buildNumber`, `commitNumber`, `instance`, and `timestamp` (`commitNumber` is `null` when the entry assembly's informational version has no `+commit` suffix, `buildNumber` is `null` when it has no file version, and both are `null` when there is no managed entry assembly). Every framework error code uses `prefix:lower_snake_case` (`g:` for general and domain modules such as `g:tenant_required`, `g:cross_tenant_write`, `g:idempotency_key_reused`, `g:setting_version_mismatch`; `auth:` and `user:` for Identity) and appears in one of two places:

- `error`, one object, on every answer that is not a validation problem. A 400, 401, 403, 404, 409, 412, 429, and 503 always carries it, except a 400 that reports field `errors` instead. When the failure names no code of its own, `error` holds the kind's code from `CommonErrorCodes` (`g:invalid_request`, `g:unauthenticated`, `g:forbidden`, `g:not_found`, `g:conflict`, `g:precondition_failed`, `g:rate_limited`, `g:unavailable`) and the text of `detail`. This covers a bare status code and a `Results.Problem(...)` your app writes. A 428 carries `g:if_match_required` when the framework writes it. Other statuses carry `error` only when the failure names one.
- `errors`, a map from a camelCase field path to a list, on a 422 validation problem.

Both hold the same three members, `ProblemDetailsError` in C#: `code`, `message`, and `params`, which is absent when the error has none.

```json
{ "status": 409, "title": "conflict-request", "detail": "Only 3 are left.",
  "error": { "code": "order:out_of_stock", "message": "Only 3 are left.", "params": { "available": 3 } } }

{ "status": 422, "title": "validation-problem", "detail": "One or more validation errors occurred.",
  "errors": { "email": [{ "code": "g:must_be_not_empty", "message": "Email is required." }] } }
```

Branch on the `public const string` values in `CommonErrorCodes` (`Headless.Primitives`), `FluentValidatorErrorCodes` (FluentValidation's built-in validators), and the `Codes` class of each module's generated catalog: `GeneralErrors` (`Headless.Api`), `IdentityErrors` (`Headless.Api.Identity`), `HttpIdempotencyErrors` (`Headless.Idempotency`), `FluentValidatorErrors` (`Headless.FluentValidation`), `TenancyErrors` (`Headless.MultiTenancy`), `DistributedLockErrors` (`Headless.DistributedLocks`), `CaptchaErrors` (`Headless.Captcha`), `FeatureErrors` (`Headless.Features`), `PermissionErrors` (`Headless.Permissions`), `SettingErrors` (`Headless.Settings`), and `PaymobErrors` (`Headless.Payments.Paymob`). Each code has one constant.

### The wire contract for non-.NET clients

A client written in another language, such as a TypeScript web client, reads codes and header names from the OpenAPI document your server serves, such as `GET /openapi/v1.json` (see [Client semantics extensions](../openapi.md#client-semantics-extensions)). Never copy a code or header string into client code by hand: a renamed code then fails only at run time. Generate from the document of the build you deploy, because the document is built from the running code and so is the only copy that cannot drift from it.

- `x-headless-error-codes` (document root): each `code`, the `constants` that declare it (each with its NuGet `package`, `type`, `group`, and `name`), optional `description` from `@<key>.description`, and — for generated resource catalog entries and the framework's own codes — a JSON Schema `params` object describing the declared `Error.Params` keys, scalar types, and nullability under the application's `JsonSerializerOptions` (empty `properties` means none declared in the catalog, `additionalProperties: true` allows extra `.WithParam(...)` values, and `any` parameters are omitted from `required`; omitted for your hand-written `*ErrorCodes` classes and endpoint-only codes whose params are unknown). `type` is the declaring class's full name (`MyApp.Orders.OrderErrors.Codes`). `group` is the name to give the constants in a client: a generated catalog's class and nested groups without the namespace or `Codes` (`OrderErrors`, `OrderErrors.Payment`), or an `*ErrorCodes` class without the namespace (`CommonErrorCodes`). Error definitions are decoupled from HTTP statuses; HTTP status mapping is owned by the `Result<T>` conversions, the exception handler, and per-endpoint `ProducesErrorCode` declarations.
- `x-headless-message-codes` (document root, present when generated message catalogs are registered): each message `code` from `*Messages` catalogs with its `constants` and optional `description`.
- `x-headless-headers` (document root): every `HttpHeaderNames` constant (`If-Match`, `If-None-Match`, `Retry-After`, `WWW-Authenticate`, `Idempotency-Key`, `Idempotent-Replayed`, ...), with its `package` and `constant` name.
- `x-headless-problem-codes` (each operation): the codes that one operation can answer, paired with the HTTP statuses that operation returns them under.

Document tables are read by `HeadlessWireContract` (`Headless.Api`) from zero-reflection assembly-level `[assembly: ResourceCatalogAttribute]` registrations emitted by `Headless.Resources.Generator` and from public static `*ErrorCodes` classes in your application's assemblies. Discovery follows the host's dependency graph so unrelated third-party packages are excluded and the output does not vary with assembly load order. For an external package or unloaded assembly outside that set, add it to `HeadlessOpenApiOptions.ErrorCodeAssemblies` (see [Client semantics extensions](../openapi.md#client-semantics-extensions)). Declare your own endpoint's codes with `ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.AlreadyCancelled)` (`Headless.Api.Abstractions`), and they join that operation's `x-headless-problem-codes` under that status.

**Verify:** `GET /openapi/v1.json` on your running host returns a document whose `x-headless-error-codes` includes `g:idempotency_key_reused` and whose `x-headless-headers` lists `If-Match`.

### What clients branch on, and what is localized

`type`, `status`, `title`, and every error `code` never vary by culture or release. `title` is a kebab-case identifier from `HeadlessProblemDetailsConstants.Titles` (`entity-not-found`, `validation-problem`), not prose. Clients branch on `code`, `title`, and `type`, never on `detail` or an error `message`.

- **Default details are localized per call.** Every `IProblemDetailsCreator` factory, and `Normalize` when it fills a missing `Detail` for 404, 408, 412, 413, 428, 500, or 501, resolves the default text under `CultureInfo.CurrentUICulture` at the moment it runs. When a single-error factory (or `Normalize`) carries an `Error` in `Extensions["error"]` and no explicit `detail` was supplied, `Detail` takes that error's localized `Message` instead of the generic status text. English, formal Arabic (`ar`), and Egyptian Arabic (`ar-EG`) ship with the framework. See [Regional Arabic](../utilities.md#regional-arabic). A culture without a translation, or an app without `UseRequestLocalization()`, gets English.
- **Responses written by `UseHeadless()` follow the request culture.** The exception handler and the status-code rewriter re-apply the culture the request negotiated (`IRequestCultureFeature`), so an Arabic request gets Arabic problem details whether `UseRequestLocalization()` runs before or after `UseHeadless()`. A request that request localization never reached keeps `CurrentUICulture`. Your own `CustomizeProblemDetails` delegates and `IProblemDetailsWriter` implementations do not get this. Read `IRequestCultureFeature` there yourself.
- **Your own `IExceptionHandler` runs in the request culture too.** `AddHeadlessProblemDetails()` registers a handler first in the `IExceptionHandler` list that applies the culture the request negotiated and handles nothing, so every handler after it, yours included, reads that culture whether you register it before or after `AddHeadless()`. Read `CultureInfo.CurrentUICulture` in your handler, as the framework's own handler does. Code outside the exception handler, such as middleware registered ahead of `UseHeadless()`, is back on its own culture once the handlers finish or one of them throws. ASP.NET Core's `aspnetcore.diagnostics.exceptions` metric reports the type of the handler that handled the exception as `aspnetcore.diagnostics.handler.type`. Two limits apply:
  - A handler you insert at the front of the service collection after `AddHeadless()` runs before the culture is applied, so it reads the server culture. Register it with `AddExceptionHandler<T>()` instead.
  - A handler that is not an `async` method and sets `CultureInfo.CurrentCulture` or `CurrentUICulture`, then returns `false`, passes that culture to the handlers after it. An `async` handler's change ends when it returns.
- **A caller-supplied `detail` passes through unchanged.** `creator.Forbidden(detail: "...")` writes exactly that string under every culture, and `Normalize` never replaces a `Detail` that is already set. A decorator that rewrites `Detail` unconditionally overwrites the caller's text.
- **Framework error messages are localized the same way.** `GeneralErrors`, `IdentityErrors`, `TenancyErrors`, and the other generated `*Errors` catalogs return the error in the current UI culture on each call. Call them where the failure happens, and never keep one in a `static` field: it holds the language of its first caller. A call without arguments allocates nothing, because the catalog already keeps one instance per culture.
- **Localize your own codes through `IErrorDescriptionLocalizer`.** `Normalize`, which every factory and the `ToHttpResult` and `ToActionResult` bridges run, passes each `Error` in the `error` and `errors` extensions to the localizer. A returned string becomes the `message` the response carries: `code` and `params` are kept, and the caller's error is never changed. `null` keeps the original. The default `error` of a status goes through it only when the response has no `detail` of its own, so a text you pass as `detail` stays the same in both places. `AddHeadlessProblemDetails()` registers a no-op default with `TryAddSingleton`, so register yours before or after it. The localizer is a singleton called concurrently, so read the culture per call.

```csharp
using Microsoft.Extensions.Localization;

public sealed class AppErrorLocalizer(IStringLocalizer<AppErrors> strings) : IErrorDescriptionLocalizer
{
    public string? Localize(Error error)
    {
        // Key on the stable code; a missing resource keeps the original message.
        var localized = strings[error.Code];
        return localized.ResourceNotFound ? null : localized.Value;
    }
}

builder.Services.AddLocalization();
builder.Services.AddSingleton<IErrorDescriptionLocalizer, AppErrorLocalizer>();
```

**Verify:** send a request with `Accept-Language: ar` to an endpoint that returns one of your codes, and assert that `error.message` is the Arabic text while `error.code` is unchanged.

### Vary on the request language

Every problem response written through `AddHeadlessProblemDetails()` carries `Vary: Accept-Language`, because its `detail` and error messages follow the request culture. That holds whatever the client's `Accept` header: when no problem-details writer accepts the request (`Accept: text/html`, or an app writer that declines), the body that `Results.Problem`, the status-code rewriter, or the exception handler writes instead carries it too. An `IProblemDetailsService` you register after `AddHeadless()` replaces the one that adds it on those fallback bodies. A shared cache or CDN then stores one copy per requested language. The name is appended once, after any names the response already lists.

Your own endpoints do not vary by language unless you mark them. Mark each endpoint whose success body is localized:

```csharp
using Microsoft.AspNetCore.Mvc;

// Minimal API: one endpoint, or every endpoint of a group.
app.MapGet("/products/{id}", GetProduct).VaryByAcceptLanguage();
app.MapGroup("/catalog").VaryByAcceptLanguage();

// Every controller action at once.
app.MapControllers().VaryByAcceptLanguage();

// MVC: one action or one controller (Headless.Api.Mvc).
public sealed class ProductsController(ProductCatalog products) : ControllerBase
{
    [HttpGet("{id}")]
    [VaryByAcceptLanguage]
    public IActionResult GetProduct(int id) => Ok(products.Find(id));
}
```

- The convention adds the name before the handler runs, so `UseResponseCaching()` stores one entry per language. It adds it again just before the response sends its headers, so a handler that assigns `Response.Headers.Vary = "Origin"` still sends `Origin, Accept-Language`. That repair reaches the wire only: a server-side cache already read the assigned value, so append to `Vary` in a handler instead of assigning it.
- MVC's `[ResponseCache]` clears `Vary` on every action it marks, after the convention's first append, so under `UseResponseCaching()` the convention cannot key that action by language. Mark such an action `[VaryByAcceptLanguage]` instead.
- The attribute adds the name when the action's result runs, after action filters, `[ResponseCache]` included, so the response cache stores one entry per language.
- A name already listed is never added twice, whatever its casing and whether it sits in its own header line or a comma-joined one.
- ASP.NET Core output caching ignores the response `Vary` header. To cache a localized endpoint with `CacheOutput(...)`, also call `SetVaryByHeader("Accept-Language")` on its policy.

**Verify:** request the endpoint and a route that returns 422 or 404, and assert that each response's `Vary` header lists `Accept-Language` exactly once. An endpoint you did not mark lists none.

The framework logs problem-details failures by event ID and exception type, never by the localized `detail` or `message`. Log your own failures by `code` for the same reason.

The exception handler covers MVC actions, Minimal API endpoints, and middleware that runs inside `UseExceptionHandler()`. Middleware before it, hosted and background services, and SignalR hubs need their own catch sites.

## Map your own exceptions and errors

An `Error` decides its response once, so a handler that returns `OrderErrors.Closed()` and one that throws it answer the same. [Return, throw, or validate](../extensions.md#return-throw-or-validate) says which to use. The response of each error kind, returned or thrown:

| Error | Thrown as | Response |
| --- | --- | --- |
| `InvalidRequestError` | `InvalidRequestException` | 400 `bad-request` with `error` (`g:invalid_request` by default). For a request that could not be read, such as a malformed header. Report a value that breaks a rule with a `ValidationError` |
| `UnauthenticatedError` | `UnauthenticatedException` | 401 with `error` (`g:unauthenticated` by default). Its message becomes `detail` |
| `ForbiddenError` | `ForbiddenException` | 403 with `error`. Its message becomes `detail`. Only for a permission the caller lacks ([Records the caller may not see](#records-the-caller-may-not-see)) |
| `NotFoundError` | `NotFoundException` | 404 `entity-not-found` with the error's own code and message, which becomes `detail`. Write both to say what is missing and never the key it was looked up by |
| `ConflictError` | `ConflictException` | 409 with `error`. Its message becomes `detail`. A conflict holds one error, so report the first rule that refuses the request |
| `PreconditionFailedError` | `PreconditionFailedException` | 412 `precondition-failed` with `error` (`g:precondition_failed` by default). Use it when a precondition the request sent evaluates to false, such as a create-only write whose resource already exists ([ETag concurrency](mvc.md#etag-concurrency)) |
| `ValidationError` | `ValidationFailedException` | 422 with `errors` under camelCase field paths. A single rule returned without `Error.Validation(field, rule)` answers under the empty field name, and the build reports it as [`HF3007`](../diagnostics.md#hf3007) |
| `RateLimitedError` | `RateLimitedException` | 429 with a `Retry-After` header (whole seconds, rounded up, at least 1), `retryAfter`, and `error` (`g:rate_limited` by default), whose message becomes `detail` |
| `UnavailableError` | `UnavailableException` | 503 with `Cache-Control: no-store`, `error` (`g:unavailable` by default), whose message becomes `detail`, and `Retry-After` with `retryAfter` only when the error sets `RetryAfter`. Use it when a dependency the request needs cannot answer. A thrown one logs event 5016 (Warning) with the exception, so keep its message safe to log |
| `CustomError` | `ErrorException` | The status you map with `MapError<TError>`, else 409, with the error's code, message, and `Params`. A property your type adds never reaches the body |

### Records the caller may not see

Answer a request for a record that belongs to another tenant or another person exactly as you answer a missing one: the same `NotFoundError`, with the same code and message. A 403, or a different 404, tells the caller that the record exists.

Use a `ForbiddenError` only when the caller lacks a permission for the operation itself, whatever record they name.

```csharp
public async Task<Result<Order>> GetOwnOrderAsync(Guid id, CancellationToken ct)
{
    var order = await orders.FindAsync(id, ct); // null when there is none

    // Missing, and somebody else's, are one answer. The log tells them apart, not the client.
    if (order is null || order.CustomerId != currentCustomerId)
    {
        return OrderErrors.NotFound();
    }

    return order;
}
```

**Verify:** request a missing id and the id of another person's record, and assert that both answers have the same status, `error.code`, and `detail`.

The framework throws some of these itself, each under its own type to catch by name:

| Exception | Response |
| --- | --- |
| `MissingTenantContextException` (a `ForbiddenException`) | 403 with `error.code: g:tenant_required` |
| `TenantMismatchException` (a `ForbiddenException`, thrown by `ICurrentTenant.EnterOrVerify`) | 403 with `error.code: g:tenant_mismatch`. Neither tenant id reaches the response |
| `CrossTenantWriteException` (a `ConflictException`) | 409 with `error.code: g:cross_tenant_write` |
| `VersionMismatchException` (a `ConflictException`, thrown by versioned saves in Settings, Features, and Permissions) | 412 with `error.code: g:precondition_failed` when the endpoint's `If-Match` check accepted the request's tag. A tag set on `IIfMatchContext` by hand does not count. Otherwise 409 with the exception's own `error` (for example `g:setting_version_mismatch`, `g:feature_version_mismatch`, or `g:permission_version_mismatch`) |
| `LockAcquisitionTimeoutException` (a `DistributedLockException` that carries an `UnavailableError`) | 503 with `error.code: g:resource_busy` and no `Retry-After`, because the lock wait says nothing about when the holder finishes. The resource name stays in the logs |
| `AttemptLimiterUnavailableException` (an `UnavailableException`) | 503 with no `Retry-After` |
| `TabularException` (an `IHasError`) | The response of the error it carries: 400 for an upload that cannot be read as a table, such as `g:tabular_unsupported_format` ([tabular.md](../tabular.md)) |

`AddHeadlessProblemDetails()` maps these exceptions too:

| Exception | Response |
| --- | --- |
| `IfMatchRequiredException` (thrown by `IIfMatchContext.GetRequiredEntityTag()` and `GetRequiredUInt32()`) | 428 `precondition-required` with `error.code: g:if_match_required` |
| `IfMatchInvalidException` (thrown by `IIfMatchContext.GetRequiredUInt32()` for a tag that does not decode as a `uint`) | 400 `bad-request` with `error.code: g:if_match_invalid`, the response an `IfMatchValidator` rejection writes |
| `FluentValidation.ValidationException` | 422 with field errors |
| EF Core `DbUpdateConcurrencyException` | 412 with `error.code: g:precondition_failed` when the endpoint's `If-Match` check accepted the request's tag. A tag set on `IIfMatchContext` by hand does not count. Otherwise 409 with `error.code: g:concurrency_failure`, including a request that sent `If-Match` to an endpoint that does not require it. One that wraps a deadlock or serialization failure takes the next row |
| A deadlock or serialization failure, as the driver throws it or inside any wrapper: PostgreSQL SQLSTATE `40P01` or `40001`, SQL Server error `1205`, `3960`, or `3961`, SQLite busy or locked | 409 with `error.code: g:concurrency_failure`, never 412, with or without an `If-Match` tag. The database rolled the write back, so the client can send the same request again. A mapping you register for the thrown exception's type wins, unless the table lists that type |
| EF Core `DbUpdateException` whose provider exception is a unique-constraint violation: PostgreSQL SQLSTATE `23505`, SQL Server error `2627` or `2601`, SQLite extended code `2067` or `1555` (`RelationalFaults.IsUniqueViolation` in `Headless.Extensions` tests the same) | 409 with `error.code: g:unique_violation`. To return your own error for a named index instead, save with `SaveChangesOrConflictAsync` ([Unique conflicts](../orm.md#unique-conflicts)). Event 5013 (Warning) logs only the provider exception type and SQLSTATE, never the message, which on SQL Server carries the duplicate value |
| `TimeoutException`, or a database driver's timeout on PostgreSQL or SQL Server (`RelationalFaults.IsClientTimeout`), as thrown or wrapped, such as in a `DbUpdateException` | 503 with no `Retry-After`, logged as event 5004 (Warning). An exception of yours that wraps a driver's timeout keeps the status you mapped it to. PostgreSQL's `statement_timeout` and an exhausted SqlClient connection pool are not recognized and stay a 500. A timeout while serving the request (a cache factory, Redis, a database command) is the server's wait running out. A 408 would invite clients to resend a request whose writes may have committed. Only ASP.NET Core's request-timeout middleware answers 408 |
| `NotImplementedException` | 501 |
| `BadHttpRequestException` (a Minimal API body that cannot be bound, an unsupported content type, or an oversized body) | Its `StatusCode`: 400 `bad-request`, or 413 `payload-too-large`. A 400 that wraps a form over its `FormOptions` limits answers 413 `payload-too-large`. The exception message, which names the failed parameter or the JSON parse position, stays out of the body and is logged at Debug (event 5015), never as an unhandled error |
| `InvalidDataException` with the message ASP.NET Core's form reader writes for a form over its `FormOptions` limits (value count, key or value length, multipart body, headers, or boundary length) | 413 `payload-too-large`, logged like the row above. One your own code throws with another message is passed on, like any exception the table does not list |
| `IOException` with the message `Buffer limit exceeded.`, thrown by the stream that buffers a form over `FormOptions.BufferBodyLengthLimit` when `FormOptions.BufferBody` is `true` | 413 `payload-too-large`, logged like the rows above. Any other `IOException`, such as a dropped connection, one your own code throws with the same message, or the same message from `FileBufferingWriteStream` while writing a response, is passed on, like any exception the table does not list |
| Any other `InvalidDataException` ASP.NET Core's form or multipart reader throws, for a form it cannot parse (multipart without a boundary, a malformed section header), on a request whose content type is a form | 400 `bad-request`, logged like the rows above. Your own code's `InvalidDataException` is passed on, like any exception the table does not list, whatever its message. So is a `MultipartReader` error your code hits reading another service's response while serving a request that is not a form |
| `OperationCanceledException`, or an inner one at any depth, when `HttpContext.RequestAborted` is the source | 499 with no body |

A form over its `FormOptions` limits, `BufferBodyLengthLimit` included when `BufferBody` is `true`, or over Kestrel's `MaxRequestBodySize`, answers the same 413 `payload-too-large` problem on every path: an MVC action that binds it (`ConfigureHeadlessMvc()` reads the form ahead of MVC's own form value providers, which would file the error as a 400), a Minimal API endpoint that binds it (for a buffered form, whose read the endpoint answers with a bare 400 instead of throwing, `UseHeadless` turns that 400 into the 413), and middleware that reads it first with `ReadFormAsync`. A malformed form, such as multipart without a boundary, answers 400 `bad-request` on the same paths, middleware that reads it first included. An MVC action whose filters remove the form value provider factories, to stream a large upload, is not read early. Both stacks follow `RouteHandlerOptions.ThrowOnBadRequest` as `UseHeadless` sets it: when your app turns it back off, or `UseHeadless` runs no exception handler, a form over its limits answers 400 `bad-request` on both. Without `UseHeadless`, both answer ASP.NET Core's own 400.

**Verify:** post a form with one field more than `FormOptions.ValueCountLimit` to an MVC action and to a Minimal API endpoint that bind it, and assert both answer 413 with `title` `payload-too-large`.

Each row also matches a type derived from the exception it names. To give a business failure its own type that your code catches by name, derive it from the exception of its kind: `class OrderAlreadyShippedException(Guid id) : ConflictException(OrderErrors.AlreadyShipped(), $"Order {id} has shipped.")`. The client gets the error's response, and the message goes only to the log. Do not register an `IExceptionHandler` or a `MapException<TException>` mapping for it: the framework handler answers it first, and `MapException` throws for an exception that carries an `Error`.

A client whose `Accept` header allows no JSON gets the same status, `Retry-After`, and `Cache-Control` for every row above, without the problem body. Your `ExceptionHandlerPath` page, when you set one, renders the body with that status. Such a failure is not logged as an unhandled exception.

The handler logs every exception it answers, because ASP.NET Core records nothing for an exception a handler answered. The entry carries the exception with its message and cause, with two exceptions: a unique violation logs only the provider's exception type and SQLSTATE, and a request the client cancelled logs event 5002 (Information) without the exception. A failure with no event of its own uses event 5017: Warning for a 5xx answer, such as a `NotImplementedException` or an exception you mapped to 502, and Debug for a 4xx. To see why requests are refused, set the `Headless.Api.HeadlessApiExceptionHandler` category to `Debug`. A message or cause can carry personal data, such as a value the user typed, so keep that level out of production unless the log may hold it.

An exception you mapped answers with its mapped status. The handler passes every other exception on, and the host default or a later handler renders it.

Map your own exceptions and result errors with `AddHeadlessProblemDetails(problems => ...)`. It is safe to call alongside `AddHeadless()`, and the mappings from every call add up:

```csharp
builder.Services.AddHeadlessProblemDetails(problems =>
{
    // Thrown anywhere in a request: 402 with the error in `error` and its message as `detail`.
    problems.MapException<PaymentDeclinedException>(
        StatusCodes.Status402PaymentRequired,
        e => new ConflictError("billing:declined", e.Reason)
    );

    // A CustomError a handler returns, or GetValueOrThrow() throws: 429 instead of the default 409.
    problems.MapError<QuotaExceededError>(StatusCodes.Status429TooManyRequests);
});
```

**Verify:** an endpoint that throws `PaymentDeclinedException` answers 402 with `error.code` `billing:declined`.

- A mapping covers the registered type and every type derived from it. The most derived registration wins, and registering a type again replaces its mapping.
- The status you map wins over the kind of the error you describe the exception with: the `ConflictError` above gives the body its code and message, and the answer stays 402.
- Without `describe`, a mapped exception writes the standard fields, plus the default `error` when its status has one. Its message never reaches the response. A mapped error always carries its own code, message, and `Params`.
- A mapped failure has the title the framework writes for that status, such as `conflict-request` for 409. A failure you map to 404 is titled `entity-not-found`, so a client can tell it from a route that does not exist (`endpoint-not-found`). A status the framework has no title for, such as 402, keeps ASP.NET Core's (`Payment Required`).
- The framework's statuses never change. Mapping an exception in the table above, or one derived from it, throws `InvalidOperationException`. `MapError<TError>` takes only a type derived from `CustomError`, so mapping a framework error kind does not compile.
- The status must be 400 to 599. `Headless.OpenApi` lists every mapped status on every operation, under the same switch as 404, 409, and 422. See [openapi.md](../openapi.md#headlessopenapi).

## Map a request language to formatting and UI cultures

ASP.NET Core can fall back from `ar-SA` to `ar`, but it cannot infer `ar-EG` from either tag. If all Arabic requests should use Egyptian formatting and Arabic resources, configure `MappedAcceptLanguageHeaderRequestCultureProvider` explicitly. Headless adds no language mappings by default.

```csharp
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Microsoft.AspNetCore.Localization;

var builder = WebApplication.CreateBuilder(args);
builder.AddHeadless();
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    options.SetDefaultCulture("en")
        .AddSupportedCultures("en", "ar-EG")
        .AddSupportedUICultures("en", "ar");
    options.RequestCultureProviders =
    [
        new MappedAcceptLanguageHeaderRequestCultureProvider(
            new Dictionary<string, RequestCulture> { ["ar"] = new("ar-EG", "ar") }),
    ];
});

var app = builder.Build();
app.UseHeadless();
app.UseRequestLocalization();
```

This example uses only the header. To keep query-string or cookie precedence, leave those providers ahead of the mapped provider. It matches the first subtag case-insensitively and passes unmapped tags through unchanged. ASP.NET Core still limits the header to the first three values by default, orders them by quality, and selects supported formatting and UI cultures independently. Include each target in its corresponding supported list.

**Verify:** Send `Accept-Language: ar-SA` and check that `CurrentCulture.Name` is `ar-EG` and `CurrentUICulture.Name` is `ar`. An unhandled exception from an MVC action or Minimal API endpoint returns the Arabic problem `detail` even after localization unwinds.
