---
domain: API & Web
packages: Api.Abstractions, Api, Api.ServiceDefaults, DataProtection.Blobs, Api.FluentValidation, Api.Identity, Api.MinimalApi, Api.Mvc, Api.UserAgent
---

# API & Web

> ASP.NET Core API infrastructure: service registration, middleware, problem details, validation, logging, and endpoint integration for Minimal API and MVC.

## Orientation

Start every new Headless API with `Headless.Api.ServiceDefaults`. It brings in `Headless.Api` and has three entry points:

- `builder.AddHeadless()` registers compression, health checks, problem details, validation, JSON defaults, OpenTelemetry, OpenAPI, service discovery, and HttpClient resilience.
- `app.UseHeadless()` applies the edge of the middleware pipeline in a fixed order.
- `app.MapHeadlessEndpoints()` maps `/health`, `/alive`, the OpenAPI JSON documents, and static assets.

Reference `Headless.Api` alone only when you compose your own pipeline from primitives such as `AddHeadlessProblemDetails()`, `AddHeadlessAntiforgery()`, or `AddHeadlessApiResponseCompression()`.

Choose an endpoint style:

- **Minimal API** (the default for new projects): add `Headless.Api.MinimalApi` and call `ConfigureHeadlessMinimalApi()`. It adds mediator dispatch (`MapPostRequest<TRequest, TResponse>`, `sender.DispatchAsync(request, ct)`), `ApiResult` results with complete OpenAPI metadata, and group-level validation.
- **MVC controllers**: add `Headless.Api.Mvc` and call `ConfigureHeadlessMvc()` for base controllers, exception filters, and URL canonicalization.

Other packages:

- `Headless.Api.Abstractions`: the interfaces alone (`IRequestContext`, `IWebClientInfoProvider`, `IProblemDetailsCreator`), for libraries that must not pull the API stack.
- `Headless.Api.FluentValidation`: file rules (size, content type, magic bytes) for `IFormFile` uploads, plus rules for the request contracts `PhoneNumberRequest`, `GeoCoordinateRequest`, `PageMetadataRequest`, and `IndexPageRequest`.
- `Headless.DataProtection.Blobs`: persists ASP.NET Core Data Protection keys to any `IBlobStorage` provider.
- `Headless.Api.Identity`: ASP.NET Core Identity helpers: token providers, localized `auth:` and `user:` errors, `HeadlessLookupNormalizer`, and the `Basic` and `ApiKey` authentication schemes.
- `Headless.Api.UserAgent`: the DeviceDetector.NET-backed `IUserAgentParser`. Without it, `IWebClientInfoProvider.DeviceInfo` is `null`.
- `Headless.Idempotency.ResponseReplay`: idempotency middleware that replays the captured HTTP response on identical retries. [idempotency.md § Headless.Idempotency.ResponseReplay](idempotency.md#headlessidempotencyresponsereplay) owns its setup.

## Agent Rules

- Install `Headless.Api.ServiceDefaults` for a new API. Do not register compression, security headers, JSON defaults, OpenTelemetry, OpenAPI, or problem details by hand: `AddHeadless()` and `UseHeadless()` do it. The security headers are listed in [Standard middleware order](#standard-middleware-order). Pass toggles through `AddHeadless(configureServices: options => ...)`.
- Call `UseHeadless()` first in the pipeline, then add the app's own middleware after it. To drop an edge step, turn off its switch in `UseHeadless(options => ...)`. Do not turn a step off and re-add it by hand, because that breaks the fixed order. See [Standard middleware order](#standard-middleware-order).
- Configure proxies (`KnownProxies`, `KnownIPNetworks`, `ForwardLimit`, `ForwardedHeaders`) with `builder.Services.Configure<ForwardedHeadersOptions>(...)`. Do not call `app.UseForwardedHeaders()` a second time (except when stripping an internal load balancer hop ahead of `app.UseCloudflareProxy()` with `app.UseHeadless(o => o.UseForwardedHeaders = false)`): each pass consumes one more `X-Forwarded-For` hop.
- Keep `TrustForwardedHeadersFromAnyProxy` off unless only trusted proxy infrastructure can reach the service. With it on, any client can spoof the forwarded host and scheme.
- Antiforgery is off by default. For cookie-authenticated apps, set `options.Antiforgery.Enabled = true` and call `app.UseAntiforgery()` yourself after `UseAuthentication()` and `UseAuthorization()`. Bearer-token APIs leave it off.
- Inject `IRequestContext` for the request's user, tenant, locale, time zone, and correlation ID. Do not read `HttpContext` in service code.
- Branch on a problem's `error.code`, `title`, or `type`, never on `detail` or a description: those are localized. Call a generated `*Errors` catalog method per response, never cache its result in a `static`. See [What clients branch on, and what is localized](#what-clients-branch-on-and-what-is-localized).
- Mark an endpoint whose body follows the request culture with `.VaryByAcceptLanguage()` (Minimal API, route group, or `MapControllers()`) or `[VaryByAcceptLanguage]` (one MVC action or controller). Do not add `Accept-Language` by assigning `Response.Headers.Vary` or with `[ResponseCache(VaryByHeader = ...)]`: both replace the names already listed. Mark an action that carries `[ResponseCache]` with `[VaryByAcceptLanguage]`, not the convention. See [Vary on the request language](#vary-on-the-request-language).
- Write a CORS policy in code with ASP.NET Core's `AddCors`, or bind it from configuration with `services.AddHeadlessCors(configuration.GetSection("Cors"))`. Never combine `SetIsOriginAllowed(_ => true)` with `AllowCredentials()`: that reflects every origin and hands it the user's session. Approve origins known only at request time (tenant custom domains) through an `ICorsOriginSource`. See [CORS](#cors).
- Use `AddHeadlessAllowAnyCors()` in Development only. It never allows credentials and fails startup outside Development unless `AllowAnyOriginOutsideDevelopment` is set for a deliberately public API.
- Do not treat CORS as protection from non-browser callers. Native mobile clients send no `Origin` header, so no policy applies to them.
- For tenant-aware HTTP apps, configure `builder.AddHeadlessTenancy(tenancy => tenancy.Http(http => http.ResolveFromClaims()))` and place `app.UseHeadlessTenancy()` after `UseRouting()` and `UseAuthentication()`, and before `UseAuthorization()`. Put `TenantRequirement` in `DefaultPolicy` or `FallbackPolicy`: the startup check ignores named policies. See [multi-tenancy.md](multi-tenancy/http.md#http-setup).
- For identifier-based (pre-authentication) tenant resolution, place `app.UseHeadlessTenantCatalogResolution()` after `UseRouting()` and before `UseAuthentication()`, with `UseForwardedHeaders()` (behind a proxy), host filtering, and `UseCors()` ahead of it. Register the host source before a header source where hostnames carry perimeter controls. See [multi-tenancy.md](multi-tenancy/catalog.md#tenant-catalog).
- For response replay, register `services.AddHeadlessIdempotency(...)` with a provider and `services.AddHeadlessHttpIdempotency(...)`, then place `app.UseHeadlessHttpIdempotency()` after `UseAuthorization()` and `UseHeadlessTenancy()`, so a request that fails authentication or authorization never admits a key. Keep response compression outside it (`UseHeadless()` already does). Change the key header only globally through `AddHeadlessHttpIdempotency(o => o.HeaderName = ...)`: a per-endpoint `HeaderName` set through `.WithIdempotency()` is ignored.
- `Basic` and `ApiKey` handlers authenticate only credentials sent for their own scheme. A cookie or bearer principal does not satisfy an endpoint that requires `Basic` or `ApiKey`. Query-string API keys work only with `AllowApiKeyInQueryString = true`.
- `AddHeadless()` registers neither `IFieldEncryptor` nor `IBlindIndexer`. An app that encrypts values, including encrypted `Headless.Settings` definitions, calls `AddHeadlessEncryption(...)`. See [Encryption](encryption.md).
- Prefer `Headless.Api.MinimalApi` for new projects. Call `.ValidateArguments()` on a route group. Use `.Validate<T>()` on one endpoint only when the group convention does not fit, and never both for one argument. Return `ApiResult` through `ToHttpResult()`, `sender.DispatchAsync(...)`, or a `Map*Request` helper, not a hand-written bridge.
- Validate a mediator request in one place: either at the endpoint (`ValidateArguments()`, `AddHeadlessMvcArgumentValidation()`) or in the mediator (`AddMediatorValidationRequestBehavior()`), never both. With both, every validator runs twice.
- For MVC, inherit from `ApiControllerBase` and call `ConfigureHeadlessMvc()`. Do not configure `MvcOptions` by hand for what it covers.
- Use the `Headless.Api.FluentValidation` rules (`FileNotEmpty()`, `LessThanOrEqualTo()`, `ContentTypes()`, `HaveSignatures()`, `PhoneNumber()`, `GeoCoordinate()`, `PageMetadata()`, `IndexPage()`) instead of hand-written file or request-contract validation.
- In a distributed or containerized deployment, persist Data Protection keys with `PersistKeysToBlobStorage()` and give the key container a name unique to the app and environment.
- Do not add middleware that pushes the user, account, correlation ID, client IP, or request headers into a log scope. `AddHeadless()` adds them to every entry written during a request. Classify a field by name with `ClassifyProperty` to redact it.

## Core Concepts

### Bootstrap model: ServiceDefaults vs Core

`Headless.Api.ServiceDefaults` composes the `Headless.Api` primitives with Aspire-style host conventions (OpenTelemetry, OpenAPI, service discovery, HttpClient resilience) behind `AddHeadless()`, `UseHeadless()`, and `MapHeadlessEndpoints()`. `Headless.Api` exposes the same primitives one by one (`AddHeadlessProblemDetails()`, `AddHeadlessApiResponseCompression()`, `AddHeadlessAntiforgery()`, `ConfigureHeadlessDefaultApi()`). Use `Headless.Api` directly only when you must compose the pipeline yourself.

`AddHeadless()` calls `SetupApi.ConfigureGlobalSettings()`, which sets the regex timeout and the FluentValidation defaults, including the Headless formal Arabic (`ar`) and Egyptian Arabic (`ar-EG`) wording of FluentValidation's built-in messages. The call is idempotent. Call it yourself only when you need those defaults before `AddHeadless()` runs. It does not change the `JsonWebTokenHandler` statics.

### Request context: `IRequestContext`

`IRequestContext` (in `Headless.Api.Abstractions`) gives one view of the request: user ID and claims, tenant ID, preferred locale, time zone, correlation ID, and request start time. `AddHeadless()` registers it as scoped. Substitute the interface in unit tests instead of building an `HttpContext`.

### Problem details and error codes

`AddHeadlessProblemDetails()`, which `AddHeadless()` calls, registers `IProblemDetailsCreator` and one exception handler for every exception the framework knows (see [the exception table](#map-your-own-exceptions-and-errors)). Every problem body carries the extensions `traceId`, `buildNumber`, `commitNumber`, `instance`, and `timestamp`. Every framework error code uses `prefix:lower_snake_case` (`g:` for general and domain modules such as `g:tenant_required`, `g:cross_tenant_write`, `g:idempotency_key_reused`, `g:setting_version_mismatch`; `auth:` and `user:` for Identity) and appears in `error.code` or `errors[].code`. Branch on the `public const string` values in `ApiResultErrorCodes` (`Headless.Primitives`), `FluentValidatorErrorCodes` (FluentValidation's built-in validators), and the `Codes` class of each module's generated catalog: `GeneralErrors` (`Headless.Api`), `IdentityErrors` (`Headless.Api.Identity`), `HttpIdempotencyErrors` (`Headless.Idempotency`), `FluentValidatorErrors` (`Headless.FluentValidation`), `TenancyErrors` (`Headless.MultiTenancy`), `CaptchaErrors` (`Headless.Captcha`), `FeatureErrors` (`Headless.Features`), `PermissionErrors` (`Headless.Permissions`), `SettingErrors` (`Headless.Settings`), and `PaymobErrors` (`Headless.Payments.Paymob`). Each code has one constant.

#### The wire contract for non-.NET clients

A client written in another language, such as a TypeScript web client, reads codes and header names from the OpenAPI document your server serves, such as `GET /openapi/v1.json` (see [Client semantics extensions](openapi.md#client-semantics-extensions)). Never copy a code or header string into client code by hand: a renamed code then fails only at run time. Generate from the document of the build you deploy, because the document is built from the running code and so is the only copy that cannot drift from it.

- `x-headless-error-codes` (document root): each `code` and the `constants` that declare it, each with its NuGet `package`, `type`, `group`, and `name`. `type` is the declaring class's full name (`MyApp.Orders.OrderErrors.Codes`). `group` is the name to give the constants in a client: a generated catalog's class and nested groups without the namespace or `Codes` (`OrderErrors`, `OrderErrors.Payment`), or an `*ErrorCodes` class without the namespace (`ApiResultErrorCodes`). Error definitions are decoupled from HTTP statuses; HTTP status mapping is owned by `ApiResult`, the exception handler, and per-endpoint `ProducesErrorCode` declarations.
- `x-headless-message-codes` (document root, present when generated message catalogs are registered): each message `code` from `*Messages` catalogs with its `constants`.
- `x-headless-headers` (document root): every `HttpHeaderNames` constant (`If-Match`, `If-None-Match`, `Retry-After`, `WWW-Authenticate`, `Idempotency-Key`, `Idempotent-Replayed`, ...), with its `package` and `constant` name.
- `x-headless-problem-codes` (each operation): the codes that one operation can answer, paired with the HTTP statuses that operation returns them under.

Document tables are read by `HeadlessWireContract` (`Headless.Api`) from zero-reflection assembly-level `[assembly: ResourceCatalogAttribute]` registrations emitted by `Headless.Generator.Resources` and from public static `*ErrorCodes` classes in your application's assemblies. Discovery follows the host's dependency graph so unrelated third-party packages are excluded and the output does not vary with assembly load order. For an external package or unloaded assembly outside that set, add it to `HeadlessOpenApiOptions.ErrorCodeAssemblies` (see [Client semantics extensions](openapi.md#client-semantics-extensions)). Declare your own endpoint's codes with `ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.AlreadyCancelled)` (`Headless.Api.Abstractions`), and they join that operation's `x-headless-problem-codes` under that status.

**Verify:** `GET /openapi/v1.json` on your running host returns a document whose `x-headless-error-codes` includes `g:idempotency_key_reused` and whose `x-headless-headers` lists `If-Match`.

#### What clients branch on, and what is localized

`type`, `status`, `title`, and every error `code` never vary by culture or release. `title` is a kebab-case identifier from `HeadlessProblemDetailsConstants.Titles` (`entity-not-found`, `validation-problem`), not prose. Clients branch on `code`, `title`, and `type`, never on `detail` or an error `description`.

- **Default details are localized per call.** Every `IProblemDetailsCreator` factory, and `Normalize` when it fills a missing `Detail` for 404, 408, 412, 413, 428, 500, or 501, resolves the default text under `CultureInfo.CurrentUICulture` at the moment it runs. When a single-error factory (or `Normalize`) carries an `ErrorDescriptor` in `Extensions["error"]` and no explicit `detail` was supplied, `Detail` takes that descriptor's localized `Description` instead of the generic status text. English, formal Arabic (`ar`), and Egyptian Arabic (`ar-EG`) ship with the framework. See [Regional Arabic](utilities.md#regional-arabic). A culture without a translation, or an app without `UseRequestLocalization()`, gets English.
- **Responses written by `UseHeadless()` follow the request culture.** The exception handler and the status-code rewriter re-apply the culture the request negotiated (`IRequestCultureFeature`), so an Arabic request gets Arabic problem details whether `UseRequestLocalization()` runs before or after `UseHeadless()`. A request that request localization never reached keeps `CurrentUICulture`. Your own `CustomizeProblemDetails` delegates and `IProblemDetailsWriter` implementations do not get this. Read `IRequestCultureFeature` there yourself.
- **Your own `IExceptionHandler` runs in the request culture too.** `AddHeadlessProblemDetails()` registers a handler first in the `IExceptionHandler` list that applies the culture the request negotiated and handles nothing, so every handler after it, yours included, reads that culture whether you register it before or after `AddHeadless()`. Read `CultureInfo.CurrentUICulture` in your handler, as the framework's own handler does. Code outside the exception handler, such as middleware registered ahead of `UseHeadless()`, is back on its own culture once the handlers finish or one of them throws. ASP.NET Core's `aspnetcore.diagnostics.exceptions` metric reports the type of the handler that handled the exception as `aspnetcore.diagnostics.handler.type`. Two limits apply:
  - A handler you insert at the front of the service collection after `AddHeadless()` runs before the culture is applied, so it reads the server culture. Register it with `AddExceptionHandler<T>()` instead.
  - A handler that is not an `async` method and sets `CultureInfo.CurrentCulture` or `CurrentUICulture`, then returns `false`, passes that culture to the handlers after it. An `async` handler's change ends when it returns.
- **A caller-supplied `detail` passes through unchanged.** `creator.Forbidden(detail: "...")` writes exactly that string under every culture, and `Normalize` never replaces a `Detail` that is already set. A decorator that rewrites `Detail` unconditionally overwrites the caller's text.
- **Framework error descriptions are localized the same way.** `GeneralErrors`, `IdentityErrors`, `TenancyErrors`, and the other generated `*Errors` catalogs return the descriptor for the current UI culture on each call. Call them per response: a descriptor cached in a `static` keeps the culture of its first caller.
- **Localize your own codes through `IErrorDescriptionLocalizer`.** `Normalize`, which every factory and the `ToHttpResult` and `ToActionResult` bridges run, passes each `ErrorDescriptor` in the `error` and `errors` extensions to the localizer. A returned string replaces the description on a copy of the descriptor: code, severity, and params are kept, and the caller's instance is never changed. `null` keeps the original. `AddHeadlessProblemDetails()` registers a no-op default with `TryAddSingleton`, so register yours before or after it. The localizer is a singleton called concurrently, so read the culture per call.

```csharp
public sealed class AppErrorLocalizer(IStringLocalizer<AppErrors> strings) : IErrorDescriptionLocalizer
{
    public string? Localize(ErrorDescriptor error)
    {
        // Key on the stable code; a missing resource keeps the original description.
        var localized = strings[error.Code];
        return localized.ResourceNotFound ? null : localized.Value;
    }
}

builder.Services.AddLocalization();
builder.Services.AddSingleton<IErrorDescriptionLocalizer, AppErrorLocalizer>();
```

**Verify:** send a request with `Accept-Language: ar` to an endpoint that returns one of your codes, and assert that `errors[].description` is the Arabic text while `errors[].code` is unchanged.

#### Vary on the request language

Every problem response written through `AddHeadlessProblemDetails()` carries `Vary: Accept-Language`, because its `detail` and descriptions follow the request culture. That holds whatever the client's `Accept` header: when no problem-details writer accepts the request (`Accept: text/html`, or an app writer that declines), the body that `Results.Problem`, the status-code rewriter, or the exception handler writes instead carries it too. An `IProblemDetailsService` you register after `AddHeadless()` replaces the one that adds it on those fallback bodies. A shared cache or CDN then stores one copy per requested language. The name is appended once, after any names the response already lists.

Your own endpoints do not vary by language unless you mark them. Mark each endpoint whose success body is localized:

```csharp
// Minimal API: one endpoint, or every endpoint of a group.
app.MapGet("/products/{id}", GetProduct).VaryByAcceptLanguage();
app.MapGroup("/catalog").VaryByAcceptLanguage();

// Every controller action at once.
app.MapControllers().VaryByAcceptLanguage();

// MVC: one action or one controller (Headless.Api.Mvc).
[HttpGet("{id}")]
[VaryByAcceptLanguage]
public IActionResult GetProduct(int id) => Ok(_products.Find(id));
```

- The convention adds the name before the handler runs, so `UseResponseCaching()` stores one entry per language. It adds it again just before the response sends its headers, so a handler that assigns `Response.Headers.Vary = "Origin"` still sends `Origin, Accept-Language`. That repair reaches the wire only: a server-side cache already read the assigned value, so append to `Vary` in a handler instead of assigning it.
- MVC's `[ResponseCache]` clears `Vary` on every action it marks, after the convention's first append, so under `UseResponseCaching()` the convention cannot key that action by language. Mark such an action `[VaryByAcceptLanguage]` instead.
- The attribute adds the name when the action's result runs, after action filters, `[ResponseCache]` included, so the response cache stores one entry per language.
- A name already listed is never added twice, whatever its casing and whether it sits in its own header line or a comma-joined one.
- ASP.NET Core output caching ignores the response `Vary` header. To cache a localized endpoint with `CacheOutput(...)`, also call `SetVaryByHeader("Accept-Language")` on its policy.

**Verify:** request the endpoint and a route that returns 422 or 404, and assert that each response's `Vary` header lists `Accept-Language` exactly once. An endpoint you did not mark lists none.

The framework logs problem-details failures by event ID and exception type, never by the localized `detail` or `description`. Log your own failures by `code` for the same reason.

The exception handler covers MVC actions, Minimal API endpoints, and middleware that runs inside `UseExceptionHandler()`. Middleware before it, hosted and background services, and SignalR hubs need their own catch sites.

### Standard middleware order

`UseHeadless()` applies the edge of the pipeline in a fixed order. An earlier step runs outside a later one: it sees the request first and the response last. Turn a step off with its switch in `UseHeadless(options => ...)` (`HeadlessApiDefaultsOptions`).

| Step | Middleware | Switch |
| --- | --- | --- |
| 1 | `UseForwardedHeaders()` with the app's `ForwardedHeadersOptions` from DI, then `TrustForwardedHeadersFromAnyProxy` and `ConfigureForwardedHeaders` | `UseForwardedHeaders` |
| 2 | `UseResponseCompression()` | `UseResponseCompression` |
| 3 | `UseStatusCodesRewriter()`, which writes every 400 to 599 response without a body as `application/problem+json` | `UseStatusCodePages` |
| 4 | `UseExceptionHandler()`, which maps framework-known exceptions. Inside it, a bare 400 that a Minimal API endpoint answers for a buffered form over `FormOptions.BufferBodyLengthLimit` is handed to it as a 413 | `UseExceptionHandler` |
| 5 | `UseHttpsRedirection()`, never in Development or Test | `UseHttpsRedirection` |
| 6 | `UseHsts()`, never in Development or Test | `UseHsts` |
| 7 | Adds `Cache-Control: no-cache,no-store,must-revalidate` when the response sets no `Cache-Control` | `SetNoCacheWhenMissingCacheHeaders` |
| 8 | Adds `X-Content-Type-Options: nosniff`, `Referrer-Policy: strict-origin-when-cross-origin`, and `X-Frame-Options: SAMEORIGIN`, each only when the response does not set it, in every environment | `UseSecurityHeaders` |

- The status-codes rewriter runs outside the exception handler, so bare status responses from middleware, including the 408s from ASP.NET Core's request-timeout middleware, become problem details.
- To keep an endpoint's own empty 4xx or 5xx, mark it `[SkipStatusCodePages]`. The host adds no `UseStatusCodePages()`, so `IStatusCodePagesFeature` is `null` and cannot turn the rewrite off for one request. A tenant-resolution rejection is written on a marked endpoint too.
- A request with a content type the endpoint does not accept answers 415 after CORS, authentication, rate limiting, and authorization, so an anonymous request to a protected endpoint answers 401 whatever it sends. Two cases still answer 415 first: endpoints on the same host, route, and method that only their content type tells apart, API versions read from a header or the query string included, and MVC actions, whose `[Consumes]` ASP.NET Core checks while it routes. An enum value outside the body that does not bind and a missing `If-Match` answer before the 415.
- The most specific route answers for its content type. With `POST /items/archive` taking JSON beside `POST /items/{id}`, a form sent to `/items/archive` answers 415, where plain ASP.NET Core runs `/items/{id}` with `archive` as the id. To take both, map both content types on the same route.
- HTTPS redirection and HSTS never run in Development or Test, because those hosts usually serve plain HTTP and `TestServer` cannot follow the redirect.
- The security headers reach every response your app or a later `UseHeadless()` step writes, problem details from the exception handler and the status-codes rewriter included. An HTTPS redirect, outside Development and Test, ends the request before this step and carries none of them. A header your endpoint or middleware sets keeps its value. `UseHeadless()` sends no `Content-Security-Policy`, because any default policy would break a dashboard or API reference page on the same host. Set a policy per endpoint yourself. `X-Frame-Options: SAMEORIGIN` stops other origins from framing your pages. To let one origin frame a page, send `Content-Security-Policy: frame-ancestors <origin>` from that endpoint, which browsers apply instead of `X-Frame-Options`, or turn `UseSecurityHeaders` off.
- Middleware you add after `UseHeadless()` runs inside every step, so the exception handler and the status-code rewriter cover it.
- Add `UseRequestLocalization()` after `UseHeadless()` and before any middleware that writes localized text itself, such as `UseRateLimiter()` and `UseAuthorization()`. When a `RouteDataRequestCultureProvider` reads the culture from route values, add it after `UseRouting()` instead.
- Put middleware that must see every request and response before the edge, such as `UseHttpLogging()`, before `UseHeadless()`. It then sees the proxy's address, not the forwarded client's.
- Requirement gates such as `[RequiresFeature]` and permission policies run in `UseAuthorization()`. A host that calls `UseRouting()` without `UseAuthorization()` skips them silently. ASP.NET Core's own startup check covers only `[Authorize]`.
- `UseHeadless()` and `MapHeadlessEndpoints()` are idempotent.

A typical host continues after the edge in this order:

```csharp
app.UseHeadless();
app.UseRequestLocalization(); // before every middleware that writes localized text
app.UseRouting();
app.UseCors(HeadlessCorsConstants.RestrictedCors);
app.UseResponseCaching(); // after UseCors, which must see the request first
app.UseRequestTimeouts();
app.UseHeadlessTenantCatalogResolution(); // only with catalog tenancy: after routing, before authentication
app.UseAuthentication();
app.UseRateLimiter();
app.UseHeadlessTenancy();
app.UseAuthorization();
app.UseHeadlessHttpIdempotency();
app.MapHeadlessEndpoints();
app.MapControllers();
```

**Verify:** the host starts. With `Headless.Api.ServiceDefaults`, a host that never called `UseHeadless()`, `UseStatusCodesRewriter()`, or `MapHeadlessEndpoints()` fails at start with an `InvalidOperationException` naming each missing call.

### Idempotency as HTTP middleware

Idempotency is HTTP middleware, not a Mediator pipeline behavior, because only the middleware sees the full HTTP response (status, allowlisted headers, body bytes) it must replay byte for byte. See [idempotency.md § Headless.Idempotency.ResponseReplay](idempotency.md#headlessidempotencyresponsereplay) for setup and the admission contract, and [mediator.md](mediator.md) for the request pipeline.

### Moving from MVC to Minimal API

A controller action moved to a Minimal API endpoint keeps its route but not all of its behavior. Clients see the difference as renamed generated-client methods, new 400 answers, or a failing form endpoint. For each action you move, check every row and apply the fix in the last column.

| Area | MVC | Minimal API | Fix |
| --- | --- | --- | --- |
| Operation id | `{Controller}_{Action}`, or the `[HttpGet(Name = ...)]` route name | Method plus path (`GetOrdersById`), so every generated client method is renamed | `.WithOperationId("Orders_Get")` with the old id. Never `WithName`: see below |
| Missing query value | `[FromQuery]` binds the default, a property initializer included | `[AsParameters]` answers 400 when a non-nullable member is missing, even one a property initializer sets | Make the member nullable (`int? Size`), or give a positional record's constructor parameter a default (`int Take = 20`). [`EndpointBindingAssertions`](testing.md#request-binding) names every default that is ignored |
| Query collections | `List<T>` and `IReadOnlyCollection<T>` bind repeated values | `List<T>`, `IReadOnlyList<T>`, and `IReadOnlyCollection<T>` fail with `InvalidOperationException` when the app builds its endpoints, so the endpoint never serves. `IEnumerable<T>` starts but binds an empty sequence whatever the query holds | Declare an array (`string[] Tags`). A missing array binds empty, not 400. On POST, PUT, and PATCH mark it `[FromQuery]`, or it binds from the JSON body |
| Route value and JSON body in one message | `[FromRoute]` and `[FromBody]` members | A `Map*Request` or `Map*Command` write binds the whole message from the body | `MapPutRequestFromParameters<RenameOrder, OrderView>("/{id}")` and its siblings: route and query values by name, and the member of a complex type from the body |
| Blank form value | An empty text input binds `null` | An empty text input binds `""`, and an empty number or date answers 400 | `.TreatBlankFormValuesAsMissing()` on the endpoint or group |
| Missing form value | `[FromForm]` binds the default, a property initializer included | Answers 400 for a missing `required` member and for every missing constructor parameter, even a nullable or defaulted one. Any other member binds `null` or zero, never its initializer | Declare an optional field as a nullable property without `required`, not as a positional record parameter, and apply its default where the value is read. Nested types, `required` members, lists of records, and `IFormFile` members all bind, so keep the form type's shape. Take the form type as a parameter of the handler: as a member of an `[AsParameters]` type it fails when the app builds its endpoints |
| Form limits | `[RequestFormLimits(...)]` on the action | Per-endpoint limits come from endpoint metadata. A form over them answers the same 413 `payload-too-large` problem on both stacks, as [Map your own exceptions and errors](#map-your-own-exceptions-and-errors) describes | `.WithFormOptions(...)` on the endpoint with the same limits |
| Antiforgery | An `[ApiController]` form action runs without a token | An endpoint that binds `[FromForm]` or `IFormFile` validates antiforgery. Without `app.UseAntiforgery()`, every request to it fails with `InvalidOperationException`. With it, a request without a token answers 400 | Bearer-token APIs chain `.DisableAntiforgery()` on the endpoint or its group, because `UseHeadless()` never adds the middleware. A cookie-authenticated app keeps the check and sends the token |
| Enum values outside the body | Bind by name in any casing | Bind only the name exactly as declared, and answer a generic 400 otherwise | Send names as declared, or set one [enum naming](serialization.md#enum-naming) that both stacks bind alike. See the `RejectEnumNumbers()` constraint under [Headless.Api.MinimalApi](#headlessapiminimalapi) |
| Argument validation | `AddHeadlessMvcArgumentValidation()` | No validation until the endpoint or group opts in | `.ValidateArguments()` on the route group |
| MVC filters and filter attributes | Run around the action | Never run: endpoints take endpoint filters and conventions. `RequireIfMatchAttribute` is the exception: as endpoint metadata it is enforced once `AddHeadlessMinimalApiEntityTagConcurrency()` is registered | Use the Minimal API convention, such as `.RequireIfMatch()` and `.WithEntityTag()` for [ETag concurrency](#etag-concurrency) |
| API surfaces | `[ApiSurface("portal")]` with `AddHeadlessMvcApiSurfaces()` | Endpoints join no surface on their own | `app.MapApiSurface("portal")` |
| `ApiResult` | `ToActionResult(this, problems)` | Not an action result | `ToHttpResult()`, `sender.DispatchAsync(...)`, or a `Map*Request` helper |

- **Check every request type once, in a test.** Most rows above fail silently or only when a client leaves a value out. `EndpointBindingAssertions.ShouldBindAsDeclared(app.Services)` from `Headless.Testing.AspNetCore` starts from the host's endpoints and names each member that does not bind as declared. See [testing.md](testing.md#request-binding).
- **Keep operation ids with `WithOperationId`, never `WithName`.** `WithName` registers an endpoint name for link generation, and ASP.NET Core requires endpoint names to be unique across the app: a repeated name fails every request with `InvalidOperationException` (`Duplicate endpoint name`). The same id therefore cannot appear in two surface documents through `WithName`. `WithOperationId(...)` registers nothing, wins over an endpoint name, and may repeat across documents, but not inside one: a repeat in one document fails that document. See [openapi.md § Operation ids](openapi.md#operation-ids).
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

---

## Headless.Api.Abstractions

Interfaces and contracts for request context, client information, problem details, absolute URLs, and API surfaces. Reference it from a library that must not depend on the full API stack.

### API and behavior

- `IRequestContext`: the request's user, tenant, locale, time zone, correlation ID, and start time.
- `IWebClientInfoProvider`: the client's IP address, user agent, and `DeviceInfo`. `AddHeadless()` also registers an `IAuditClientInfoProvider` over it, so audit entries record the request's IP address and user agent when the writer leaves them unset.
- `IUserAgentParser`: parses a raw `User-Agent` header. `Headless.Api.UserAgent` implements it. Without that package, `AddHeadless()` registers a parser that identifies nothing. See [Headless.Api.UserAgent](#headlessapiuseragent).
- `ITimezoneProvider` and `TimezoneOption`: time-zone enumeration and conversion.
- `IEnumLocaleAccessor`: localized enum display names.
- `IErrorDescriptionLocalizer`: `string? Localize(ErrorDescriptor error)`, the hook that localizes your own error codes. See [What clients branch on, and what is localized](#what-clients-branch-on-and-what-is-localized).
- `IProblemDetailsCreator`: builds normalized RFC 9457 `ProblemDetails`. Every single-error factory takes its type-specific arguments first, then an optional `string? detail` that replaces the default `Detail`, then an optional `ErrorDescriptor? error` written to `Extensions["error"]` (whose localized `Description` also becomes `Detail` when `detail` is omitted): `EndpointNotFound`, `EntityNotFound`, `BadRequest`, `Forbidden`, `Unauthorized`, `RequestTimeout`, `PreconditionFailed`, `PreconditionRequired`, `NotImplemented`, `TooManyRequests(retryAfterSeconds, detail, error, limit, windowSeconds)`, and `ServiceUnavailable(retryAfterSeconds, detail, error)`. To attach only a descriptor, name it: `EntityNotFound(error: descriptor)`. `Conflict(errors)` and `UnprocessableEntity(errors)` write a descriptor collection to `Extensions["errors"]` and keep the default `Detail`.
  - Never put an entity name or key in an `EntityNotFound` detail. It belongs in server logs.
  - `TooManyRequests` also accepts optional positive `limit` and `windowSeconds`, written to `Extensions["limit"]` and `Extensions["windowSeconds"]` only when supplied.
  - `ServiceUnavailable` is the 503 for a control that fails closed, such as a limiter whose counter store is unreachable. It writes `Extensions["retryAfter"]` only when you pass `retryAfterSeconds`. Set the matching `Retry-After` header yourself, as with `TooManyRequests`.
- `HeadlessRateLimitMetadata` (`System.Threading.RateLimiting`): typed `MetadataName<int>` (`Limit`) and `MetadataName<TimeSpan>` (`Window`) keys backed by `RateLimitMetadataNames`. Custom `RateLimitLease` implementations can publish them so `UseHeadlessProblemDetails()` includes `limit` and `windowSeconds` in 429 responses.
- `IAbsoluteUrlFactory`: builds absolute URLs from the current request.
- `RequireIfMatchAttribute`: marks a conditional write for the MVC, Minimal API, and OpenAPI concurrency profiles. Set `AllowCreateOnly = true` to also accept `If-None-Match: *` as a create-only write. See [ETag concurrency](#etag-concurrency).
- `IIfMatchContext`: the scoped precondition of the current request. `EntityTag` is the strong `If-Match` tag, and `IsCreateOnly` is `true` for an accepted `If-None-Match: *`. Read a tag the write needs with `GetRequiredEntityTag()`, never `EntityTag!`: it throws `IfMatchRequiredException`, which the exception handler answers with 428 `g:if_match_required`. For a numeric version such as PostgreSQL `xmin`, call `GetRequiredUInt32()` instead of `GetRequiredEntityTag().TryGetUInt32(...)` with your own failure branch: it answers 428 the same way, and throws `IfMatchInvalidException` (400 `g:if_match_invalid`) for a tag that does not decode as a `uint`. The filters fill the context only on an endpoint that carries `RequireIfMatchAttribute`; on any other endpoint `GetRequiredEntityTag()` and `GetRequiredUInt32()` always answer 428.
- `PreconditionFailedException`: throw it when a precondition the request sent evaluates to false, such as `If-None-Match: *` on a create-only write whose resource already exists. The exception handler answers 412 `g:precondition_failed`, and the message stays in the logs.
- `HttpContractMetadata`: endpoint metadata that a middleware or filter you write attaches to describe HTTP behavior the handler's signature does not show. It has `RequestHeaders` (`HttpRequestHeaderDescription(name, required, description)`), `IdempotencyKey` (an `HttpRequestHeaderDescription` for the header that makes a retry safe, rendered as a header parameter and as `x-headless-idempotency`; do not repeat it in `RequestHeaders`), `Responses` (`HttpResponseDescription(statusCode, description)`, with optional `ErrorCodes` that `Headless.OpenApi` lists in `x-headless-problem-codes`), and `ResponseHeaders` (`HttpResponseHeaderDescription(name, statusCode, description)`, or `(name, minStatusCode, maxStatusCode, description)` for a range such as `200` to `299`, with an optional `Required`). It describes and never enforces. An endpoint may carry several. `Headless.OpenApi` renders them as header parameters, problem responses, and response headers.
- Documentation contracts that `Headless.OpenApi` reads:
  - `IEnvironmentRestrictionMetadata.IsAvailableIn(IHostEnvironment)`: endpoint metadata for an endpoint that answers 404 outside some environments. The endpoint is left out of documents generated there.
  - `IHttpCredentialSchemeOptions.Credentials`: implement it on an authentication scheme's options. Each `HttpCredentialDescription.Header(name, description)`, `.Query(...)`, or `.Authorization(scheme, description)` becomes a security scheme.
  - `TenantCatalogResolutionDescription`: registered by `ResolveFromCatalog(...)`, so a build-time document describes the tenant headers and hosts the running app accepts.

### Install

```bash
dotnet add package Headless.Api.Abstractions
```

### Setup and use

Inject `IRequestContext` to read request-scoped information:

```csharp
public sealed class OrderService(IRequestContext context, IOrderRepository repository)
{
    public async Task<Order> CreateOrderAsync(CreateOrderRequest request, CancellationToken ct)
    {
        var userId = context.User.UserId;
        var tenantId = context.Tenant.Id;
        var correlationId = context.CorrelationId;

        return await repository
            .CreateAsync(
                new Order
                {
                    UserId = userId,
                    TenantId = tenantId,
                    CreatedAt = context.StartedAt,
                },
                ct
            )
            .ConfigureAwait(false);
    }
}
```

**Verify:** this package registers nothing. `IRequestContext` resolves only in a host that called `AddHeadless()`. Otherwise, activating `OrderService` throws the container's `InvalidOperationException` for the missing service.

### Configuration

#### API surfaces

`IApiSurfaceMetadata` and `[ApiSurface("portal")]` identify an endpoint's API surface. `ApiSurfaceDescriptor` holds the immutable `RoutePrefix`, `DefaultAuthorizationPolicy`, `DefaultTenancyMode`, and `OpenApi` settings. `HttpContext.GetApiSurface()` (in `Headless.Api`) returns the selected endpoint's descriptor after routing. It does not describe the endpoint's effective authorization policy.

`ApiSurfaceTenancyMode` has the values `Unspecified`, `RequireTenant`, `AllowMissingTenant`, and `SkipTenantResolution`. A mode adds metadata defaults only. `RequireTenant` needs the tenancy authorization handler and a policy containing `TenantRequirement`, and selecting the mode registers neither. Skipping resolution does not permit a missing tenant. Explicit endpoint metadata wins over the mode.

### Runtime behavior

None. This is an abstractions-only package.

---

## Headless.Api

The ASP.NET Core building blocks that `Headless.Api.ServiceDefaults` composes: service registration helpers, middleware, problem details, CORS, tenancy, and API surfaces. ASP.NET Core Identity helpers and user-agent parsing ship in `Headless.Api.Identity` and `Headless.Api.UserAgent`. For sign-in challenges, rotating sessions, JWT/JWKS issuance, OAuth/OIDC resource-server and BFF recipes, impersonation, and step-up gates, see [Authentication](authentication.md#where-headless-fits-with-oauth-20-and-oidc).

### Map a request language to formatting and UI cultures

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

### API and behavior

- `AddHeadlessProblemDetails()`: registers `IProblemDetailsCreator`, a no-op `IErrorDescriptionLocalizer` (`TryAddSingleton`), the framework exception handler, and the `CustomizeProblemDetails` hook that normalizes every response. Every problem response it writes adds `Accept-Language` to its `Vary` header. When `UseHeadless` adds the exception handler middleware, it also turns on `RouteHandlerOptions.ThrowOnBadRequest` in every environment, so a Minimal API binding failure reaches the exception handler with its cause instead of ending as a bare 400. To keep ASP.NET Core's bare status codes, set `app.Services.GetRequiredService<IOptions<RouteHandlerOptions>>().Value.ThrowOnBadRequest = false` after `UseHeadless` and before you map endpoints. `UseHeadless` overwrites a `services.Configure<RouteHandlerOptions>` value. An app that builds its own pipeline without `UseHeadless`, or turns off its exception handler step with `UseHeadless(options => options.UseExceptionHandler = false)`, keeps ASP.NET Core's default, because a thrown binding failure needs the exception handler middleware. ASP.NET Core reads the option at the first `Map*` call, so call `UseHeadless` before you map endpoints. `AddHeadlessProblemDetails(problems => ...)` adds the application's own mappings (`MapException<TException>(status, describe)`, `MapError<TError>(status)`, read-only `MappedStatusCodes`). See [Map your own exceptions and errors](#map-your-own-exceptions-and-errors).
- `GeneralErrors` (`Headless.Api`): localized descriptors for general cross-cutting failures (`ConcurrencyFailure()`, `UniqueViolation()`, `ResourceBusy()`, `Unauthorized()`, `PreconditionFailed()`, `RateLimitExceeded()`, `IfMatchRequired()`, `IfMatchInvalid()`, `IfNoneMatchInvalid()`, `UnknownError()`, `InvalidRequestType()`, and `InvalidParameterValue(parameter)`). Their codes are on `GeneralErrors.Codes`, except `Unauthorized`, `PreconditionFailed`, and `RateLimitExceeded`, whose codes are on `ApiResultErrorCodes`. Tenancy descriptors (`TenantRequired()`, `CrossTenantWrite()`, `TenantMismatch()`) and their codes are on `TenancyErrors` (`Headless.MultiTenancy`, in `Headless.MultiTenancy.Abstractions`).
- `AddHeadlessApiResponseCompression()`: Brotli and Gzip at `Fastest` level. Adds `application/problem+json`, `image/svg+xml`, and `image/x-icon` to the compressed MIME types.
- `AddHeadlessAntiforgery()`: registers antiforgery services.
- `AddStatusCodesRewriterMiddleware()` and `UseStatusCodesRewriter()`: write every 400 to 599 response without a body as `application/problem+json`, except on an endpoint marked `[SkipStatusCodePages]`. Do not add `UseStatusCodePages()` beside it.
  - The 400 case covers a Minimal API body that cannot be bound when `RouteHandlerOptions.ThrowOnBadRequest` is off, because your app turned it back off or `UseHeadless` runs no exception handler, so it answers with the same `bad-request` problem as the thrown path.
  - The 413 case covers a body over Kestrel's `MaxRequestBodySize` that a Minimal API form binding answers itself, so it gets the same `payload-too-large` problem as the thrown path.
  - When authorization forbids a request and a handler called `Fail(new AuthorizationFailureReason(...))`, the 403 problem carries the reasons' messages as `detail`. The caller sees those messages, so keep internal detail out of them.
  - This covers the authorization middleware and MVC's `AuthorizeFilter` (`options.Filters.Add(new AuthorizeFilter(policy))`), because both evaluate through `IPolicyEvaluator`. A 403 from a failed `IAuthorizationService.AuthorizeAsync` call followed by `Forbid()` carries no reasons.
  - A challenge (401) is unchanged. A handler that set its own rejection keeps its response.
  - It decorates the registered `IPolicyEvaluator`, so your own `IAuthorizationMiddlewareResultHandler` keeps the detail whether you register it before or after `AddHeadless`. An `IPolicyEvaluator` you register after this call replaces the decorator and drops the detail.
- `IStatusCodeRejectionFeature`: lets a handler that fails a request (an authorization handler, a filter) supply the response the rewriter writes. Set it with `httpContext.TrySetStatusCodeRejection(rejection)`, which keeps the first rejection set. `TryWriteResponseAsync` returns `false` to fall back to the bare-status rewrite. The tenant identifier mismatch rejection always replaces an earlier rejection, because it must match the unknown-tenant response byte for byte.
- `ConfigureHeadlessDefaultApi()`: Kestrel limits (no `Server` header, 30 MB body, 40 headers), HSTS (365-day max-age, subdomains, preload), lowercase route URLs with no trailing slash, form limits (4 MB value, 16 KB multipart headers, 30 MB multipart body), and the `self` liveness health check tagged `live`.
- `AddHeadlessJsonService()`: `IJsonOptionsProvider`, `IJsonSerializer`, `ITextSerializer`, and `ISerializer`, all `TryAddSingleton`, so a registration you make first wins.
- `AddHeadlessTimeService()`: `TimeProvider.System` and `ITimezoneProvider` as `TzConvertTimezoneProvider`, both `TryAddSingleton`. Windows and IANA ID mapping comes from the TimeZoneConverter package's embedded CLDR data. Offsets and DST rules come from the host OS time-zone database.
- `DefaultEnumLocaleAccessor`: the `IEnumLocaleAccessor` implementation.
- Response envelopes (`Headless.Primitives` namespace): `DataEnvelope<T>` (`{ "data": ... }`), `ValueEnvelope<T>`, `IdEnvelope`, `MessageEnvelope`, `IdMessageEnvelope`, `OperationsDataEnvelope<T>`, and `OperationsCollectionEnvelope<T>`. `CollectionEnvelope<T>` (`{ "items": [...] }`) ships in `Headless.Primitives` ([extensions.md](extensions.md#headlessprimitives)).
- `MapHostRedirects(mainHost, redirectHosts)`: maps an anonymous catch-all `GET` that answers 301 to the same path and query under `mainHost` for requests whose host is in `redirectHosts`. The entries are host names (`www.example.com`, `example.net:8080`), not URLs.
- `UseNoCacheWhenMissingCacheHeaders()`: adds `Cache-Control: no-cache,no-store,must-revalidate` when the response sets no `Cache-Control`.
- `HttpContext.ApplyCacheProfile(cacheProfile)`: writes `Cache-Control` (and `Pragma` for `ResponseCacheLocation.None`) from an MVC `CacheProfile`. It appends each comma-separated `VaryByHeader` name to the response's `Vary` header after the names already listed, and skips a name already listed in any case. A response that already sends `Vary: Origin` and applies `VaryByHeader = "Accept-Encoding"` sends both. It never removes a name that tenant, CORS, or language handling added.
- `.VaryByAcceptLanguage()`: an endpoint convention that adds `Accept-Language` to the `Vary` header of every response from the endpoint or group. See [Vary on the request language](#vary-on-the-request-language).
- CDN caching: `WithCdnCacheControl(CdnCacheControlOptions)` and `WithNoCdnCache()` on an endpoint or route group, `[CdnCacheControl(seconds)]` and `[NoCdnCache]` on a controller or action, and `HttpContext.SetCdnCacheControl(options)` and `SetNoCdnCache()` during a request. They write the RFC 9213 `CDN-Cache-Control` header. See [CDN caching](#cdn-caching).
- HTTP tenant resolution: `ResolveFromClaims()`, `UseHeadlessTenancy()`, `[SkipTenantResolution]`, and `.SkipTenantResolution()`.
- HTTP tenant catalog resolution (pre-authentication): `ResolveFromCatalog(...)`, `UseHeadlessTenantCatalogResolution()`, and `ITenantIdentifierSource` returning `TenantIdentifierSourceResult` (`None`, `Found`, or `Invalid`). The `HeadlessTenantCatalogResolutionBuilder` members are `AddHostSource(...)`, `AddRouteSource(...)`, `AddHeaderSource(...)`, `AddSource<T>()`, `AddSource(instance)`, and `AddSource(Func<HttpContext, string?>)`. See [Tenant identifier sources](#tenant-identifier-sources).
- HTTP tenant authorization: `TenantRequirement`, `[AllowMissingTenant]`, `.AllowMissingTenant()`, `[RequireTenant]`, and `.RequireTenant()`.
- `AddHeadlessAuthorizationDenialAudit<TContext>()`: opt-in. Writes an `authorization.challenged` or `authorization.forbidden` audit entry (method, route template, policy names, never the body or path) through `IAuditLogWriter<TContext>`. It needs an audit log storage provider. See [Authorization denial entries](audit-log.md#authorization-denial-entries).
- `AddHeadlessCors(...)`, `AddHeadlessAllowAnyCors(...)`, and `AddHeadlessCorsOriginSource<TSource>(...)`: opt-in CORS registration. `AddHeadless()` calls none of them. See [CORS](#cors).
- Single-claim authorization: `RequireSingleClaimValue(claimType, value)`, `RequireSingleClaim(claimType, predicate)`, and `SingleClaimRequirement`.
- HTTP edge rate limiting: `RateLimiterOptions.UseHeadlessProblemDetails()` rejects with a 429 problem (`g:rate_limit_exceeded`, `Retry-After`, `Cache-Control: no-store`). `HttpContext.GetIpAddressPartition(ipv6PrefixLength = 64)` keys anonymous callers by IPv4 address or IPv6 /64. The application owns the limiter. See [HTTP edge limits](rate-limiting.md#http-edge-limits).
- `AddHeadlessApiDiagnosticListeners()`: logs Kestrel bad-request events and middleware-analysis events. Dispose the returned handle to unsubscribe.
- `IServiceCollection.FreezeHeadlessApiSurfaces()`: freezes the set of API surfaces and returns their OpenAPI document names, so a later `AddHeadlessApiSurface(...)` throws. `AddHeadlessApiSurfaceDocuments()` and `AddHeadless()` call it. Call it from a custom document provider while the service collection is still writable.
- The framework does not write `Server-Timing`. Use the community [`Lib.AspNetCore.ServerTiming`](https://www.nuget.org/packages/Lib.AspNetCore.ServerTiming) package for it.

### Design constraints

- The exception handler and the status-code rewriter run your `ProblemDetailsOptions.CustomizeProblemDetails` callback once, through ASP.NET Core's `IProblemDetailsService`. `IProblemDetailsCreator` factories do not run it. `Headless.Api.Mvc` runs it once for an MVC `ObjectResult` that carries a Headless problem.
- The exception handler honors `Accept` quality values. A request that rejects JSON, or rejects `application/problem+json` with `q=0`, gets no JSON body from it and falls to the next handler.
- Batch `IFormFile.SaveAsync(...)` keeps result order and copies at most `Environment.ProcessorCount` file streams at once.
- `IFormFile.GetAllBytesAsync(CancellationToken cancellationToken = default)` honors cancellation while it buffers the upload.
- `HttpRequest.IsAjaxRequest()` is `true` only for the `X-Requested-With: XMLHttpRequest` header. A query-string parameter of that name does not count, because anyone can put one in a link.

### Install

```bash
dotnet add package Headless.Api
```

### Setup and use

Compose the primitives without ServiceDefaults:

```csharp
var builder = WebApplication.CreateBuilder(args);

// Clock, build-information, and HTTP-context services the problem-details factory resolves; AddHeadless() registers them.
builder.Services.AddHeadlessTimeService();
builder.Services.AddHeadlessHostIdentity();
builder.Services.AddHttpContextAccessor();
builder.Services.AddHeadlessProblemDetails();
builder.Services.AddHeadlessApiResponseCompression();
builder.Services.ConfigureHeadlessDefaultApi(); // Kestrel limits + HSTS + health check + routing
builder.Services.AddStatusCodesRewriterMiddleware();

var app = builder.Build();
app.UseResponseCompression();
app.UseStatusCodesRewriter(); // before UseExceptionHandler
app.UseExceptionHandler();
app.MapHealthChecks("/health");
app.Run();
```

**Verify:** `GET /health` answers 200 with the `self` check, and a request to an unmapped path answers 404 with `Content-Type: application/problem+json`.

Claim-based HTTP tenant resolution:

```csharp
builder.AddHeadlessTenancy(tenancy =>
    tenancy.Http(http => http.ResolveFromClaims()).Authorization(auth => auth.RequireTenant())
);

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .AddRequirements(new TenantRequirement())
        .Build();
});

// In pipeline — after UseAuthentication(), before UseAuthorization()
app.UseAuthentication();
app.UseHeadlessTenancy();
app.UseAuthorization();

// Opt out of tenant claim extraction for a single endpoint
app.MapGet("/webhook", handler).SkipTenantResolution().AllowMissingTenant();
```

**Verify:** startup fails when neither `DefaultPolicy` nor `FallbackPolicy` contains `TenantRequirement`, or when `UseHeadlessTenancy()` is missing. An authenticated request without a tenant claim answers 403 with `error.code` `g:tenant_required`.

Single-claim policies require exactly one claim of the type and check its value. ASP.NET Core's `RequireClaim` passes when any claim of the type matches:

```csharp
builder.Services.AddAuthorization(options =>
{
    // Passes only when the principal has exactly one 'tier' claim whose value equals 'bronze' (ordinal)
    options.AddPolicy("BronzeOnly", policy =>
        policy.RequireSingleClaimValue("tier", "bronze")
    );

    // Passes only when the principal has exactly one 'age' claim satisfying the predicate
    options.AddPolicy("Adult", policy =>
        policy.RequireSingleClaim("age", value => int.TryParse(value, CultureInfo.InvariantCulture, out var age) && age >= 18)
    );
});
```

**Verify:** in a test, a principal with two `tier` claims gets 403 from an endpoint under `BronzeOnly`.

Identifier-based (pre-authentication) tenant resolution through the tenant catalog. Sources run in registration order:

```csharp
builder.Services.AddHeadlessCaching(caching => caching.UseInMemory()); // catalog prerequisite

builder.AddHeadlessTenancy(tenancy =>
    tenancy
        .Catalog(catalog =>
            catalog
                .Configure(options => options.IgnoredIdentifiers.Add("www")) // www.example.com -> host context
                .UseInMemory(options => options.Tenants.Add(new TenantInfo(id: "ten_123", identifier: "acme", name: "Acme", isEnabled: true)))
        )
        .Http(http =>
            http.ResolveFromCatalog(sources =>
                sources
                    .AddHostSource("{tenant}.example.com") // acme.example.com -> "acme"
                    .AddRouteSource()                      // /{tenant}/orders  -> route value "tenant"
                    .AddHeaderSource()                     // X-Tenant: acme
                    .AddSource(context => context.Request.Query["tenant"].ToString()) // null/blank -> not mine
            )
        )
);

app.UseForwardedHeaders();                // behind a proxy only, with KnownProxies/KnownNetworks configured
app.UseStatusCodesRewriter();             // must wrap UseAuthorization()
app.UseRouting();
app.UseCors();                            // before resolution so preflights short-circuit
app.UseHeadlessTenantCatalogResolution(); // after UseRouting, before UseAuthentication
app.UseAuthentication();
app.UseHeadlessTenancy();
app.UseAuthorization();

// [SkipTenantResolution] also bypasses catalog resolution and rejection for the endpoint.
```

**Verify:** startup fails with `CATALOG_RESOLUTION_WITHOUT_REWRITER` when `UseStatusCodesRewriter()` is missing. A request to `unknown.example.com` answers 404 with `error.code` `g:tenant_resolution_failed`.

A custom source implements `ITenantIdentifierSource` and returns `TenantIdentifierSourceResult.None`, `.Found(value)`, or `.Invalid`. The delegate overload cannot return `Invalid`.

### Configuration

#### Tenant identifier sources

Each built-in source has a validated options type. Startup fails on an invalid value.

| Options | Property | Default | Notes |
|---|---|---|---|
| `HostTenantIdentifierSourceOptions` | `Templates` | `[]` (at least one required) | Matched in order against the post-forwarding `Request.Host`. `{tenant}` captures one label, `?` matches one label, `*` matches zero or more labels, and a bare `{tenant}` captures the whole host. Case-insensitive, port excluded, one trailing dot stripped. IP literals and hosts over 253 characters yield `None`. Each template has a 200 ms match timeout. The string overload appends to the list. |
| `RouteTenantIdentifierSourceOptions` | `RouteValueName` | `tenant` (`DefaultRouteValueName`) | Read from `Request.RouteValues`. A non-string value is `None`. Needs `UseHeadlessTenantCatalogResolution()` after `UseRouting()`. The last contribution wins. |
| `RouteTenantIdentifierSourceOptions` | `PromoteAmbientRouteValue` | `true` | Keeps the current request's tenant segment in generated links. Read per call. |
| `HeaderTenantIdentifierSourceOptions` | `HeaderNames` | `["X-Tenant"]` (`DefaultHeaderName`) | Names must be HTTP tokens. A requested name replaces the untouched default, and later names append (`AddHeaderSource("X-Legacy")` reads only `X-Legacy`). A second value across all configured names is `Invalid`. A single line `a,b` is one value. Blank lines count as absent. |

Each source also accepts an `IConfiguration` section or binds its canonical section by convention: `AddHostSource()` binds `Headless:Api:MultiTenancy:Host` (`HostTenantIdentifierSourceOptions.SectionPath`), `AddRouteSource()` optionally binds `Headless:Api:MultiTenancy:Route` (`RouteTenantIdentifierSourceOptions.SectionPath`), and `AddHeaderSource()` optionally binds `Headless:Api:MultiTenancy:Header` (`HeaderTenantIdentifierSourceOptions.SectionPath`). Passing an explicit section (`AddHostSource(section)` with a `Templates` array, `AddRouteSource(section)` with `RouteValueName`, `AddHeaderSource(section)` with a `HeaderNames` array) binds that section instead. A listed `HeaderNames` array replaces the untouched default; a section without it keeps the default. `Headless.Api` ships a generated `ConfigurationSchema.json` covering these sections and `Headless:Api:Cors`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

Source behavior:

- **Order.** Sources run in first-registration order, and the first `Found` result wins. `AddSource<T>()` and the built-in sources deduplicate by type: the first call fixes the position, and every call's options still apply. `AddSource(instance)` and the delegate overload always append.
- **Results.** `Invalid` (present but ambiguous input, such as two `X-Tenant` values) rejects with 400 `g:tenant_identifier_invalid` before any catalog call, and later sources do not run. `Found` with a blank value becomes `None`. Do not trim, lowercase, or validate the shape inside a source: the catalog does that.
- **Header source and perimeter controls.** The header source can select only an existing enabled tenant, and the mismatch check still rejects an authenticated caller whose tenant claim disagrees. It does bypass any WAF rule, mTLS policy, IP allowlist, or CDN configuration bound to a tenant's hostname. Where hostnames carry such controls, register the host source first, or strip or overwrite the header at the edge.
- **Caching headers.** Every catalog rejection carries `Cache-Control: no-store`. Every consult of the header source appends the configured names to `Vary`. A CDN cache key that omits the host breaks host tenancy, and many CDNs refuse to cache on unknown `Vary` values.
- **Forwarded host.** The host source reads the post-forwarding `Request.Host`, never `X-Forwarded-Host`.
- **Logs.** No tenancy log event carries a raw host, route value, header value, or identifier. A host template match timeout maps to `Invalid` and logs one warning per process that names only the template.
- **Route links.** `AddRouteSource` makes `Url.Action`, `GetPathByAction`, and `GetPathByName` keep the current request's `{tenant}` segment, which ASP.NET Core would otherwise drop. An explicit `tenant` value always wins. `PromoteAmbientRouteValue = false` turns this off per call. A link from a tenant request to an endpoint without a `{tenant}` segment carries the value as a query string (`/plain?tenant=acme`). A link from a request with no tenant segment to a tenant endpoint returns `null` unless you pass a value.
- **Middleware order.** Placed before `UseRouting()`, `UseHeadlessTenantCatalogResolution()` still resolves host, header, and delegate sources but loses the `[SkipTenantResolution]` opt-out (one warning per host). A route source then finds nothing and every request runs as host context. The host logs that once at Error level as `HEADLESS_TENANT_CATALOG_ROUTE_SOURCE_MISORDERED`, but only after a request reaches the middleware, so a host whose requests all 404 or all reject never logs it.
- **Mismatch-check limits.** A principal with no tenant claim, or an endpoint where authorization never runs (`[AllowAnonymous]`, or no policy and no fallback policy), passes a source-selected tenant unchecked. Map such credentials to a tenant claim so the check applies, and never derive authorization on such endpoints from the ambient tenant.

Ignored identifiers (for example `www`) live on `TenantCatalogOptions.IgnoredIdentifiers` in `Headless.MultiTenancy`. No source has its own list. An ignored identifier, an apex host, and an unmatched host all fall through to host context with no store call, so put every endpoint that needs a tenant under `TenantRequirement`. A whole-host (bare `{tenant}`) template needs `TenantCatalogOptions.MaxIdentifierLength = 253` and an `IdentifierPattern` shaped for hostnames that carries a match timeout. Both settings are catalog-wide, so mixing a subdomain source with a custom-domain source relaxes the subdomain shape too. Bound hostile identifier cardinality with your own rate limiting: negative caching covers only repeated identifiers.

#### CORS

Write a policy in code with ASP.NET Core's `AddCors`. Headless adds a policy bound from configuration and validated at startup, and origins approved at request time. `AddHeadlessCors()` binds the default `HeadlessCorsConstants.RestrictedCors` policy from `Headless:Api:Cors` (`HeadlessCorsOptions.SectionPath`), and `AddHeadlessCors(policyName)` binds a named policy in isolation from `Headless:Api:Cors:{policyName}`. Each `AddHeadlessCors([policyName,] IConfiguration | Action<HeadlessCorsOptions>)` overload registers the same named `HeadlessCorsOptions` policy from an explicit section or delegate, validated with `ValidateOnStart`. Registering the same name twice throws `InvalidOperationException`. `AddHeadlessAllowAnyCors(Action<HeadlessCorsOptions>?)` registers `HeadlessCorsConstants.AllowAnyCors`, which admits any origin and never credentials.

| Property | Default | Notes |
|---|---|---|
| `AllowedOrigins` | `[]` | Exact serialized origins: scheme, host, optional port. Any scheme with a host is accepted, so `capacitor://localhost` and `ionic://localhost` work. |
| `AllowedOriginTemplates` | `[]` | `https://*.example.com` matches any subdomain at any depth with the same scheme and port, never the bare suffix. |
| `AllowAnyOrigin` | `false` | Admits every origin. Excludes origin lists, origin sources, and credentials. |
| `AllowAnyOriginOutsideDevelopment` | `false` | Required for an `AllowAnyOrigin` policy in every environment other than Development, whatever the policy's name. Set it only for a public API that any site may call. |
| `AllowCredentials` | `false` | Sends `Access-Control-Allow-Credentials: true`. |
| `AllowedHeaders` | `[]` = any | A `*` entry also means any. |
| `AllowedMethods` | `[]` = any | A `*` entry also means any. |
| `ExposedHeaders` | `[]` | Response headers scripts may read, beyond the framework's own. |
| `ExposeFrameworkHeaders` | `true` | Exposes `HeadlessCorsOptions.FrameworkExposedHeaders` (`ETag`, `Location`, `Retry-After`, `Content-Disposition`, `Idempotent-Replayed`) plus `TusCorsDefaults.ExposedHeaders` when `AddHeadlessTus` is registered. With plain `AddCors`, specify the lists yourself. |
| `MaxAge` | 10 minutes | Preflight cache lifetime. Without the header Chromium caches a preflight for five seconds. `00:00:00` sends `0` and turns caching off. Browsers cap it (Chromium at two hours). |

```csharp
builder.Services.AddHeadlessCors(builder.Configuration.GetSection("Cors"));    // RestrictedCors
builder.Services.AddHeadlessCors("public", o => { o.AllowAnyOrigin = true; o.AllowAnyOriginOutsideDevelopment = true; o.AllowedMethods = ["GET"]; });
builder.Services.AddHeadlessCorsOriginSource<TenantDomainOriginSource>();       // tenant custom domains

// A policy written in code needs no Headless options; the origin source still applies to it.
builder.Services.AddCors(o => o.AddPolicy("storefront", p => p
    .WithOrigins("https://shop.example.com")
    .WithExposedHeaders([.. HeadlessCorsOptions.FrameworkExposedHeaders])));
builder.Services.AddHeadlessCorsOriginSource<TenantDomainOriginSource>("storefront");

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddHeadlessAllowAnyCors(o => o.ExposedHeaders = ["ETag", "Link"]);
}

app.UseRouting();
app.UseCors();                                         // policies chosen per endpoint below
app.MapGroup("/api").RequireCors(HeadlessCorsConstants.RestrictedCors);
app.MapGroup("/public").RequireCors("public");
```

```json
{
  "Cors": {
    "AllowedOrigins": [ "https://app.example.com", "http://localhost:8081" ],
    "AllowedOriginTemplates": [ "https://*.tenants.example.com" ],
    "AllowCredentials": true
  }
}
```

**Verify:** an invalid policy fails startup with `OptionsValidationException`. A preflight `OPTIONS` request with `Origin: https://app.example.com` and `Access-Control-Request-Method: POST` answers with `Access-Control-Allow-Origin: https://app.example.com`.

**Origins known only at request time.** Implement `ICorsOriginSource.IsOriginAllowedAsync(origin, context, cancellationToken)` and register it per policy with `AddHeadlessCorsOriginSource<TSource>(policyName = RestrictedCors, lifetime = Scoped)`. It resolves from the request's services, so a scoped source may use a `DbContext`. The policy may come from `AddCors` or `AddHeadlessCors`. Register a custom `ICorsPolicyProvider` before the source.

- The source runs only when a request carries exactly one `Origin` header that the policy's static origins do not admit. It never runs for the opaque origin `null` or for another policy.
- An approved origin gets that policy's headers, methods, and credentials setting.
- Every allowed response of a policy with a source carries `Vary: Origin`, so a shared cache cannot replay it to another origin.
- Preflight and actual requests both call the source, so cache your lookups.

**Native and mobile clients.** Browsers enforce CORS, so it neither blocks nor protects non-browser callers. React Native on iOS and Android sends no `Origin`, and the CORS middleware passes such requests through unchanged. Anything running in a browser engine needs an origin: Expo and React Native Web (`http://localhost:8081` for the Metro dev server, `http://localhost:19006` for older Expo web, then the deployed web origin), and Capacitor or Ionic webviews. A `react-native-webview` page loaded from a local file has the opaque origin `null`, which no policy can safely admit. Serve that content from an `http(s)` origin instead. WebSocket upgrades bypass CORS. Restrict them with `WebSocketOptions.AllowedOrigins`.

**Origins per environment.** Configuration merges arrays by index, not by replacement. An environment variable `Cors__AllowedOrigins__0` replaces only the first entry, and every later entry in `appsettings.json` still reaches production. Keep development origins such as `http://localhost:5173` in `appsettings.Development.json`, and leave only the origins every environment needs in the base file. The validator cannot catch this, because a loopback origin is legitimate for some production clients, such as a Capacitor webview on `http://localhost`.

Startup fails with `OptionsValidationException` when:

- A policy has no `AllowedOrigins`, no `AllowedOriginTemplates`, no origin source, and no `AllowAnyOrigin`.
- `AllowAnyOrigin` is combined with origin lists, an origin source, or `AllowCredentials`, or is registered outside Development without `AllowAnyOriginOutsideDevelopment`.
- An origin contains `*`. Wildcards belong in `AllowedOriginTemplates`, and any-origin access belongs to `AllowAnyOrigin`.
- An origin or template is not a bare `scheme://host[:port]` origin: it carries a path or trailing slash, user info, a query, a fragment, surrounding whitespace, or an explicit default port (`https://app.example.com:443`), has no host, is a `file:` URL, or is not absolute (including the literal `null`). The browser's `Origin` header never carries these parts, so such an entry would match nothing.
- A template does not start with `<scheme>://*.`, has a second `*`, or has a literal suffix of fewer than two labels (`https://*`, `https://*.`, `https://*.com`). A two-label public suffix such as `https://*.co.uk` passes and admits every site under it. Never configure one.
- A header, method, or exposed-header entry is blank, or `MaxAge` is negative.

#### API surfaces

An API surface is a named set of endpoints that share routing, authorization, and tenancy defaults, plus an OpenAPI document. MVC, Minimal API, telemetry, and OpenAPI read the same definitions.

```csharp
using Headless.Api;

builder.Services.AddHeadlessApiSurface("portal", surface =>
{
    surface.RoutePrefix = "api/portal";
    surface.DefaultAuthorizationPolicy = "tenant";
    surface.DefaultTenancyMode = ApiSurfaceTenancyMode.RequireTenant;
});
```

**Verify:** after routing, `HttpContext.GetApiSurface()` returns the `portal` descriptor for an endpoint mapped under the surface. An invalid definition fails at the `AddHeadlessApiSurface` call.

Registration:

- `AddHeadlessApiSurface(name, configure)` runs its callback immediately and validates the definition. Changes to a builder you keep after the call have no effect.
- `AddHeadlessApiSurfaces(surfaces => surfaces.Add("portal").Add("console"))` validates the whole batch before it registers any surface. Both methods return `IServiceCollection` and may be combined.
- Register every surface before `AddHeadless()` or a parameterless OpenAPI surface registration. Document inference closes registration, and a later addition throws.
- Surface and document names are case-insensitive and contain only ASCII letters, digits, periods, hyphens, or underscores. `.` and `..` are invalid. The surface names `unknown`, `unclassified`, and `infrastructure` are reserved. Duplicate names and invalid configuration fail validation.
- The document name defaults to the lowercase surface name, and the title to `<surfaceName> API`. Override `surface.OpenApi.DocumentName` and `.Title` only when needed.
- `surface.OpenApi.StandardProblemResponses` (`null` by default, inheriting the API-wide setting) turns the 404, 409, and 422 problem responses on or off in the surface's documents. An endpoint, group, controller, or action marker overrides it.

Defaults:

- `DefaultAuthorizationPolicy` adds a named policy alongside the endpoint's own policies. `[AllowAnonymous]` and `.AllowAnonymous()` still bypass authorization.
- `DefaultTenancyMode = ApiSurfaceTenancyMode.RequireTenant` needs a policy containing `TenantRequirement`, the tenant authorization handler, and the current-tenant services. Configure them through `AddHeadlessTenancy(...)`. The mode alone enforces nothing.
- Explicit `RequireTenant` or `AllowMissingTenant` metadata on a controller or endpoint wins over surface defaults, and also cancels a surface's skip-resolution default. `SkipTenantResolution` skips tenant extraction. It does not permit a missing tenant.

Lookup:

- Surfaces need no middleware. `HttpContext.GetApiSurface()` returns `null` for an unmatched or unmarked endpoint and follows endpoint changes during re-execution. A marked endpoint whose surface is not registered throws.
- `ApiSurfaceRegistry.GetRequiredSurfaceForDocument(documentName)` finds the surface that owns a document, case-insensitively, and throws when none does.
- With OpenTelemetry enabled in `Headless.Api.ServiceDefaults`, completed request spans carry `headless.api.surface.name`: `unknown` for unmatched requests and `unclassified` for endpoints without surface metadata. The tag reflects the endpoint at response completion and is not set during authentication. A telemetry callback that runs after the request's services are disposed must capture `ApiSurfaceRegistry` from the host services and read the endpoint's `IApiSurfaceMetadata`, because `GetApiSurface()` uses request services.

#### Map your own exceptions and errors

Exception mapping from `AddHeadlessProblemDetails()`:

| Exception | Response |
|-----------|----------|
| `MissingTenantContextException` | 403 with `error.code: g:tenant_required` |
| `TenantMismatchException` (thrown by `ICurrentTenant.EnterOrVerify`) | 403 with `error.code: g:tenant_mismatch`. Neither tenant id reaches the response |
| `CrossTenantWriteException` | 409 with `errors[].code: g:cross_tenant_write` |
| `UnauthorizedException` | 401. A descriptor's description becomes `detail`. Created from a message alone, `error.code` is `g:unauthorized` |
| `ForbiddenException` | 403 with `error`. Its description becomes `detail`. Created from a message alone, `error.code` is `g:forbidden` |
| `VersionMismatchException` (subclass of `ConflictException`, thrown by versioned saves in Settings, Features, and Permissions) | 412 with `error.code: g:precondition_failed` when the endpoint's `If-Match` check accepted the request's tag. A tag set on `IIfMatchContext` by hand does not count. Otherwise 409 with `errors` carrying the exception's descriptors (for example `g:setting_version_mismatch`, `g:feature_version_mismatch`, or `g:permission_version_mismatch`) |
| `ConflictException` | 409 with `errors`. Created from a message alone, `errors[].code` is `g:conflict` |
| `TooManyRequestsException` | 429 with a `Retry-After` header (whole seconds, rounded up, at least 1), `retryAfter`, and an optional `error`. A descriptor's description becomes `detail` |
| `IfMatchRequiredException` (thrown by `IIfMatchContext.GetRequiredEntityTag()` and `GetRequiredUInt32()`) | 428 `precondition-required` with `error.code: g:if_match_required` |
| `IfMatchInvalidException` (thrown by `IIfMatchContext.GetRequiredUInt32()` for a tag that does not decode as a `uint`) | 400 `bad-request` with `error.code: g:if_match_invalid`, the response an `IfMatchValidator` rejection writes |
| `PreconditionFailedException` | 412 `precondition-failed` with `error.code: g:precondition_failed`. Throw it when a precondition the request sent evaluates to false, such as a create-only write whose resource already exists ([ETag concurrency](#etag-concurrency)) |
| `FluentValidation.ValidationException` | 422 with field errors |
| `EntityNotFoundException` | 404 |
| EF Core `DbUpdateConcurrencyException` | 412 with `error.code: g:precondition_failed` when the endpoint's `If-Match` check accepted the request's tag. A tag set on `IIfMatchContext` by hand does not count. Otherwise 409 with `errors[].code: g:concurrency_failure`, including a request that sent `If-Match` to an endpoint that does not require it. One that wraps a deadlock or serialization failure takes the next row |
| A deadlock or serialization failure, as the driver throws it or inside any wrapper: PostgreSQL SQLSTATE `40P01` or `40001`, SQL Server error `1205`, `3960`, or `3961`, SQLite busy or locked | 409 with `errors[].code: g:concurrency_failure`, never 412, with or without an `If-Match` tag. The database rolled the write back, so the client can send the same request again. A mapping you register for the thrown exception's type wins, unless the table lists that type |
| EF Core `DbUpdateException` whose provider exception is a unique-constraint violation: PostgreSQL SQLSTATE `23505`, SQL Server error `2627` or `2601`, SQLite extended code `2067` or `1555` (`RelationalFaults.IsUniqueViolation` in `Headless.Extensions` tests the same) | 409 with `errors[].code: g:unique_violation`. To return your own error for a named index instead, save with `SaveChangesOrConflictAsync` ([Unique conflicts](orm.md#unique-conflicts)). Event 5013 (Warning) logs only the provider exception type and SQLSTATE, never the message, which on SQL Server carries the duplicate value |
| `LockAcquisitionTimeoutException` from `Headless.DistributedLocks` | 503 with `error.code: g:resource_busy` and no `Retry-After`, because the lock wait says nothing about when the holder finishes. The resource name stays in the logs (event 5014) |
| `ServiceUnavailableException` and derived types, such as `AttemptLimiterUnavailableException` | 503 with `Cache-Control: no-store`, the exception's `Error` descriptor when it has one (whose localized description becomes `detail`), and no `Retry-After`. The message and inner exception stay in the logs (event 5016). Throw it, or a derived type, when a dependency the request needs cannot answer. Keep its message safe to log |
| `TimeoutException` | 503 with no `Retry-After`. A timeout while serving the request (a cache factory, Redis, a database command) is the server's wait running out. A 408 would invite clients to resend a request whose writes may have committed. Only ASP.NET Core's request-timeout middleware answers 408 |
| `NotImplementedException` | 501 |
| `BadHttpRequestException` (a Minimal API body that cannot be bound, an unsupported content type, or an oversized body) | Its `StatusCode`: 400 `bad-request`, or 413 `payload-too-large`. A 400 that wraps a form over its `FormOptions` limits answers 413 `payload-too-large`. The exception message, which names the failed parameter or the JSON parse position, stays out of the body and is logged at Debug (event 5015), never as an unhandled error. A client that does not accept JSON gets the status and your `ExceptionHandlerPath` page when you set one |
| `InvalidDataException` with the message ASP.NET Core's form reader writes for a form over its `FormOptions` limits (value count, key or value length, multipart body, headers, or boundary length) | 413 `payload-too-large`, logged like the row above. One your own code throws with another message is passed on, like any exception the table does not list |
| `IOException` with the message `Buffer limit exceeded.`, thrown by the stream that buffers a form over `FormOptions.BufferBodyLengthLimit` when `FormOptions.BufferBody` is `true` | 413 `payload-too-large`, logged like the rows above. Any other `IOException`, such as a dropped connection, one your own code throws with the same message, or the same message from `FileBufferingWriteStream` while writing a response, is passed on, like any exception the table does not list |
| Any other `InvalidDataException` ASP.NET Core's form or multipart reader throws, for a form it cannot parse (multipart without a boundary, a malformed section header), on a request whose content type is a form | 400 `bad-request`, logged like the rows above. Your own code's `InvalidDataException` is passed on, like any exception the table does not list, whatever its message. So is a `MultipartReader` error your code hits reading another service's response while serving a request that is not a form |
| `OperationCanceledException`, or an inner one at any depth, when `HttpContext.RequestAborted` is the source | 499 with no body |

A form over its `FormOptions` limits, `BufferBodyLengthLimit` included when `BufferBody` is `true`, or over Kestrel's `MaxRequestBodySize`, answers the same 413 `payload-too-large` problem on every path: an MVC action that binds it (`ConfigureHeadlessMvc()` reads the form ahead of MVC's own form value providers, which would file the error as a 400), a Minimal API endpoint that binds it (for a buffered form, whose read the endpoint answers with a bare 400 instead of throwing, `UseHeadless` turns that 400 into the 413), and middleware that reads it first with `ReadFormAsync`. A malformed form, such as multipart without a boundary, answers 400 `bad-request` on the same paths, middleware that reads it first included. An MVC action whose filters remove the form value provider factories, to stream a large upload, is not read early. Both stacks follow `RouteHandlerOptions.ThrowOnBadRequest` as `UseHeadless` sets it: when your app turns it back off, or `UseHeadless` runs no exception handler, a form over its limits answers 400 `bad-request` on both. Without `UseHeadless`, both answer ASP.NET Core's own 400.

**Verify:** post a form with one field more than `FormOptions.ValueCountLimit` to an MVC action and to a Minimal API endpoint that bind it, and assert both answer 413 with `title` `payload-too-large`.

Each row also matches a type derived from the exception it names. To give a business failure its own type that your code catches by name, derive it from `ConflictException`, `ForbiddenException`, `UnauthorizedException`, `TooManyRequestsException`, or `EntityNotFoundException` and pass your message and descriptors to the protected constructor: `class OrderAlreadyShippedException(ErrorDescriptor error) : ConflictException("Order already shipped.", [error])`. The response is the base type's body, with the descriptors in `errors` (or `error`), and the message stays in the logs. Do not register an `IExceptionHandler` or a `MapException<TException>` mapping for it: the framework handler answers it first, and `MapException` throws for a derived type.

An exception you mapped answers with its mapped status. The handler passes every other exception on, and the host default or a later handler renders it.

Map your own exceptions and result errors with `AddHeadlessProblemDetails(problems => ...)`. It is safe to call alongside `AddHeadless()`, and the mappings from every call add up:

```csharp
builder.Services.AddHeadlessProblemDetails(problems =>
{
    // Thrown anywhere in a request: 402 with the descriptor in `error` and its description as `detail`.
    problems.MapException<PaymentDeclinedException>(
        StatusCodes.Status402PaymentRequired,
        e => new ErrorDescriptor("billing:declined", e.Reason)
    );

    // Returned as ApiResult.Fail(new QuotaExceededError()): 429 instead of the default 409.
    problems.MapError<QuotaExceededError>(StatusCodes.Status429TooManyRequests);
});
```

**Verify:** an endpoint that throws `PaymentDeclinedException` answers 402 with `error.code` `billing:declined`.

- A mapping covers the registered type and every type derived from it. The most derived registration wins, and registering a type again replaces its mapping.
- Without `describe`, a mapped exception writes only the standard fields. Its message never reaches the response. A mapped error always carries its `ToErrorDescriptor()`.
- Mapping a failure the framework already maps throws `InvalidOperationException`: every exception in the table above or derived from one, and `NotFoundError`, `ValidationError`, `ForbiddenError`, `UnauthorizedError`, `ConflictError`, `PreconditionFailedError`, `TooManyRequestsError`, `ServiceUnavailableError`, and `AggregateError`. The framework's statuses never change.
- The status must be 400 to 599. `Headless.OpenApi` lists every mapped status on every operation, under the same switch as 404, 409, and 422. See [openapi.md](openapi.md#headlessopenapi).

#### CDN caching

Use the `CDN-Cache-Control` helpers when a CDN in front of the app should cache a response that browsers must not. Browsers ignore the header, so `UseHeadless()`'s `Cache-Control: no-cache,no-store,must-revalidate` fallback still reaches them.

```csharp
var catalog = app.MapGroup("/catalog").WithCdnCacheControl(new CdnCacheControlOptions
{
    MaxAge = TimeSpan.FromMinutes(5),
    StaleWhileRevalidate = TimeSpan.FromMinutes(1),
});
catalog.MapGet("/products", GetProducts);
catalog.MapGet("/products/{id}/price", GetPrice).WithNoCdnCache(); // overrides the group

[CdnCacheControl(300, StaleIfErrorSeconds = 600)]
public sealed class ProductsController : ControllerBase
{
    [HttpGet("cart"), NoCdnCache] // overrides the controller
    public CartView Cart() => ...;
}
```

- The innermost setting wins: `SetCdnCacheControl()` or `SetNoCdnCache()` during the request, then an action attribute, its controller's attribute, an endpoint convention, and its group's convention, outermost last. A convention on `MapControllers()` loses to every controller and action attribute.
- `NoStore` and `Private` go out on every response. The lifetimes (`max-age`, `stale-while-revalidate`, `stale-if-error`, `must-revalidate`) go out only on a `GET` or `HEAD` 2xx response. Such a response gets `no-store` instead when it sets a cookie, the user is signed in and `AllowAuthenticated` is `false` (the default), or the endpoint's own `Cache-Control` holds `no-store` or `private`. Other methods and statuses get no header.
- `HttpContext.AddNoCacheHeaders()` in a handler under a cached group therefore answers `CDN-Cache-Control: no-store`. The `UseHeadless()` fallback does not: the header is decided before the fallback fills `Cache-Control`.
- `[CdnCacheControl]` and `[NoCdnCache]` are MVC resource filters for controllers and actions; Minimal API endpoints and groups use `.WithCdnCacheControl(...)` and `.WithNoCdnCache()`.
- When `UseHeadless()` (`NoCacheHeadersMiddleware`) runs outside cookie-writing middleware (such as session middleware), it also catches `Set-Cookie` headers added during `Response.OnStarting` and replaces public `CDN-Cache-Control` lifetimes with `no-store`. Avoid cookie-writing middleware registered *outside* `UseHeadless()` on cached routes.
- A CDN keys its cache by URL. Do not cache a response that varies by `ICurrentTenant`, by `Accept-Language` or another request culture, or by any other header, unless the CDN's cache key includes that input (a tenant host name, a culture route segment). Otherwise one tenant's or locale's response reaches every caller.
- Setting `SetCdnCacheControl()` after the response started throws `InvalidOperationException`. A negative lifetime throws `ArgumentOutOfRangeException`.

**Verify:** `curl -sI https://<host>/catalog/products` shows `CDN-Cache-Control: max-age=300, stale-while-revalidate=60`, and the same request with an `Authorization` header shows `CDN-Cache-Control: no-store`.

`TenantRequirement` and `[AllowMissingTenant]` work whether authorization passes the `HttpContext` or, under the `Microsoft.AspNetCore.Authorization.SuppressUseHttpContextAsAuthorizationResource` switch, the `Endpoint` as its resource.

### Runtime behavior

- `AddHeadlessProblemDetails()` registers `IHttpContextAccessor`.
- `AddHeadlessCors(...)` and `AddHeadlessCorsOriginSource(...)` call `AddCors()`. An origin source decorates `ICorsPolicyProvider` once, and an approved origin gets a per-request policy that admits exactly that origin.
- `AddRouteSource` calls `AddRouting()`.
- `ConfigureHeadlessDefaultApi()` configures Kestrel limits, turns off the `Server` header, sets lowercase routes with no trailing slash, sets form and HSTS options, and registers the `self` liveness check tagged `live`.
- `AddHeadlessApiResponseCompression()` configures the Brotli and Gzip providers.

---

## Headless.Api.ServiceDefaults

The one-line bootstrap for Headless APIs. It composes the `Headless.Api` primitives with Aspire-style host conventions: OpenTelemetry, OpenAPI, service discovery, and HttpClient resilience.

### API and behavior

- `AddHeadless()`: registers every primitive and convention in one call.
- `UseHeadless()`: applies the edge middleware in a fixed order. See [Standard middleware order](#standard-middleware-order).
- `MapHeadlessEndpoints()`: maps `/health`, `/alive`, the OpenAPI JSON documents, and static assets.
- `MapHeadlessHostManifest(pattern, authorizationPolicy)`: opt-in host manifest endpoint, behind authorization by default.
- The Headless logging profile (`AddHeadlessLogging`, see [logging.md](logging.md#headlesslogging)), and request fields on every entry written during a request: `UserId`, `AccountId`, `CorrelationId`, and `ClientIp` from `IRequestContext`, read on each entry so the user set by authentication and the client address set by forwarded headers appear on later entries; and `UserAgent` and `XClientVersion`, read once per request. `CorrelationId` and the header values pass through `LogSanitizer` (see [extensions.md](extensions.md#design-and-runtime-behavior)), which strips control characters (line breaks, tab, and the ESC of an ANSI sequence), U+2028 and U+2029, bidi overrides, and surrogate code units, and are then cut to `options.Logging.MaxHeaderLength` characters (default 512) with no suffix. A field with no value is left out.
- OpenTelemetry logging, metrics, and tracing. Traces and meters subscribe to `Headless.*`, the application name (`IHostEnvironment.ApplicationName`), and every source and meter under it (`{ApplicationName}.*`). Name your `ActivitySource` and `Meter` like `MyApp.Api.Orders` and you need no `AddSource` call. Each request produces one server span (`Microsoft.AspNetCore.Hosting.HttpRequestIn`) that carries each semantic-convention attribute (`http.request.method`, `http.route`, `http.response.status_code`, `url.path`, `server.address`) once, so do not add a second ASP.NET Core instrumentation or a span processor that copies those tags.
- OpenAPI document registration and mapping, service discovery, HttpClient resilience, and MVC and Minimal API JSON defaults.

### Install

```bash
dotnet add package Headless.Api.ServiceDefaults
```

### Setup and use

```csharp
var builder = WebApplication.CreateBuilder(args);

// Register all framework API services + Aspire conventions.
// Also applies global defaults (regex timeout, FluentValidation) via ConfigureGlobalSettings().
builder.AddHeadless();

var app = builder.Build();

// Optional: Add diagnostic listeners for debugging
using var _ = app.AddHeadlessApiDiagnosticListeners();

app.UseHeadless();
app.MapHeadlessEndpoints();

app.Run();
```

**Verify:** `GET /alive` answers 200, and `GET /health` answers a JSON body with `status` and a `results` entry for `self`. A host that skips `UseHeadless()` or `MapHeadlessEndpoints()` fails at start with an `InvalidOperationException` naming each missing call. When the host runs through `RunHeadlessAsync(args)`, `dotnet MyApp.dll check` runs the health checks once and exits non-zero on an `Unhealthy` check. See [Health check command](utilities.md#health-check-command).

The middleware-analysis listener logs only after `services.AddMiddlewareAnalyzerFilter()` is registered.

### Configuration

#### Pipeline and Endpoint Behavior

`UseHeadless(options => ...)` takes `HeadlessApiDefaultsOptions`: one `Use*` switch per edge step, plus `TrustForwardedHeadersFromAnyProxy` and `ConfigureForwardedHeaders`. The order is fixed. [Standard middleware order](#standard-middleware-order) lists the steps and a full host pipeline.

Forwarded headers:

- The step starts from the app's `IOptions<ForwardedHeadersOptions>`, so `KnownProxies`, `KnownIPNetworks`, `ForwardLimit`, and `ForwardedHeaders` set through `builder.Services.Configure<ForwardedHeadersOptions>(...)` apply, before or after `AddHeadless()`.
- When the app leaves `ForwardedHeaders` unset, the step uses `XForwardedFor | XForwardedProto | XForwardedHost`.
- To process no forwarded headers, set `UseForwardedHeaders = false`.
- `TrustForwardedHeadersFromAnyProxy` (default `false`) and `ConfigureForwardedHeaders` adjust the same options when `UseHeadless()` runs. Turn the trust switch on only when untrusted clients cannot reach the app directly. Otherwise clients can spoof the forwarded host and scheme.
- Do not add a second `app.UseForwardedHeaders()`. Each pass consumes one more `X-Forwarded-For` hop, and a pass with default options trusts only loopback.
- Behind Cloudflare, call `app.UseCloudflareProxy()` from `Headless.Cloudflare.AspNetCore` before `UseHeadless()` and set `UseForwardedHeaders = false`. `UseHeadless()` throws `InvalidOperationException` when the Cloudflare step ran and `UseForwardedHeaders` is still `true`. See [Cloudflare](cloudflare.md#headlesscloudflareaspnetcore).

Antiforgery is opt-in and app-owned. `AddHeadless()` registers antiforgery services only when `options.Antiforgery.Enabled = true`, and `UseHeadless()` never calls `app.UseAntiforgery()`. A cookie-authenticated app calls it after `UseAuthentication()` and `UseAuthorization()`, so the middleware sees the authenticated principal. Bearer-token APIs have no CSRF exposure and leave it off.

`MapHeadlessEndpoints(options => ...)` takes `HeadlessApiDefaultEndpointOptions`:

- `/health` (`HealthPath`) runs every health check and writes a JSON body with `status` and per-check `results`. `/alive` (`AlivePath`) runs only checks tagged `live` (`AliveTag`).
- Provider packages (SQL, EF Core contexts, Redis, NATS, Azure blobs) and the Messaging and Jobs hosts add readiness checks that appear on `/health` but not on `/alive`. See [Health checks](utilities.md#health-checks).
- The health endpoints are named, left out of OpenAPI documents, and anonymous by default (`AllowAnonymous`). They carry `DisableRateLimiting` metadata, so neither a global limiter nor an endpoint policy rejects a probe. See [HTTP edge limits](rate-limiting.md#http-edge-limits).
- The OpenAPI documents are ordinary endpoints, so authorization applies: under a fallback authorization policy they answer 401. To publish them anonymously, set `OpenApi.Enabled = false`, register the documents yourself, and map them with `app.MapOpenApi("/openapi/{documentName}.json").AllowAnonymous()`.

#### Host manifest endpoint

`MapHeadlessHostManifest(pattern, authorizationPolicy = null)` maps `GET` at `pattern` to the host manifest JSON that `RunHeadlessAsync(args)` prints for `describe`: what each feature registered in this host, such as Messaging consumers and Jobs functions. [Utilities](utilities.md#host-manifest) owns the document. `MapHeadlessEndpoints()` does not map it.

```csharp
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("operators", policy => policy.RequireRole("operator"));

app.MapHeadlessHostManifest("/_headless/describe", authorizationPolicy: "operators");
```

**Verify:** an operator's `GET /_headless/describe` answers 200 with the manifest JSON, and an anonymous request answers 401.

- **Fails closed.** The endpoint always requires authorization, because an open endpoint publishes the host's whole consumer and job topology. With no `authorizationPolicy`, the default policy applies, which admits any authenticated principal. A host that accepts end-user tokens must pass an operator policy. To serve it anonymously, for example on a port only the cluster reaches, call `.AllowAnonymous()` on the returned `RouteHandlerBuilder`.
- **Response.** `200` with the document as `application/json`. When a contributor fails, the endpoint logs `HEADLESS_HOST_MANIFEST_FAILED` and returns a fixed `500` problem that never carries the error text.
- **Not in OpenAPI.** The returned builder takes other conventions, such as a rate-limiting policy.
- An empty or whitespace `pattern` or `authorizationPolicy` throws `ArgumentException`.

#### Service Options

```csharp
builder.AddHeadless(configureServices: options =>
{
    options.OpenTelemetry.Enabled = true;
    options.OpenTelemetry.RecordException = true; // record the request span's exception, masked by MaskText patterns (default: true)
    // Tracing filter: null (default) skips /health and /alive via SkipOperationalEndpointFunc.
    // Set to a custom predicate to fully replace — compose SkipOperationalEndpointFunc to keep the default skip:
    //   options.OpenTelemetry.Filter = ctx => !options.OpenTelemetry.SkipOperationalEndpointFunc(ctx) && ...;
    // For full AspNetCoreTraceInstrumentationOptions control (runs AFTER framework defaults):
    // Leave instr.RecordException off there: AddHeadless records a masked event itself, and the instrumentation's would be unmasked.
    //   options.OpenTelemetry.ConfigureAspNetCoreInstrumentation = instr => { instr.EnrichWithHttpRequest = (activity, request) => { }; };

    options.Logging = new HeadlessLoggingOptions { ConsoleFormat = HeadlessConsoleFormat.Json, MaxHeaderLength = 256 };
    options.OpenApi.Enabled = true;
    options.HttpClient.UseServiceDiscovery = true;
    options.HttpClient.UseStandardResilienceHandler = true;
    options.StaticAssets.Enabled = true;
    options.Validation.ValidateServiceProviderOnStartup = true;
    options.Validation.RequireUseHeadless = true;
    options.Validation.RequireMapHeadlessEndpoints = true;
    options.Validation.RequireStatusCodesRewriter = true;
    // Antiforgery defaults to false. Set to true for cookie-auth apps; bearer-token APIs leave it off.
    options.Antiforgery.Enabled = false;
});
```

For a custom pipeline that does not call `UseHeadless()`, `UseStatusCodesRewriter()`, or `MapHeadlessEndpoints()`, turn off the matching `options.Validation.Require*` switch.

Telemetry:

- With HTTP tenancy configured, the request span and every span started during the request carry `tenant.id`, and every log entry written during the request carries `TenantId`. Every exporter and logging provider sees the log field. Do not add them yourself. `TenantTelemetryOptions` holds the names and switches. See [Multi-tenancy observability](multi-tenancy/observability.md#observability).
- With API surfaces registered, the default response enricher adds `headless.api.surface.name` to completed request spans. Replacing `EnrichWithHttpResponse` replaces this default too. To keep it, capture the existing delegate and call it from yours.

OpenAPI documents per surface:

```csharp
builder.Services
    .AddHeadlessApiSurface("portal")
    .AddHeadlessApiSurface("console");
builder.AddHeadless();
// After building the application:
app.MapHeadlessEndpoints();
```

**Verify:** `GET /openapi/portal.json` and `GET /openapi/console.json` answer with one document each.

- With OpenAPI enabled, `AddHeadless()` infers document names from the surfaces registered before it. Adding a surface after inference throws.
- `SurfaceDocumentNames` (default `null`) publishes every surface document. Without surfaces, the ordinary `v1` document remains. A nonempty list selects documents, and each name must match a configured `OpenApi.DocumentName`, or startup fails. An empty list selects the ordinary, unfiltered `v1` document.
- Set `OpenApi.Enabled = false` to turn off registration.
- A host that registers services one by one calls `builder.Services.AddHeadlessApiSurfaceDocuments()` from `Headless.OpenApi` after surface registration and pairs it with `app.MapOpenApi()`. An optional document list selects a subset. With no surfaces, or an empty list, it registers no documents. Use it without the `AddHeadless()` OpenAPI registration, or turn that off with `OpenApi.Enabled = false`. Native `AddOpenApi(...)` can register more documents.
- Surface filtering runs before schema generation and is independent of API Explorer version groups. `ConfigureOpenApi` narrows the selected endpoints with `ShouldInclude` and appends document transformers, including a title override. The standalone method takes a per-surface callback, `Action<OpenApiOptions, ApiSurfaceDescriptor>`, for the same purpose.
- Every document these registrations create carries the Headless transformers (security schemes, typed problem details, operation IDs, FluentValidation constraints). Configure them with `builder.Services.ConfigureHeadlessOpenApi(...)`. See [OpenAPI](openapi.md).

### Runtime behavior

- Validates the service provider on build (`ValidateOnBuild`, `ValidateScopes`).
- Registers every `Headless.Api` primitive: problem details, response compression, status-code rewriting, and the default API conventions, including the `self` liveness check, no `Server` header, a 30 MB request body limit, and a 40-header limit.
- Registers `IRequestContext` (scoped).
- Registers `ICurrentUser` over the request principal, reading the `user_id`, `account_id`, `account_type`, and `role` claims. It replaces only the `NullCurrentUser` fallback that EF Core and relational audit-log storage register, in either call order. An `ICurrentUser` you registered is kept.
- Registers a fallback `IUserAgentParser` that identifies nothing. `AddHeadlessUserAgentParser()` replaces it in either call order.
- Registers no JWT, Identity, or authentication-scheme services, and no field-encryption or blind-index service. It needs no `Headless:Encryption` configuration.
- Registers antiforgery services only when `options.Antiforgery.Enabled` is `true`.
- Configures the MVC and Minimal API JSON serializer defaults.
- Checks a `System.ComponentModel.DataAnnotations` attribute on a Minimal API handler's own parameter, such as `[Range(1, 10)] int size`, but not one on a member of a parameter's type. ASP.NET Core generates the member checks in the project that calls `builder.Services.AddValidation()`, for the types that project can see, so call it in your own web project when you use such attributes. FluentValidation validators need no call: see `.ValidateArguments()`.
- Registers OpenTelemetry when `OpenTelemetry.Enabled` is `true`, and OpenAPI when `OpenApi.Enabled` is `true`.
- Configures HttpClient defaults: standard resilience, service discovery when `HttpClient.UseServiceDiscovery` is `true`, and the application `User-Agent`.
- Fails host start with an `InvalidOperationException` naming every missing call when `UseHeadless()`, `UseStatusCodesRewriter()`, or `MapHeadlessEndpoints()` was not applied.

---

## Headless.DataProtection.Blobs

Persists ASP.NET Core Data Protection keys to any `IBlobStorage` provider.

### API and behavior

- `PersistKeysToBlobStorage()` on `IDataProtectionBuilder`, with overloads for the registered `IBlobStorage`, an explicit instance, a factory, and a keyed store (`serviceKey`).
- Stores the key ring in the container that `BlobStorageDataProtectionOptions.ContainerName` names (default `DataProtection`).
- Registers the `DataProtectionKeys` resource (`BlobStorageDataProtectionOptions.KeysResourceKind`). The `resources provision` deploy step creates the container and the first key. A running host never creates the container.
- A starting host verifies the resource and keeps the `warmup` readiness check `Unhealthy` until the container exists and holds a key.
- `ValidateKeyRing()`: opt-in check that runs after the host starts and keeps the host unready until Data Protection can read a key from the ring. It only reads.
- `AddDataProtectionKeyRing()`: opt-in readiness health check that re-checks the key store on every probe. By default it only reads.
- Key-ring reads are bounded to 1 MiB per XML blob, 1,000 blobs, and 16 MiB of XML in total. DTD processing is prohibited. Exceeding any limit aborts the whole key-ring load. Malformed XML within the limits is skipped.

### Install

```bash
dotnet add package Headless.DataProtection.Blobs
```

### Setup and use

```csharp
var builder = WebApplication.CreateBuilder(args);

// Resolves the registered IBlobStorage (and IBlobContainerManager, when present); register a blob provider first.
builder.Services.AddDataProtection()
    .PersistKeysToBlobStorage()
    // Opt-in: read the key ring through Data Protection after the start and stay unready until it loads a key.
    .ValidateKeyRing();

// Opt-in continuous check: re-reads the key store on every health probe.
builder.Services.AddHealthChecks().AddDataProtectionKeyRing();

// Or with an explicit storage instance and no manager. For a provisioning-requiring backend this throws at config
// time unless you acknowledge that the key container exists. See Configuration.
builder.Services.AddDataProtection().PersistKeysToBlobStorage(storageInstance, provisioning: BlobContainerProvisioning.PreProvisioned);

// Or with an explicit storage instance and container manager ('resources provision' creates the container with it)
builder.Services.AddDataProtection().PersistKeysToBlobStorage(storageInstance, containerManager);

// Or with a factory
builder.Services.AddDataProtection().PersistKeysToBlobStorage(sp => sp.GetRequiredService<IBlobStorage>());

// Or against a named/keyed blob store (resolves the keyed IBlobStorage + IBlobContainerManager)
builder.Services.AddDataProtection().PersistKeysToBlobStorage(serviceKey: "keys");

// Any overload: store the key ring in a container of its own (required on S3, whose bucket names are global)
builder.Services.AddDataProtection()
    .PersistKeysToBlobStorage(configure: options => options.ContainerName = "orders-api-prod-keys");
```

Then create the container and the first key once per environment, before the first replica starts:

```bash
dotnet MyApp.dll resources provision -k DataProtectionKeys   # or `deploy`, which also runs it
```

In a test or development host, call `await app.Services.ProvisionResourcesAsync()` on the built host instead (see [Provision as a development or test host starts](utilities.md#provision-as-a-development-or-test-host-starts)).

**Verify:** `resources verify -k DataProtectionKeys` passes, and `resources status` shows the container as `exists` (or `pre-provisioned`) with a non-zero `keys` count. Until the provision step runs, the `warmup` readiness check on `/health` stays `Unhealthy` with a message that names the key container and `resources provision -k DataProtectionKeys`.

### Configuration

`BlobStorageDataProtectionOptions` (validated at startup):

| Option | Default | Description |
| --- | --- | --- |
| `ContainerName` | `"DataProtection"` | Top-level container for the key XML blobs. Must not be empty. The storage's naming normalizer applies, so on S3 the default is the bucket `dataprotection`. |

Set it through any overload's `configure` parameter or `services.Configure<BlobStorageDataProtectionOptions>(...)`.

Set `ContainerName` per application and environment whenever the container namespace is shared. S3 bucket names are global across all AWS accounts, so the default `dataprotection` bucket almost certainly belongs to someone else: the provision step or the first write fails, or, if that bucket grants write access, the keys land in a foreign bucket. Applications that share one Azure storage account, file-system root, or Redis server also share the default container, and each one loads every other application's keys.

**The `DataProtectionKeys` resource.** Every overload registers it once, named after the container. Its operations:

| Operation | Effect |
| --- | --- |
| `provision` | Creates the container through the `IBlobContainerManager`, when one is wired. Then creates one key when the ring holds no unrevoked, unexpired key, valid for `KeyManagementOptions.NewKeyLifetime`. A rerun keeps the existing key. |
| `verify` | Fails when the manager reports the container missing, or when the container holds no key blob. One existence read and one listing. |
| `status` | `container` (`exists`, `missing`, or `pre-provisioned` when no manager is wired) and `keys` (the key-blob count). |
| `purge`, `delete` | Unsupported. Losing the keys makes every protected payload (cookies, antiforgery and signed-URL tokens) unreadable. Revoke keys through `IKeyManager` instead. |

The starting host runs `verify` as a `GateReadiness` check (see [What a starting host checks](utilities.md#what-a-starting-host-checks)). To skip it, call `services.ConfigureResourceProvisioning(o => o.StartupChecks[BlobStorageDataProtectionOptions.KeysResourceKind] = ResourceStartupCheck.None)`. When another `PersistKeysTo*` call replaces the blob repository, the resource is not offered.

**Key generation at run time.** The provision step owns the first key so replicas start read-only and no two replicas race to create it. Data Protection still generates keys itself: it rotates before a key expires, and when `AutoGenerateKeys` is `true` (the default) and it finds no usable key in a reachable store, it creates one on the first protect or at startup. That happens on a container created out of band but never provisioned, and on FileSystem and Redis, which need no container. Run `resources provision` before the first start to keep the start read-only.

**Container provisioning.** When no container manager is present and the storage reports `IBlobStorage.RequiresContainerProvisioning == true`, `PersistKeysToBlobStorage` throws `InvalidOperationException` unless you pass `provisioning: BlobContainerProvisioning.PreProvisioned` to confirm the container was created out of band (portal, CLI, infrastructure as code). The storage-instance overload throws at the call. The DI, factory, and keyed overloads throw when the options first resolve, which the host's startup checks do at start. A present manager is always wired. `PreProvisioned` never turns it off.

| Mode | When | What `resources provision` does |
| --- | --- | --- |
| Managed | A manager is registered, keyed, or passed | Creates the container, then the first key. |
| Pre-provisioned | No manager on AWS, Azure, FileSystem, SSH, or Cloudflare R2 (R2 ships no `IBlobContainerManager`, so this is its only mode) | Creates the first key only. Create the container out of band and pass `BlobContainerProvisioning.PreProvisioned`. |
| Exempt | Redis (`RequiresContainerProvisioning == false`) | Creates the first key. The storage-only overload works. |

**Tenant-scoped stores.** On a store wrapped by the blob tenancy seam (`tenancy.Blobs(b => b.ScopeByTenant())`), the key ring stays one host-level ring at the physical container root, not in the prefix of whichever tenant first touched data protection. See [Tenant-Scoped Blobs and Caches](multi-tenancy/blobs-and-caches.md#tenant-scoped-blobs-and-caches).

**Key-ring validation.** `ValidateKeyRing(Action<DataProtectionKeyRingValidationOptions>? configure = null)` registers an opt-in warm-up named `DataProtectionKeyRing` (see [Warm-up](utilities.md#warm-up)). It runs in the background after the host starts and never delays the start. It writes nothing and never generates a key, whatever `AutoGenerateKeys` says.

- It checks that the container exists through the `IBlobContainerManager`, when one is wired, then reads the keys through `IKeyManager.GetAllKeys()`. A missing container or an empty ring fails with a message naming `resources provision -k DataProtectionKeys`.
- Unlike the startup `verify`, it loads the ring the way Data Protection does, so it also catches a key blob that does not parse.
- It does not detect lost write permission. A key rotation fails then. Add `AddDataProtectionKeyRing(probeStyle: KeyRingProbeStyle.WriteProbe)` to watch for that.
- `Check` selects `KeyRingCheck.GateReadiness` (default) or `KeyRingCheck.LogOnly`. `GateReadiness` keeps the `warmup` readiness check `Unhealthy`, with a message that names the key container, the remediation, and the backend's innermost error, and retries with a jittered 1 s to 30 s back-off until it passes. The host keeps running and liveness is unaffected. `LogOnly` runs once, logs a failure at `Critical`, does not gate readiness, and does not retry. With `LogOnly`, also set the `DataProtectionKeys` startup check to `None` if a missing key ring must not gate readiness either.
- A stop request cancels the validation without logging a failure. A second `ValidateKeyRing` call registers nothing new, but its `configure` still applies.

**Key-ring health check.** The startup checks run once. They cannot see a container deleted or a permission revoked after they pass. `AddDataProtectionKeyRing(this IHealthChecksBuilder, string name = "dataprotection-keyring", HealthStatus? failureStatus = null, IEnumerable<string>? tags = null, KeyRingProbeStyle probeStyle = KeyRingProbeStyle.ContainerExistence)` re-checks on every probe:

- `KeyRingProbeStyle.ContainerExistence` (default) only reads. With an `IBlobContainerManager` wired, it checks that the container exists. Without one (pre-provisioned mode), it lists the container and reports the failure status when no key blob is in it. It does not verify write access.
- `KeyRingProbeStyle.WriteProbe` uploads and deletes the sentinel blob `startup-write-probe.xml` through the same retry path as key writes, so `Healthy` means the key ring can be persisted. Each probe writes and deletes a blob, so choose the probe interval with that in mind. Key-ring loading always ignores the sentinel.
- Statuses: `Healthy` when the probe succeeded. `Degraded` when `KeyManagementOptions.XmlRepository` is not the blob-backed repository (a wiring mistake, not an outage). `Unhealthy` (or your `failureStatus`) when the container is missing or empty, a probe call threw, or the sentinel write failed, with the exception attached.
- The check does no caching or throttling of its own.

**Write failures.** Key writes retry transient failures. A terminal write failure throws `InvalidOperationException` naming the key container and `resources provision -k DataProtectionKeys`, with the backend exception as the inner exception. A missing container is one cause: the repository never creates it.

### Runtime behavior

- Sets `KeyManagementOptions.XmlRepository` to the blob-backed repository.
- Registers the `DataProtectionKeys` provisioner source and, with the first resource registration, the startup validator and the `Resources` readiness warm-up.
- `ValidateKeyRing()` registers a warm-up and, with the first warm-up, the warm-up runner and the `warmup` readiness check.
- `AddDataProtectionKeyRing()` registers a health check named `dataprotection-keyring` by default.

---

## Headless.Api.FluentValidation

FluentValidation rules for ASP.NET Core file uploads and the reusable Headless API request contracts. The file rules are the `Headless.FluentValidation` rules read from an `IFormFile`, with the same checks, error codes, and messages.

### API and behavior

- `FileNotEmpty()`: the file has content.
- `GreaterThanOrEqualTo(bytes)` and `LessThanOrEqualTo(bytes)`: minimum and maximum file size.
- `ContentTypes(list)`: MIME type allowlist. The rule copies the list when it is built. A failure reports `g:file_unexpected_content_type` and lists the accepted types.
- `HaveSignatures(inspector, predicate)`: checks the file's magic bytes with FileSignatures and reports `g:file_unexpected_signature`. It opens a new stream through `OpenReadStream()`, asks the `IFileFormatInspector` for the format, and passes it (or `null`) to the predicate. The inspector needs a seekable stream. The rule is asynchronous, so validate with `ValidateAsync`.
- `AddHeadlessFileFormatInspector()` (`Headless.FluentValidation` namespace) registers a singleton `IFileFormatInspector` over every format FileSignatures ships. It is `TryAdd`, so an inspector you registered first, such as one limited to the formats you accept, is kept. `Headless.Api.ServiceDefaults` does not register one.
- The size and content-type rules implement `IFileSizeValidator` and `IFileContentTypeValidator`, so `Headless.OpenApi` documents a form's accepted part types and size bounds. `HaveSignatures` documents nothing.
- `PhoneNumber()`: validates `PhoneNumberRequest` country code and local subscriber number.
- `GeoCoordinate()`: validates `GeoCoordinateRequest` latitude and longitude ranges.
- `PageMetadata()`: validates `PageMetadataRequest` SEO field lengths and element counts.
- `IndexPage()`: validates an `IndexPageRequest`: `Index` zero or greater (`g:greater_than_or_equal`), `Size` greater than zero (`g:greater_than`). It sets no upper bound; add `PageSize(max)` on `Size` for your own cap. A `null` page passes.
- Error messages ship in English, formal Arabic, and Egyptian Arabic.

Validate an upload at the endpoint, where the `IFormFile` is bound. A command handled after the endpoint stores the file carries a reference to the stored content, such as a blob location, not the live upload.

### Install

```bash
dotnet add package Headless.Api.FluentValidation
```

### Setup and use

```csharp
using FileSignatures;
using FileSignatures.Formats;
using FluentValidation;
using Headless.Api;
using Headless.FluentValidation;
using Microsoft.AspNetCore.Http;

// Registers the IFileFormatInspector that HaveSignatures takes.
builder.Services.AddHeadlessFileFormatInspector();

public sealed record ProfileRequest(
    IFormFile? Avatar,
    PhoneNumberRequest? PhoneNumber,
    GeoCoordinateRequest? Location,
    PageMetadataRequest? Metadata
);

public sealed class ProfileRequestValidator : AbstractValidator<ProfileRequest>
{
    public ProfileRequestValidator(IFileFormatInspector inspector)
    {
        RuleFor(x => x.Avatar)
            .FileNotEmpty()
            .LessThanOrEqualTo(5 * 1024 * 1024) // 5MB
            .ContentTypes(["image/jpeg", "image/png"])
            .HaveSignatures(inspector, format => format is Jpeg or Png);

        RuleFor(x => x.PhoneNumber).PhoneNumber();
        RuleFor(x => x.Location).GeoCoordinate();
        RuleFor(x => x.Metadata).PageMetadata();
    }
}
```

**Verify:** in a unit test, `await new ProfileRequestValidator(inspector).ValidateAsync(request)` with a PNG renamed to `.jpg` and declared `text/plain` fails with `g:file_unexpected_content_type`.

### Configuration

No configuration. The file-validation extensions are in the `FluentValidation` namespace. The file errors and their codes are on `FluentValidatorErrors` and `FluentValidatorErrors.Codes` (namespace `Headless.FluentValidation`).

### Runtime behavior

None.

---

## Headless.Api.Identity

ASP.NET Core Identity integration. Apps that do not use ASP.NET Core Identity do not need it.

### API and behavior

- `IdentityBuilder.AddHeadlessLookupNormalizer()`: replaces Identity's upper-invariant `ILookupNormalizer` with `HeadlessLookupNormalizer`, so stored usernames and emails normalize the same way as `Headless.Text.LookupNormalizer`.
- `IdentityBuilder.AddPasswordResetTokenProvider<TUser>()`, `AddPasswordResetCodeProvider<TUser>()`, `AddEmailConfirmationTokenProvider<TUser>()`, and `AddEmailConfirmationCodeProvider<TUser>()`: register the provider and make it Identity's password-reset or email-confirmation provider. The code providers share one RFC 6238 `TotpRfc6238Generator`.
- `HeadlessIdentityErrorDescriber`, `IdentityResultExtensions`, and `IdentityErrors` (`Headless.Api.Identity`): localized `auth:` and `user:` error descriptors, grouped as `IdentityErrors.Auth` and `IdentityErrors.User`, with their codes on `IdentityErrors.Codes`.
- `ConfigureApiApplicationCookie()`: answers the Identity cookie's login and access-denied redirects with 401 and 403 instead of a redirect.
- `AddBasicSchema()` and `AddApiKey()`: register the `Basic` and `ApiKey` schemes. Each handler authenticates only credentials sent for its own scheme. Both also register `DynamicAuthenticationSchemeProvider`, which picks the API-key, Basic, or bearer scheme per request from the credentials it carries, for authenticate, challenge, and forbid, whatever name each scheme was registered under (rules under this section's Runtime behavior). Sign-in and sign-out keep the configured defaults, because none of those schemes can sign in or out.

### Design constraints

- Basic authentication validates the password through `SignInManager.CheckPasswordSignInAsync(..., lockoutOnFailure: true)`, so Identity lockout policies apply to failed Basic credentials.
- **Credential cache.** `BasicAuthenticationOptions.CredentialCacheDuration` and `ApiKeyAuthenticationSchemeOptions.CredentialCacheDuration` default to `null` (off). With a positive lifetime of at most one hour, the handler reads the user's version from a shared store on every attempt with a credential that host has cached. A matching local entry skips the credential lookup, the Basic password hash, the sign-in and lockout checks, and the claims and role queries. [Set up credential cache invalidation](identity.md#invalidate-cached-credentials).
  - A Basic cache hit skips the reset of the user's failed-attempt count, so failures from elsewhere add up toward lockout until the next full check.
  - Only successes are cached. A failed credential always runs the full check, so it still counts toward lockout.
  - Entries expire a fixed time after the request that created them. Hits do not extend them. Each scheme holds at most `CredentialCacheMaxEntries` (default 1000) in a private cache, not the application's `IMemoryCache`. The cache never holds the secret and empties on restart. Each request gets its own copy of the cached principal, so claims a request changes do not reach the next cache hit. Expiry follows the registered `TimeProvider`.
- Throw the request-limit descriptors (`IdentityErrors.Auth.RequestForgetPasswordAttemptsExceeded` and `RequestForgetPasswordCooldown`, `IdentityErrors.Auth.RequestVerifyEmailAttemptsExceeded` and `RequestVerifyEmailCooldown`) in a `TooManyRequestsException` with the time left as `retryAfter`, or pass them to `AttemptResult.ThrowIfRejected(error)`. The response is 429 with `Retry-After`. Do not throw them in a `ConflictException`: that answers 409 instead of 429.
- The `IdentityErrors` password-reset and email-verification throttling messages format durations with Humanizer in the current UI culture. The package ships `Humanizer.Core.ar`, so any Arabic request, `ar-EG` included, gets Arabic durations. Any other culture gets English unless the application references the matching `Humanizer.Core.<culture>` package.

### Install

```bash
dotnet add package Headless.Api.Identity
```

### Setup and use

```csharp
builder.Services
    .AddIdentityCore<AppUser>()
    .AddHeadlessLookupNormalizer()
    .AddPasswordResetCodeProvider<AppUser>(configureOptions: null)
    .AddEmailConfirmationCodeProvider<AppUser>(configureOptions: null);

builder.Services
    .AddAuthentication(AuthenticationConstants.Schemas.Bearer)
    .AddApiKey<AppUser, Guid, AppApiKeyStore>()
    .AddBasicSchema<AppUser, Guid>();
```

**Verify:** a request with a valid `Authorization: Basic` header reaches an endpoint that requires the `Basic` scheme, and the same endpoint answers 401 to a wrong password. An invalid `CredentialCacheDuration` fails host start.

To skip the full credential check for repeated requests, [configure a shared version store](identity.md#invalidate-cached-credentials) and set the lifetime on each scheme you want to cache.

```csharp
builder.Services
    .AddAuthentication(AuthenticationConstants.Schemas.Bearer)
    .AddApiKey<AppUser, Guid, AppApiKeyStore>(configureOptions: options =>
        options.CredentialCacheDuration = TimeSpan.FromMinutes(1))
    .AddBasicSchema<AppUser, Guid>(configureOptions: options =>
        options.CredentialCacheDuration = TimeSpan.FromMinutes(1));
```

API keys are read from the configured header. Query-string keys are routed and accepted only when `ApiKeyAuthenticationSchemeOptions.AllowApiKeyInQueryString` is `true`. Both options classes implement `IHttpCredentialSchemeOptions`, so `Headless.OpenApi` publishes each registered scheme: an `apiKey` header scheme named after the scheme, an `apiKey` query scheme (`{scheme}Query`) while the query fallback is on, and an HTTP `basic` scheme for `AddBasicSchema()`.

### Runtime behavior

- `AddHeadless()` registers none of these services.
- `AddHeadlessLookupNormalizer()` removes any earlier `ILookupNormalizer` registration, so it wins before or after `AddIdentityCore`.
- `AddApiKey()` and `AddBasicSchema()` set `IdentityOptions.ClaimsIdentity.UserIdClaimType` to `user_id` (`UserClaimTypes.UserId`) and `RoleClaimType` to `role` (`UserClaimTypes.Roles`), so a Basic or API-key principal carries the user ID and roles that `ICurrentUser` reads (idempotency scoping, permission grants, audit actor). They replace only Identity's defaults. A claim type you set explicitly is kept in either order, and then `ICurrentUser` does not see that claim. The setting is global to Identity, so cookie sign-ins through the same `SignInManager` carry the same claim types.
- `AddApiKey()` and `AddBasicSchema()` validate their scheme's options at start: a negative or over-one-hour `CredentialCacheDuration`, a positive one without `AddCredentialCacheInvalidation`, or a `CredentialCacheMaxEntries` below 1, fails the host. They register `TimeProvider.System` when no `TimeProvider` is registered.
- `AddApiKey()` and `AddBasicSchema()` replace ASP.NET Core's `AuthenticationSchemeProvider` with `DynamicAuthenticationSchemeProvider` and register `IHttpContextAccessor`. A scheme provider you registered yourself is kept, in either order. A host that uses only a bearer scheme keeps ASP.NET Core's provider and selects the scheme through `AddAuthentication(defaultScheme)`.
- `DynamicAuthenticationSchemeProvider` selects a scheme by the handler it was registered with, so a custom name works like the canonical one:
  - An API key in the header (or, when that scheme allows it, the query parameter) of an `AddApiKey()` scheme selects that scheme. Each scheme matches its own `ApiKeyHeaderName` and `ApiKeyParamName`, so `AddApiKey("PartnerKey", configureOptions: o => o.ApiKeyHeaderName = "X-Partner-Key")` beside the default `ApiKey` scheme routes each header to its own scheme. This check runs first.
  - `Authorization: Basic …` selects the `AddBasicSchema()` scheme.
  - Any other `Authorization` header selects the scheme named `Bearer`, or else a scheme registered with ASP.NET Core's `JwtBearerHandler` (`AddJwtBearer("PartnerJwt")`). Another bearer handler is selected only under the name `Bearer`, or through `AddAuthentication(defaultScheme)`.
  - A scheme under a canonical name (`ApiKey`, `Basic`, `Bearer`) is selected whatever its handler.
  - When several schemes of one kind match, the canonical name wins. Without it the provider picks none and the configured default scheme applies.
- The Basic handler's ticket carries the name the scheme was registered under: `AddBasicSchema("partner-basic")` issues `partner-basic` tickets.

## Headless.Api.MinimalApi

ASP.NET Core Minimal API integration: JSON configuration, mediator dispatch, `ApiResult` responses with complete OpenAPI metadata, FluentValidation filters, and entity-tag concurrency.

### API and behavior

- `ConfigureHeadlessMinimalApi()`: applies the Headless JSON conventions to Minimal API `JsonOptions`, indented in Development and Test. It also binds an enum outside the body by the host's `EnumNaming`, when it has one, and refuses a content type only after authorization. See [the 415 order](#standard-middleware-order). Exception handling comes from `AddHeadlessProblemDetails()`, and validation is per endpoint or per group.
- `ApiResult<T>.ToHttpResult()`, `ApiResult.ToHttpResult()`, and `ApiResult<T>.ToCreatedHttpResult(value => location)`: on success, 200 with the value, 204, or 201 with a `Location` field. On failure, the error's problem-details response. They return `ApiResultHttpResult<T>`, `ApiResultHttpResult`, and `ApiResultCreatedHttpResult<T>`, which publish only the success type to OpenAPI. `Headless.OpenApi` documents the error responses on every operation. See [openapi.md](openapi.md#headlessopenapi).
  - The problem body is built when the result executes, from the request's `IProblemDetailsCreator`, so the endpoint never injects the creator.
  - `ApiResultError.ToHttpResult(httpContext)` returns a plain `ProblemHttpResult` for your own `Results<...>` union.
  - A custom error's `Metadata` reaches the body as its descriptor's `params` (`errors[].params` for the default 409, `error.params` for a mapped status), never as top-level extensions.
  - Before it executes, a result reports `IStatusCodeHttpResult.StatusCode` for the framework's errors only. An application error reports `null`, because only the request's mappings know its status.
- `ApiResult<T>.ToAcceptedHttpResult()`, `ToAcceptedHttpResult(value => location)`, `ApiResult.ToAcceptedHttpResult()`, and `ToAcceptedHttpResult(location)`: 202 Accepted for work that continues after the response, such as an enqueued job. The valued form writes the value, and the unit form writes no body. The `location` overloads add a `Location` field. They return `ApiResultAcceptedHttpResult<T>` and `ApiResultAcceptedHttpResult`, which publish only the 202 response to OpenAPI. On failure they answer the error's problem with no `Location`, and the location callback never runs.
- `ISender.DispatchAsync(message, ct)`, `ISender.DispatchCreatedAsync(message, value => location, ct)`, and `ISender.DispatchAcceptedAsync(message, ct)` or `DispatchAcceptedAsync(message, location, ct)`: send a `Mediator` `IRequest`, `ICommand`, or `IQuery` (`DispatchAsync` only for queries) whose handler returns `ApiResult` or `ApiResult<T>`, and return the matching result type. A `null` message answers 400 without reaching the mediator.
- `MapGetRequest`, `MapDeleteRequest`, `MapPostRequest`, `MapPutRequest`, and `MapPatchRequest` (for `IRequest`), `MapGetQuery` and `MapPostQuery` (for `IQuery`), and `MapDeleteCommand`, `MapPostCommand`, `MapPutCommand`, and `MapPatchCommand` (for `ICommand`): map a route whose whole handler is bind, dispatch, respond. `MapPostRequestFromParameters`, `MapPutRequestFromParameters`, `MapPatchRequestFromParameters`, and their `Command` siblings bind a write from the route, the query string, and one body member. `<TMessage, TResponse>` returns 200 with the value. `<TMessage>` returns 204. The `MapPost*<TMessage, TResponse>(pattern, value => location)` overloads return 201. The message's handler may return `ApiResult<TResponse>` or `ApiResult`, or the plain `TResponse` or Mediator `Unit`: the same call maps either, because the compiler picks the overload whose constraint the message's response type meets. A plain handler reports a failure by throwing, and the Headless exception handler writes the problem response.
- `MapGetLocaleValues<TEnum>(pattern)`: maps a GET route that reads `IEnumLocaleAccessor`, returns 200 OK with `CollectionEnvelope<EnumLocale<TEnum>>` (`{ "items": [...] }`), and applies `VaryByAcceptLanguage()` so shared caches vary by `Accept-Language`.
- `.ValidateArguments()` on a route group or endpoint: validates each handler argument that has a registered `IValidator<T>`. `.Validate<T>()` on one endpoint: validates one argument type with `MinimalApiValidatorFilter<T>`. Both answer 422. `.Validate<T>()` also answers 400 when the argument is missing. `Headless.OpenApi` documents the 400 on every operation that binds a value and the 422 on every operation.
- `.RejectEnumNumbers()` on a route group or endpoint: answers 400 `g:invalid_parameter_value` naming the value when an enum arrives as a number in a route, query, header, or form value. `MapApiSurface(...)` applies it to every surface endpoint.
- `.WithoutStandardProblemResponses()` and `.WithStandardProblemResponses()` on a route group, endpoint, or `MapApiSurface(...)`: leave the 404, 409, and 422 problem responses out of the OpenAPI document, or put them back. The innermost setting wins.
- `app.MapApiSurface(name)`: maps a surface's route group with its prefix, authorization, tenancy, and OpenAPI tag defaults.
- `.RunToCompletion()` on a route group or endpoint: lets the handler finish after the client disconnects. Its `CancellationToken` and `HttpContext.RequestAborted` are never cancelled once the arguments are bound.
- `.TreatBlankFormValuesAsMissing()` on a route group or endpoint: treats a form field sent empty or as white space as not sent, so an optional member binds `null` and a required one answers 400.
- `.WithEntityTag()` on a route group or endpoint, and `.RequireIfMatch()`: entity-tag concurrency filters. An endpoint that carries `RequireIfMatchAttribute` as metadata instead, through `.WithMetadata(new RequireIfMatchAttribute())`, its route group, or the attribute on the handler method, gets the same `If-Match` check once `AddHeadlessMinimalApiEntityTagConcurrency()` is registered. Combining both on one endpoint checks the request once.
- The extensions and result types are in the `Headless.Api` namespace. Import `Headless.Api` and `Headless.Primitives` (for `ApiResult`). Do not write a local bridge.

### Design constraints

- **The `ISender.Dispatch*Async` helpers require `ApiResult` or `ApiResult<T>`.** In your own handler, send a `Mediator` message that returns a plain value with `sender.Send(...)` and return `TypedResults.Ok(value)`, or map the route with a `Map*` helper.
- **The `Map*` helpers answer what the plain handler returned.** A `null` value answers 200 with no body. They never turn a value into an error, so a missing entity throws `EntityNotFoundException` rather than returning `null`. The location callback of a 201 route receives the value as the handler returned it. Naming `ApiResult<T>` or `ApiResult` as the `TResponse` of a plain call throws `InvalidOperationException` when the route is mapped: name `T` instead.
- **No envelope-specific dispatch.** A handler that returns `ApiResult<DataEnvelope<T>>`, `ApiResult<CollectionEnvelope<T>>`, or `ApiResult<MessageEnvelope>` gets that envelope as the 200 body and the OpenAPI schema.
- **The `Map*Request`, `Map*Query`, and `Map*Command` helpers bind the whole message from one source.** GET and DELETE use `[AsParameters]` (route values and the query string). POST, PUT, and PATCH use the JSON body, so a route value in the pattern never reaches the message.
- **The `FromParameters` helpers bind a write like a GET, plus one body member.** For `RenameOrder(Guid Id, RenameOrderBody Body)` on `PUT /orders/{id}`, `Id` comes from the route and `Body` is the JSON body. A missing, empty, or `null` body answers 400 unless the member is nullable. A message with no complex member reads no body, so it suits `POST /orders/{id}/archive`. Mark an array that comes from the query string `[FromQuery]`, because on a write ASP.NET Core reads an unmarked array from the body. Two complex members fail when the app builds its endpoints.
- **`RunToCompletion()` stops at the handler.** Reading the request body still stops when the client disconnects, and the handler does not run then. A request timeout has no effect once the handler runs, so give a call that can hang its own timeout. Take the `CancellationToken` as a handler parameter: one held inside an `[AsParameters]` type throws `InvalidOperationException` when the app builds its endpoints. `MapControllers().RunToCompletion()` covers every MVC action. For one action, pass `CancellationToken.None` to the calls that must finish.
- **`TreatBlankFormValuesAsMissing()` cannot tell a cleared field from an absent one.** Leave it off where a client clears a value by sending it empty. An item of a collection whose fields are all blank stays as it was sent, because ASP.NET Core reads a collection up to its first missing index. A blank constructor parameter of a form type answers 400 even when it is nullable or has a default, because ASP.NET Core requires every one: declare the optional fields of a positional record as properties (`record Profile(string Name) { public string? Nickname { get; init; } }`). Without the convention, a form in which no field matches a form parameter passes `null` to the handler, even when the parameter is non-nullable. With it, that request answers 400. An endpoint that reads `HttpRequest.Form` or the body itself is left alone.
- **A failed result's `Value` is `null`.** The problem body exists only once the result executes against a request. To assert a failure's body in a test, execute the result or call `ApiResultError.ToHttpResult(httpContext)`.
- **`ValidateArguments()` decides once per endpoint, when endpoints are built.** It keeps the handler parameters whose type has an `IValidator<T>` registration. An endpoint with none gets no filter. A validator registered after the endpoints are built is not seen. Do not also apply `.Validate<T>()` for the same argument, or its validators run twice.
- **An enum naming binds parameters by the host's spelling.** With [`AddHeadlessEnumNaming(...)`](serialization.md#enum-naming), a plain enum parameter from the route, query, headers, or form binds the text a JSON body accepts, and an unknown name or a number answers 400 `g:invalid_parameter_value`, with no call on the endpoint. The handler sees the member name, not the client's text, in `HttpContext.Request.Query`, route values, headers, and form for that parameter.
- **Without an enum naming, `RejectEnumNumbers()` refuses only enum numbers.** Outside the body, ASP.NET Core binds an enum member name exactly as declared, answers its own generic 400 for anything else (other casing, an unknown name, a `[JsonStringEnumMemberName]` alias), and also binds a number. The convention refuses a value whose text, or any comma-separated part of a `[Flags]` value, starts with a digit or a sign. It checks route, query, and header values, a simple `[FromForm]` enum, the direct enum members of a `[FromForm]` type, and the members of an `[AsParameters]` type. An enum nested deeper in a form type is left to ASP.NET Core, which binds a number there. An endpoint with no enum parameter runs unchanged, and applying it twice has no further effect. Other bad simple values (`?page=abc`) and empty values get ASP.NET Core's generic bad-request. The Headless web preset writes enums by member name, so a value a client copies from a response or the OpenAPI document binds as it is. Do not alias an enum you bind from a route, query, header, or form value. Rename the member instead, because an alias binds only from the body.
- **Validate a mediator request in one place.** With `AddMediatorValidationRequestBehavior()` registered (see [mediator.md](mediator.md)), the validators of a request that a `Map*Request` route or `DispatchAsync` sends run twice: once in the `ValidateArguments()` filter, which answers 422, and again in the mediator, which throws `ValidationException`. An MVC action under `AddHeadlessMvcArgumentValidation()` does the same. An async validator that queries a database doubles its I/O. Pick one. Validate in the mediator when requests also come from message consumers or jobs, and leave HTTP validation off. Otherwise leave the mediator behavior unregistered and validate at the endpoint. Both answer the same 422. The framework does not detect the overlap.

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
orders.MapGetQuery<GetOrderLines, IReadOnlyList<OrderLineView>>("/{id:guid}/lines");

// Id binds from the route and Body from the JSON body.
orders.MapPutRequestFromParameters<RenameOrder>("/{id:guid}");

// A write with only a route value reads no body, and finishes even when the client disconnects.
orders.MapPostRequestFromParameters<ArchiveOrder>("/{id:guid}/archive").RunToCompletion();

// Without the mediator, return the ApiResult directly.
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
// CreateNotesAsync inserts, never upserts, and throws PreconditionFailedException (412) when the notes already exist.
app.MapPut(
    "/orders/{id:guid}/notes",
    async (Guid id, UpdateOrder request, IIfMatchContext ifMatch, IOrderService service, CancellationToken ct) =>
        ifMatch.IsCreateOnly
            ? await service.CreateNotesAsync(id, request, ct)
            : await service.UpdateNotesAsync(id, request, ifMatch.GetRequiredEntityTag(), ct)
).RequireIfMatch(allowCreateOnly: true);

app.Run();

public sealed record GetOrder(Guid Id) : IRequest<ApiResult<OrderView>>;

public sealed record CreateOrder(string Name) : IRequest<ApiResult<OrderView>>;

public sealed record DeleteOrder(Guid Id) : IRequest<ApiResult>;

public sealed record GetOrderLines(Guid Id) : IQuery<IReadOnlyList<OrderLineView>>;

public sealed record RenameOrderBody(string Name);

public sealed record RenameOrder(Guid Id, RenameOrderBody Body) : IRequest<ApiResult>;

public sealed record ArchiveOrder(Guid Id) : IRequest<ApiResult>;
```

**Verify:** `POST /orders` with an invalid body answers 422 with `errors`, `GET /orders/{id}` answers with an `ETag` header, `PUT /orders/{id}` with an empty body answers 400, and `PUT /orders/{id}/lines` without `If-Match` answers 428 with `g:if_match_required`.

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

- Endpoint tenancy choices override surface defaults. Authorization policies add up, and `AllowAnonymous` bypasses them. `RequireTenant` metadata needs the policy and services described under [API surfaces](#api-surfaces-1) in `Headless.Api`.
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
- An `ApiResult` result type publishes its success response to OpenAPI with no `.Produces(...)` call. The error responses come from `Headless.OpenApi`, so no endpoint needs `.ProducesProblem(...)` for 404, 409, or 422.
- Single-error results (`UnauthorizedError`, `ForbiddenError`, `PreconditionFailedError`, `TooManyRequestsError`, `ServiceUnavailableError`, and custom mapped errors) write their descriptor's localized description (after `IErrorDescriptionLocalizer`) as the problem `detail`. Returning `NotFoundError`, `UnauthorizedError`, `ForbiddenError`, `ConflictError`, `PreconditionFailedError`, `ValidationError`, `TooManyRequestsError`, or `ServiceUnavailableError` produces the same status, body, and response headers (`Retry-After`, `Cache-Control: no-store`) as throwing `EntityNotFoundException`, `UnauthorizedException`, `ForbiddenException`, `ConflictException`, `PreconditionFailedException`, FluentValidation `ValidationException`, `TooManyRequestsException`, or `ServiceUnavailableException`. MVC `ToActionResult` shares the mapping.
- An empty body on a `Map{Post,Put,Patch}Request` route, or a JSON `null`, answers a 400 problem before the mediator runs. A body that is not valid JSON gets ASP.NET Core's bare 400, which `UseStatusCodesRewriter()` turns into a problem.
- `ValidateArguments()` runs every validator of every validated argument in turn, each with its own validation context, and returns all failures as one 422. An optional argument the request omitted is skipped.
- The entity-tag filters write an `ETag` for a successful `IHasEntityTag` result, or for a `DataEnvelope<T>`, `ValueEnvelope<T>`, or `OperationsDataEnvelope<T>` whose value implements `IHasEntityTag`. They reject a missing or invalid `If-Match` before the handler runs, with the responses listed under [ETag concurrency](#etag-concurrency).
- On an endpoint that carries `RequireIfMatchAttribute` only as metadata, the `If-Match` check runs after the authorization middleware and before the handler's arguments bind, so a request that also has a malformed body answers 428 rather than 400. `.RequireIfMatch()` checks after binding, as endpoint filters do.

---

## Headless.Api.Mvc

ASP.NET Core MVC integration: controllers, filters, JSON configuration, and URL canonicalization.

### API and behavior

- `ApiControllerBase`: base controller with common helpers, including `OkCollection<T>(items)` (wraps a collection in `CollectionEnvelope<T>` as `{ "items": [...] }`), `LocaleValuesEnvelope<T>()` (returns `CollectionEnvelope<EnumLocale<T>>`), and `LocaleValues<T>()` (returns a raw `EnumLocale<T>[]`).
- `BlockInEnvironmentAttribute` and `RequireEnvironmentAttribute`: answer 404 outside their environment, and `Headless.OpenApi` leaves the action out of documents generated there.
- `UseRedirectToCanonicalUrl()`: URL canonicalization (`RedirectToCanonicalUrlRule`). See [URL Canonicalization](#url-canonicalization).
- Preconfigured JSON and MVC options.
- **Enum binding.** With an [enum naming](serialization.md#enum-naming), an enum outside the body binds the text a JSON body accepts. Without one, an enum bound from a route, query, header, or form value binds by member name in any casing (`?status=Active`, `active`), and as comma-separated names for `[Flags]`. A value with a numeric part (`1`, `-1`, `Read,2`) or an unknown name is a binding failure. A `[JsonStringEnumMemberName]` alias binds only from the body. An explicit `[ModelBinder]` on the parameter still wins.
- **Binding failures.** Under `[ApiController]`, a value that cannot be bound answers 400 before the action runs: `g:invalid_parameter_value` naming the first failing route, query, header, or form value, or the plain bad-request problem for a missing or unreadable body. Headless removes MVC's validator providers, so model state holds only binding failures. A controller without `[ApiController]` gets ASP.NET Core's default behavior.
- **Argument validation (opt-in).** `services.AddHeadlessMvcArgumentValidation()` validates every action argument whose type has a registered `IValidator<T>` before the action runs, and answers all failures as one 422. `ConfigureHeadlessMvc()` does not add it. A request whose binding failed is not validated: under `[ApiController]` it already answered 400, and without it the action receives the model state as ASP.NET Core leaves it. Leave it off when actions send their arguments through a mediator registered with `AddMediatorValidationRequestBehavior()`, or every validator runs twice.
- An `ObjectResult` carrying a Headless problem runs `ProblemDetailsOptions.CustomizeProblemDetails` once before serialization.
- **`ApiResult` bridge.** `ApiResult<T>.ToActionResult(...)` and `ApiResult.ToActionResult(...)` map expected failures to the same problems as the equivalent exceptions, returning `ApiActionResult<T>` and `ApiActionResult`. `ToCreatedActionResult(controller, creator, value => location)` answers 201 with the value and a `Location` field (`ApiCreatedActionResult<T>`). `ToAcceptedActionResult(controller, creator)` answers 202, with the value for `ApiResult<T>` and no body for `ApiResult` (`ApiAcceptedActionResult<T>` and `ApiAcceptedActionResult`). Each has an overload that adds `Location`.
  - An action that declares one of these as its return type (`Task<ApiActionResult<Order>>`) publishes 200 with `T`, or a bodyless 204, to OpenAPI with no `[ProducesResponseType]` attributes. `Headless.OpenApi` documents the error responses.
  - MVC converts the result to the controller helper's result (`OkObjectResult`, `NotFoundObjectResult`) before result filters run. `Result` exposes it to tests.
  - `ApiResultError.ToActionResult(...)` returns a plain `ActionResult` and publishes nothing.
- Opt-in strong `ETag` responses and `If-Match` validation.
- `[VaryByAcceptLanguage]`: adds `Accept-Language` to the `Vary` header of the action's or controller's responses. See [Vary on the request language](#vary-on-the-request-language).

### Install

```bash
dotnet add package Headless.Api.Mvc
```

### Setup and use

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.AddHeadless().ConfigureHeadlessMvc();
builder.Services.AddControllers();
builder.Services.AddHeadlessMvcEntityTagConcurrency();

// This app validates at the action and does not register AddMediatorValidationRequestBehavior(); an app that does
// should leave this out, or each request's validators run twice.
builder.Services.AddHeadlessMvcArgumentValidation();

var app = builder.Build();

app.UseHeadless();
app.MapHeadlessEndpoints();
app.MapControllers();
app.Run();
```

**Verify:** an action argument that fails its validator answers 422 with `errors`, and `?status=1` for an enum parameter answers 400 with `g:invalid_parameter_value`.

#### Controller Example

```csharp
[ApiController]
[Route("api/[controller]")]
public sealed class OrdersController(IOrderService service, IProblemDetailsCreator problems) : ControllerBase
{
    [HttpGet("{id:int}")]
    public async Task<ApiActionResult<Order>> GetAsync(int id, CancellationToken ct)
    {
        var result = await service.GetAsync(id, ct).ConfigureAwait(false);
        return result.ToActionResult(this, problems);
    }
}
```

#### ETag concurrency

`AddHeadlessMvcEntityTagConcurrency()` writes an `ETag` for a successful `ObjectResult` whose value implements `IHasEntityTag`. A `DataEnvelope<T>`, `ValueEnvelope<T>`, or `OperationsDataEnvelope<T>` sends the `ETag` of the value it wraps, and sends none when that value is not tagged. Add `[RequireIfMatch]` to write actions, or attach it to many actions with a `MapControllers().WithMetadata(new RequireIfMatchAttribute())` convention. The filter accepts exactly one strong tag and exposes it through the scoped `IIfMatchContext`. Read it with `ifMatch.GetRequiredEntityTag()`.

On Minimal APIs, `.RequireIfMatch()` and `RequireIfMatchAttribute` carried as metadata (`.WithMetadata(new RequireIfMatchAttribute())`, a route group's metadata, or `[RequireIfMatch]` on the handler) enforce the same check, once `AddHeadlessMinimalApiEntityTagConcurrency()` is registered.

Both entity-tag setups register `IProblemDetailsCreator` themselves, so an app without `AddHeadlessProblemDetails()` still answers a missing or invalid `If-Match` with the 428 and 400 problems below, in the same body. The rows that come from a thrown exception (`GetRequiredEntityTag()`, `GetRequiredUInt32()`, `PreconditionFailedException`, `VersionMismatchException`, and `DbUpdateConcurrencyException`) need the exception handler: register `AddHeadlessProblemDetails()` and call `UseExceptionHandler()`, or use `AddHeadless()` and `UseHeadless()`.

To let a write create the resource only when none exists, use `[RequireIfMatch(AllowCreateOnly = true)]` (Minimal APIs: `.RequireIfMatch(allowCreateOnly: true)`). The most specific requirement decides: an action's attribute over its controller's, and either over a `MapControllers()` convention, so one action can opt in under a stricter controller attribute or a blanket convention. On a Minimal API endpoint, the last `RequireIfMatch(...)` call decides. A request with `If-None-Match: *` and no `If-Match` then reaches the handler with `IIfMatchContext.IsCreateOnly` set to `true` and no tag.

When `IsCreateOnly` is `true` and the resource already exists, throw `PreconditionFailedException` instead of replacing the resource. The exception handler answers it with 412 `g:precondition_failed`. Create the resource with an insert the store refuses on a duplicate key, never an upsert: two concurrent create-only requests can both pass an existence check, and an upsert lets the second silently replace the first. The losing insert answers 409 `g:unique_violation`. To answer it with 412 as well, catch the duplicate on the resource's own key and throw `PreconditionFailedException`. Do not throw `ConflictException` here: a 409 tells the client a business rule failed, not that its precondition did.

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
| `VersionMismatchException` on a request that sent an accepted `If-Match` tag (for example a stale `SetVersionedAsync` save) | 412 `g:precondition_failed` |
| `VersionMismatchException` on a request without an accepted `If-Match` tag | 409 with the exception's `errors` (such as `g:setting_version_mismatch`, `g:feature_version_mismatch`, or `g:permission_version_mismatch`) |

A 412 for `DbUpdateConcurrencyException` or `VersionMismatchException` means only that the request carried an accepted `If-Match` tag and the save lost a concurrency check. When one save writes several rows, a conflict on a row the tag does not guard also answers 412.

To check the tag's representation after it is parsed, pass `AddHeadlessMvcEntityTagConcurrency(options => ...)`. For PostgreSQL `xmin`, set `options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)`. The same option exists for Minimal APIs. Then read the version in the handler with `ifMatch.GetRequiredUInt32()`; without the validator, the same call still answers a non-numeric tag with 400 `g:if_match_invalid`, only after the handler starts.

`EntityTag` is an HTTP representation value, independent of persistence. Keep database concurrency versions provider-native (`uint` for PostgreSQL `xmin`, `byte[]` for SQL Server `rowversion`) and convert them with `EntityTag.FromUInt32(...)` or `EntityTag.FromBytes(...)` at the response boundary.

#### URL Canonicalization

`RedirectToCanonicalUrlRule` answers a non-canonical GET with a 301 to one canonical URL: a trailing slash appended or stripped per `RouteOptions.AppendTrailingSlash`, and the path and query string lowercased per `RouteOptions.LowercaseUrls`. `ConfigureHeadlessDefaultApi()` sets those to `false` and `true`.

Register it after `UseRouting()`:

```csharp
app.UseRouting();
app.UseRedirectToCanonicalUrl(); // or: UseRedirectToCanonicalUrl(appendTrailingSlash: false, lowercaseUrls: true)
```

**Verify:** with an `/orders` route mapped, `GET /Orders/` answers 301 to `/orders`.

Two attributes opt an endpoint out. Both are read from endpoint metadata, which exists only after routing matched the request:

- `[NoTrailingSlash]`: stops the rule from appending a trailing slash. The same attribute is a resource filter that answers 404 to trailing-slash requests.
- `[NoLowercaseQueryString]`: keeps query-string casing for case-sensitive tokens such as OAuth `state` and `code` values or signed URLs.

A request with no routed endpoint is left unchanged. Registered before `UseRouting()`, the rule canonicalizes nothing, rather than redirect past an opt-out it cannot see, and logs `HEADLESS_CANONICAL_URL_ENDPOINT_UNAVAILABLE` once.

### Configuration

#### API surfaces

Register `AddHeadlessMvcApiSurfaces()` with `AddControllers()` and `AddHeadlessApiSurface(...)`, and mark controllers with `[ApiSurface("portal")]`. The convention adds the surface's prefix, named authorization policy, and tenancy defaults to their actions.

- Controller and action tenancy metadata wins over surface defaults. Authorization policies add up, and `[AllowAnonymous]` bypasses them. `RequireTenant` metadata needs the policy and services described under [API surfaces](#api-surfaces-1) in `Headless.Api`.
- An unknown surface name fails MVC model construction.
- A controller with a configured prefix must use relative controller and action routes. Absolute templates are rejected, because they escape the prefix.
- Existing `ApiExplorerSettings.GroupName` values are kept for versioning. Calling `AddHeadlessMvcApiSurfaces()` twice adds one convention.

Other MVC features need no configuration.

### Runtime behavior

- Configures `MvcOptions` and `JsonOptions` for controllers.
- Adds a result filter that applies problem-details customization to Headless-generated MVC object results.
- `AddHeadlessMvcApiSurfaces` applies surface defaults during model construction.
- When opted in, writes `ETag` headers for `IHasEntityTag` responses.

---

## Headless.Api.UserAgent

The DeviceDetector.NET-backed `IUserAgentParser`. DeviceDetector.NET ships a large regex database, so it has its own package.

### Install

```bash
dotnet add package Headless.Api.UserAgent
```

### Setup and use

```csharp
builder.AddHeadless();
builder.Services.AddHeadlessUserAgentParser(builder.Configuration.GetSection("UserAgent"));
```

**Verify:** for a request from a desktop Chrome browser, `IWebClientInfoProvider.DeviceInfo` returns a summary such as `"Windows Chrome"` instead of `null`. Invalid options fail startup.

`AddHeadlessUserAgentParser()` has parameterless (binds `Headless:Api:UserAgent` / `UserAgentParserOptions.SectionPath` when `IConfiguration` is registered, or uses defaults), `IConfiguration`, `Action<UserAgentParserOptions>`, and `Action<UserAgentParserOptions, IServiceProvider>` overloads. `Headless.Api.UserAgent` ships a generated `ConfigurationSchema.json`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

### Configuration

`UserAgentParserOptions` (validated at startup):

| Option | Default | Description |
| --- | --- | --- |
| `MaxEntries` | 1,000 | Parsed agents kept in the parser's own cache. |
| `SlidingExpiration` | 6 hours | Sliding lifetime of a cached parse. |
| `Duration` | 24 hours | Absolute lifetime of a cached parse. |
| `MaxUserAgentLength` | 512 | Longer values are cut before parsing and caching. `UserAgentInfo.UserAgent` reports the cut value. |

### Runtime behavior

- `IUserAgentParser.Parse(userAgent)` returns a `UserAgentInfo?` with `IsBot`, a coarse `DeviceType` (`Desktop`, `Phone`, `Tablet`, `Bot`, and others), device brand and model, OS name, version, and platform, client name, version, type, and engine, and bot name and category. Unidentified fields are `null`, never `""`.
- `GetDeviceInfo(userAgent)` returns `UserAgentInfo.Summary`, the `"Windows Chrome"` string behind `IWebClientInfoProvider.DeviceInfo`. Call `Parse` when you need a single field instead of splitting the summary.
- Both return `null` for a blank agent or one nothing could be identified from, and both share one cached parse. Unidentifiable agents are cached too.
- The parser uses its own bounded cache, never the application's `IMemoryCache`, and disposes it with the singleton.
- A User-Agent is self-reported and easy to forge. Use it for diagnostics, session display, and analytics, never as an authorization input.
- Store `DeviceType` by name, not by number, so new members do not need a row rewrite.
- To stub device detection in tests, substitute `IUserAgentParser`.
- Replaces any registered `IUserAgentParser`, including the identify-nothing fallback that `AddHeadless()` registers, whichever call runs first.
