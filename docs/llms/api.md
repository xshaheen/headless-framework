---
domain: API & Web
packages: Api.Abstractions, Api, Api.ServiceDefaults, Api.FluentValidation, Api.UserAgent
---

# API & Web

> ASP.NET Core API infrastructure: service registration, middleware, problem details, validation, logging, and endpoint integration for Minimal API.

## Orientation

Start every new Headless API with `Headless.Api.ServiceDefaults`. It brings in `Headless.Api` and has three entry points:

- `builder.AddHeadless()` registers compression, health checks, problem details, validation, JSON defaults, OpenTelemetry, OpenAPI, service discovery, and HttpClient resilience.
- `app.UseHeadless()` applies the edge of the middleware pipeline in a fixed order.
- `app.MapHeadlessEndpoints()` maps `/health`, `/alive`, the OpenAPI JSON documents, and static assets.

Reference `Headless.Api` alone only when you compose your own pipeline from primitives such as `AddHeadlessProblemDetails()`, `AddHeadlessAntiforgery()`, or `AddHeadlessApiResponseCompression()`.

Write endpoints as **Minimal APIs**: add `Headless.Api.MinimalApi` and call `ConfigureHeadlessMinimalApi()`. It adds mediator dispatch (`MapPost<TRequest>(pattern)`), `Result<T>` responses with complete OpenAPI metadata, and group-level validation. A class that implements `IEndpointGroup` holds a set of endpoints, and one `app.MapEndpoints()` call maps every group of the modules you added. See [Endpoint groups](api/minimal-api.md#endpoint-groups).

No package adds features to MVC controllers. Controllers registered with ASP.NET Core's `AddControllers()` still run behind `UseHeadless()`, with its problem details for thrown errors. To move one, see [Moving from MVC to Minimal API](api/minimal-api.md#moving-from-mvc-to-minimal-api).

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
- Branch on a problem's `error.code`, `title`, or `type`, never on `detail` or `error.message`: those are localized. Call a generated `*Errors` catalog method per response, never cache its result in a `static`. See [What clients branch on, and what is localized](api/errors-and-localization.md#what-clients-branch-on-and-what-is-localized).
- Mark an endpoint whose body follows the request culture with `.VaryByAcceptLanguage()` (an endpoint, a route group, or `MapControllers()`). Do not add `Accept-Language` by assigning `Response.Headers.Vary` or with `[ResponseCache(VaryByHeader = ...)]`: both replace the names already listed. See [Vary on the request language](api/errors-and-localization.md#vary-on-the-request-language).
- Write a CORS policy in code with ASP.NET Core's `AddCors`, or bind it from configuration with `services.AddHeadlessCors(configuration.GetSection("Cors"))`. Never combine `SetIsOriginAllowed(_ => true)` with `AllowCredentials()`: that reflects every origin and hands it the user's session. Approve origins known only at request time (tenant custom domains) through an `ICorsOriginSource`. See [CORS](api/cors.md#cors).
- Use `AddHeadlessAllowAnyCors()` in Development only. It never allows credentials and fails startup outside Development unless `AllowAnyOriginOutsideDevelopment` is set for a deliberately public API.
- Do not treat CORS as protection from non-browser callers. Native mobile clients send no `Origin` header, so no policy applies to them.
- For tenant-aware HTTP apps, configure `builder.AddHeadlessTenancy(tenancy => tenancy.Http(http => http.ResolveFromClaims()))` and place `app.UseHeadlessTenancy()` after `UseRouting()` and `UseAuthentication()`, and before `UseAuthorization()`. Put `TenantRequirement` in `DefaultPolicy` or `FallbackPolicy`: the startup check ignores named policies. See [multi-tenancy.md](multi-tenancy/http.md#http-setup).
- For identifier-based (pre-authentication) tenant resolution, place `app.UseHeadlessTenantCatalogResolution()` after `UseRouting()` and before `UseAuthentication()`, with `UseForwardedHeaders()` (behind a proxy), host filtering, and `UseCors()` ahead of it. Register the host source before a header source where hostnames carry perimeter controls. See [multi-tenancy.md](multi-tenancy/catalog.md#tenant-catalog).
- For response replay, register `services.AddHeadlessIdempotency(...)` with a provider and `services.AddHeadlessHttpIdempotency(...)`, then place `app.UseHeadlessHttpIdempotency()` after `UseAuthorization()` and `UseHeadlessTenancy()`, so a request that fails authentication or authorization never admits a key. Keep response compression outside it (`UseHeadless()` already does). Change the key header only globally through `AddHeadlessHttpIdempotency(o => o.HeaderName = ...)`: a per-endpoint `HeaderName` set through `.WithIdempotency()` is ignored.
- `Basic` and `ApiKey` handlers authenticate only credentials sent for their own scheme. A cookie or bearer principal does not satisfy an endpoint that requires `Basic` or `ApiKey`. Query-string API keys work only with `AllowApiKeyInQueryString = true`.
- `AddHeadless()` registers neither `IFieldEncryptor` nor `IBlindIndexer`. An app that encrypts values, including encrypted `Headless.Settings` definitions, calls `AddHeadlessEncryption(...)`. See [Encryption](encryption.md).
- Write endpoints with `Headless.Api.MinimalApi`. Call `.ValidateArguments()` on a route group. Use `.Validate<T>()` on one endpoint only when the group convention does not fit, and never both for one argument. Return a `Result<T>` through `ToHttpResult()` or an endpoint method such as `MapGet<GetOrder>`, not a hand-written bridge.
- Register the validator of a mediator request and nothing else: every send runs it, whichever endpoint, job, or consumer sends. Endpoint validation (`ValidateArguments()`, `Validate<T>()`) is for arguments that are not mediator requests, and skips those that are.
- Use the `Headless.Api.FluentValidation` rules (`FileNotEmpty()`, `LessThanOrEqualTo()`, `ContentTypes()`, `HaveSignatures()`, `PhoneNumber()`, `GeoCoordinate()`, `PageMetadata()`, `IndexPage()`) instead of hand-written file or request-contract validation.
- In a distributed or containerized deployment, persist Data Protection keys with `PersistKeysToBlobStorage()` and give the key container a name unique to the app and environment.
- Do not add middleware that pushes the user, account, correlation ID, client IP, or request headers into a log scope. `AddHeadless()` adds them to every entry written during a request. Classify a field by name with `ClassifyProperty` to redact it.

## Core Concepts

### Bootstrap model: ServiceDefaults vs Core

`Headless.Api.ServiceDefaults` composes the `Headless.Api` primitives with Aspire-style host conventions (OpenTelemetry, OpenAPI, service discovery, HttpClient resilience) behind `AddHeadless()`, `UseHeadless()`, and `MapHeadlessEndpoints()`. `Headless.Api` exposes the same primitives one by one (`AddHeadlessProblemDetails()`, `AddHeadlessApiResponseCompression()`, `AddHeadlessAntiforgery()`, `ConfigureHeadlessDefaultApi()`). Use `Headless.Api` directly only when you must compose the pipeline yourself.

`AddHeadless()` calls `SetupApi.ConfigureGlobalSettings()`, which sets the regex timeout and the FluentValidation defaults, including the Headless formal Arabic (`ar`) and Egyptian Arabic (`ar-EG`) wording of FluentValidation's built-in messages. The call is idempotent. Call it yourself only when you need those defaults before `AddHeadless()` runs. It does not change the `JsonWebTokenHandler` statics.

### Request context: `IRequestContext`

`IRequestContext` (in `Headless.Api.Abstractions`) gives one view of the request: user ID and claims, tenant ID, preferred locale, time zone, correlation ID, and request start time. `AddHeadless()` registers it as scoped. Substitute the interface in unit tests instead of building an `HttpContext`.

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
- Requirement gates such as `.RequireFeatures(...)` and permission policies run in `UseAuthorization()`. A host that calls `UseRouting()` without `UseAuthorization()` skips them silently. ASP.NET Core's own startup check covers only `[Authorize]`.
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

The build warns with [HE008](diagnostics.md#he008) for the pairs whose wrong order is never right. The other lines depend on the host, so the build does not check them.

**Verify:** the host starts. With `Headless.Api.ServiceDefaults`, a host that never called `UseHeadless()`, `UseStatusCodesRewriter()`, or `MapHeadlessEndpoints()` fails at start with an `InvalidOperationException` naming each missing call.

### Request size limits

`[RequestSizeLimit(n)]` and `[DisableRequestSizeLimit]` (or the same metadata through `.WithMetadata(...)`) work on Minimal API endpoints and MVC actions, and the metadata closest to the endpoint wins. ASP.NET Core applies the limit to Kestrel's `IHttpMaxRequestBodySizeFeature`. `AddHeadless()` and `ConfigureHeadlessMinimalApi()` add the rest, wherever you place your middleware:

- A server without a writable feature, such as `TestServer` in integration tests, gets the same limit on the request body stream. Plain ASP.NET Core ignores the metadata there.
- A declared `Content-Length` over the limit is refused after authorization and before the handler, even when the endpoint never reads the body. A request without `Content-Length` is refused when a read passes the limit.

Both refusals are a 413 `payload-too-large` problem under `UseHeadless()`. On HTTP/1.x both send `Connection: close` under Kestrel, because Kestrel closes a connection whose body is over the limit. The header is there whichever component turns the exception into a response, your own middleware included. HTTP/2 and HTTP/3 omit it. The limit on a server without the feature does not add one to `IHttpMaxRequestBodySizeFeature`, so code that reads or raises the limit there still finds no feature.

### Idempotency as HTTP middleware

Idempotency is HTTP middleware, not a mediator behavior, because only the middleware sees the full HTTP response (status, allowlisted headers, body bytes) it must replay byte for byte. See [idempotency.md § Headless.Idempotency.ResponseReplay](idempotency.md#headlessidempotencyresponsereplay) for setup and the admission contract, and [mediator.md](mediator.md) for the request pipeline.

## Topics

| Read when | Topic |
| --- | --- |
| You return errors or a client reads them: the problem-details contract and error codes, mapping your own exceptions, localized descriptions, request cultures, or `Vary: Accept-Language` | [Errors and localization](api/errors-and-localization.md) |
| A browser on another origin calls the API: write or bind a CORS policy, approve tenant domains at request time, or allow any origin in Development | [Cross-origin requests](api/cors.md) |
| You write Minimal API endpoints with `Headless.Api.MinimalApi`, need ETag concurrency (`If-Match`), or move MVC actions to Minimal API | [Minimal API](api/minimal-api.md) |
| You use ASP.NET Core Identity helpers, or the `Basic` or `ApiKey` authentication scheme | [ASP.NET Core Identity helpers](api/identity.md) |
| You run more than one instance, or in containers, and must persist Data Protection keys | [Data Protection keys in blob storage](api/data-protection.md) |

---

## Headless.Api.Abstractions

Interfaces and contracts for request context, client information, problem details, absolute URLs, and API surfaces. Reference it from a library that must not depend on the full API stack.

### API and behavior

- `IRequestContext`: the request's user, tenant, locale, time zone, correlation ID, and start time.
- `IWebClientInfoProvider`: the client's IP address, user agent, and `DeviceInfo`. `AddHeadless()` also registers an `IAuditClientInfoProvider` over it, so audit entries record the request's IP address and user agent when the writer leaves them unset.
- `IUserAgentParser`: parses a raw `User-Agent` header. `Headless.Api.UserAgent` implements it. Without that package, `AddHeadless()` registers a parser that identifies nothing. See [Headless.Api.UserAgent](#headlessapiuseragent).
- `ITimezoneProvider` and `TimezoneOption`: time-zone enumeration and conversion.
- `IEnumLocaleAccessor`: localized enum display names.
- `IErrorDescriptionLocalizer`: `string? Localize(Error error)`, the hook that localizes your own error codes. See [What clients branch on, and what is localized](api/errors-and-localization.md#what-clients-branch-on-and-what-is-localized).
- `IProblemDetailsCreator`: builds normalized RFC 9457 `ProblemDetails`. Every single-error factory takes its type-specific arguments first, then an optional `string? detail` that replaces the default `Detail`, then an optional `Error? error` written to `Extensions["error"]` (whose localized `Message` also becomes `Detail` when `detail` is omitted): `EndpointNotFound`, `EntityNotFound`, `BadRequest`, `Conflict`, `Forbidden`, `Unauthorized`, `RequestTimeout`, `PreconditionFailed`, `PreconditionRequired`, `NotImplemented`, `TooManyRequests(retryAfterSeconds, detail, error, limit, windowSeconds)`, and `ServiceUnavailable(retryAfterSeconds, detail, error)`. To attach only an error, name it: `EntityNotFound(error: OrderErrors.NotFound())`. `Conflict` accepts only a `ConflictError`, and `UnprocessableEntity(errors)` takes `ValidationError` lists by field, so a wrong kind does not compile. The other factories choose the status by their name, whatever the kind of the error. `UnprocessableEntity(errors)` writes the field errors to `Extensions["errors"]` and keeps the default `Detail`. The factories and `Normalize` store `ProblemDetailsError` values, the wire form of an error, and `Normalize` adds the default `error` to a status that has one ([where a code appears](api/errors-and-localization.md)).
  - Never put an entity name or key in an `EntityNotFound` detail. It belongs in server logs.
  - `TooManyRequests` also accepts optional positive `limit` and `windowSeconds`, written to `Extensions["limit"]` and `Extensions["windowSeconds"]` only when supplied.
  - `ServiceUnavailable` is the 503 for a control that fails closed, such as a limiter whose counter store is unreachable. It writes `Extensions["retryAfter"]` only when you pass `retryAfterSeconds`. Set the matching `Retry-After` header yourself, as with `TooManyRequests`.
- `HeadlessRateLimitMetadata` (`System.Threading.RateLimiting`): typed `MetadataName<int>` (`Limit`) and `MetadataName<TimeSpan>` (`Window`) keys backed by `RateLimitMetadataNames`. Custom `RateLimitLease` implementations can publish them so `UseHeadlessProblemDetails()` includes `limit` and `windowSeconds` in 429 responses.
- `IAbsoluteUrlFactory`: builds absolute URLs from the current request.
- `RequireIfMatchAttribute`: marks a conditional write, for enforcement and for OpenAPI. Set `AllowCreateOnly = true` to also accept `If-None-Match: *` as a create-only write. See [ETag concurrency](api/minimal-api.md#etag-concurrency).
- `IIfMatchContext`: the scoped precondition of the current request. `EntityTag` is the strong `If-Match` tag, and `IsCreateOnly` is `true` for an accepted `If-None-Match: *`. Read a tag the write needs with `GetRequiredEntityTag()`, never `EntityTag!`: it throws `IfMatchRequiredException`, which the exception handler answers with 428 `g:if_match_required`. For a numeric version such as PostgreSQL `xmin`, call `GetRequiredUInt32()` instead of `GetRequiredEntityTag().TryGetUInt32(...)` with your own failure branch: it answers 428 the same way, and throws `IfMatchInvalidException` (400 `g:if_match_invalid`) for a tag that does not decode as a `uint`. The filters fill the context only on an endpoint that carries `RequireIfMatchAttribute`; on any other endpoint `GetRequiredEntityTag()` and `GetRequiredUInt32()` always answer 428.
- `Error.PreconditionFailed()` (`Headless.Primitives`): return or throw it when a precondition the request sent evaluates to false, such as `If-None-Match: *` on a create-only write whose resource already exists. Both answer 412 `g:precondition_failed`.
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

`IApiSurfaceMetadata` identifies an endpoint's API surface. `ApiSurfaceDescriptor` holds the immutable `RoutePrefix`, `DefaultAuthorizationPolicy`, `DefaultTenancyMode`, and `OpenApi` settings. `HttpContext.GetApiSurface()` (in `Headless.Api`) returns the selected endpoint's descriptor after routing. It does not describe the endpoint's effective authorization policy.

`ApiSurfaceTenancyMode` has the values `Unspecified`, `RequireTenant`, `AllowMissingTenant`, and `SkipTenantResolution`. A mode adds metadata defaults only. `RequireTenant` needs the tenancy authorization handler and a policy containing `TenantRequirement`, and selecting the mode registers neither. Skipping resolution does not permit a missing tenant. Explicit endpoint metadata wins over the mode.

### Runtime behavior

None. This is an abstractions-only package.

---

## Headless.Api

The ASP.NET Core building blocks that `Headless.Api.ServiceDefaults` composes: service registration helpers, middleware, problem details, CORS, tenancy, and API surfaces. ASP.NET Core Identity helpers and user-agent parsing ship in `Headless.Api.Identity` and `Headless.Api.UserAgent`. For sign-in challenges, rotating sessions, JWT/JWKS issuance, OAuth/OIDC resource-server and BFF recipes, impersonation, and step-up gates, see [Authentication](authentication.md#where-headless-fits-with-oauth-20-and-oidc).

### API and behavior

- `AddHeadlessProblemDetails()`: registers `IProblemDetailsCreator`, a no-op `IErrorDescriptionLocalizer` (`TryAddSingleton`), the framework exception handler, and the `CustomizeProblemDetails` hook that normalizes every response. Every problem response it writes adds `Accept-Language` to its `Vary` header. When `UseHeadless` adds the exception handler middleware, it also turns on `RouteHandlerOptions.ThrowOnBadRequest` in every environment, so a Minimal API binding failure reaches the exception handler with its cause instead of ending as a bare 400. To keep ASP.NET Core's bare status codes, set `app.Services.GetRequiredService<IOptions<RouteHandlerOptions>>().Value.ThrowOnBadRequest = false` after `UseHeadless` and before you map endpoints. `UseHeadless` overwrites a `services.Configure<RouteHandlerOptions>` value. An app that builds its own pipeline without `UseHeadless`, or turns off its exception handler step with `UseHeadless(options => options.UseExceptionHandler = false)`, keeps ASP.NET Core's default, because a thrown binding failure needs the exception handler middleware. ASP.NET Core reads the option at the first `Map*` call, so call `UseHeadless` before you map endpoints. `AddHeadlessProblemDetails(problems => ...)` adds the application's own mappings (`MapException<TException>(status, describe)`, `MapError<TError>(status)`, read-only `MappedStatusCodes`). See [Map your own exceptions and errors](api/errors-and-localization.md#map-your-own-exceptions-and-errors).
- `GeneralErrors` (`Headless.Api`): localized errors for general cross-cutting failures: the conflicts `ConcurrencyFailure()`, `UniqueViolation()`, and `UnknownError()`, and the invalid requests `IfMatchRequired()`, `IfMatchInvalid()`, `IfNoneMatchInvalid()`, and `InvalidParameterValue(parameter)`. Their codes are on `GeneralErrors.Codes`. For the plain error of a kind, such as a 401 without a reason, use its factory: `Error.Unauthenticated()`. Tenancy errors (`TenantRequired()`, `CrossTenantWrite()`, `TenantMismatch()`) and their codes are on `TenancyErrors` (`Headless.MultiTenancy`, in `Headless.MultiTenancy.Abstractions`). A lock wait timeout's `ResourceBusy()` is on `DistributedLockErrors` (`Headless.DistributedLocks`, in `Headless.DistributedLocks.Abstractions`).
- `AddHeadlessApiResponseCompression()`: Zstandard, Brotli, and Gzip at their fastest level. A client that weights them equally gets the first one it accepts, in that order. To change the set, call `options.Providers.Clear()` in a later `Configure<ResponseCompressionOptions>` and add the providers you want. Adds `application/problem+json`, `image/svg+xml`, and `image/x-icon` to the compressed MIME types.
- `AddHeadlessAntiforgery()`: registers antiforgery services.
- `AddStatusCodesRewriterMiddleware()` and `UseStatusCodesRewriter()`: write every 400 to 599 response without a body as `application/problem+json`, except on an endpoint marked `[SkipStatusCodePages]`. Do not add `UseStatusCodePages()` beside it.
  - The 400 case covers a Minimal API body that cannot be bound when `RouteHandlerOptions.ThrowOnBadRequest` is off, because your app turned it back off or `UseHeadless` runs no exception handler, so it answers with the same `bad-request` problem as the thrown path. `.ValidateArguments()` and `.Validate<T>()` pass such a request through, so the client gets this 400 and never a 422 for another argument.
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
- Response envelopes (`Headless.Primitives` namespace): `DataEnvelope<T>` (`{ "data": ... }`), `ValueEnvelope<T>`, `IdEnvelope`, `MessageEnvelope`, `IdMessageEnvelope`, `OperationsDataEnvelope<T>`, and `OperationsCollectionEnvelope<T>`. `CollectionEnvelope<T>` (`{ "items": [...] }`) ships in `Headless.Primitives` ([extensions.md](extensions.md#headlessprimitives)). For Minimal API routes that map a request, `.WithDataEnvelope()` on the route group [adds the `DataEnvelope<T>`](api/minimal-api.md#design-constraints).
- `MapHostRedirects(mainHost, redirectHosts)`: maps an anonymous catch-all `GET` that answers 301 to the same path base, path, and query under `mainHost` for requests whose host is in `redirectHosts`. The entries are host names (`www.example.com`, `example.net:8080`), not URLs. Does not require `AddHeadlessProblemDetails()`.
- `UseRedirectToCanonicalUrl()`: answers a non-canonical GET with a 301 to one canonical URL. See [URL canonicalization](#url-canonicalization).
- `UseNoCacheWhenMissingCacheHeaders()`: adds `Cache-Control: no-cache,no-store,must-revalidate` when the response sets no `Cache-Control`.
- `HttpContext.ApplyCacheProfile(cacheProfile)`: writes `Cache-Control` (and `Pragma` for `ResponseCacheLocation.None`) from an MVC `CacheProfile` (defaulting an omitted `Location` to `ResponseCacheLocation.Any`). It appends each comma-separated `VaryByHeader` name to the response's `Vary` header after the names already listed, and skips a name already listed in any case. A response that already sends `Vary: Origin` and applies `VaryByHeader = "Accept-Encoding"` sends both. It never removes a name that tenant, CORS, or language handling added.
- `.VaryByAcceptLanguage()`: an endpoint convention that adds `Accept-Language` to the `Vary` header of every response from the endpoint or group. See [Vary on the request language](api/errors-and-localization.md#vary-on-the-request-language).
- CDN caching: `WithCdnCacheControl(CdnCacheControlOptions)` and `WithNoCdnCache()` on an endpoint or route group, `[CdnCacheControl(seconds)]` and `[NoCdnCache]` on a controller or action, and `HttpContext.SetCdnCacheControl(options)` and `SetNoCdnCache()` during a request. They write the RFC 9213 `CDN-Cache-Control` header. See [CDN caching](#cdn-caching).
- HTTP tenant resolution: `ResolveFromClaims()`, `UseHeadlessTenancy()`, `[SkipTenantResolution]`, and `.SkipTenantResolution()`.
- HTTP tenant catalog resolution (pre-authentication): `ResolveFromCatalog(...)`, `UseHeadlessTenantCatalogResolution()`, and `ITenantIdentifierSource` returning `TenantIdentifierSourceResult` (`None`, `Found`, or `Invalid`). The `HeadlessTenantCatalogResolutionBuilder` members are `AddHostSource(...)`, `AddRouteSource(...)`, `AddHeaderSource(...)`, `AddSource<T>()`, `AddSource(instance)`, and `AddSource(Func<HttpContext, string?>)`. See [Tenant identifier sources](#tenant-identifier-sources).
- HTTP tenant authorization: `TenantRequirement`, `[AllowMissingTenant]`, `.AllowMissingTenant()`, `[RequireTenant]`, and `.RequireTenant()`.
- `AddHeadlessAuthorizationDenialAudit<TContext>()`: opt-in. Writes an `authorization.challenged` or `authorization.forbidden` audit entry (method, route template, policy names, never the body or path) through `IAuditLogWriter<TContext>`. It needs an audit log storage provider. See [Authorization denial entries](audit-log.md#authorization-denial-entries).
- `AddHeadlessCors(...)`, `AddHeadlessAllowAnyCors(...)`, and `AddHeadlessCorsOriginSource<TSource>(...)`: opt-in CORS registration. `AddHeadless()` calls none of them. See [CORS](api/cors.md#cors).
- Single-claim authorization: `RequireSingleClaimValue(claimType, value)`, `RequireSingleClaim(claimType, predicate)`, and `SingleClaimRequirement`.
- HTTP edge rate limiting: `RateLimiterOptions.UseHeadlessProblemDetails()` rejects with a 429 problem (`g:rate_limited`, `Retry-After`, `Cache-Control: no-store`). `HttpContext.GetIpAddressPartition(ipv6PrefixLength = 64)` keys anonymous callers by IPv4 address or IPv6 /64. The application owns the limiter. See [HTTP edge limits](rate-limiting.md#http-edge-limits).
- `AddHeadlessApiDiagnosticListeners()`: logs Kestrel bad-request events and middleware-analysis events. Dispose the returned handle to unsubscribe.
- `IServiceCollection.FreezeHeadlessApiSurfaces()`: freezes the set of API surfaces and returns their OpenAPI document names, so a later `AddHeadlessApiSurface(...)` throws. `AddHeadlessApiSurfaceDocuments()` and `AddHeadless()` call it. Call it from a custom document provider while the service collection is still writable.
- The framework does not write `Server-Timing`. Use the community [`Lib.AspNetCore.ServerTiming`](https://www.nuget.org/packages/Lib.AspNetCore.ServerTiming) package for it.

### Design constraints

- The exception handler and the status-code rewriter run your `ProblemDetailsOptions.CustomizeProblemDetails` callback once, through ASP.NET Core's `IProblemDetailsService`. `IProblemDetailsCreator` factories do not run it.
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
                .ConfigureOptions(options => options.IgnoredIdentifiers.Add("www")) // www.example.com -> host context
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
| `HostTenantIdentifierSourceOptions` | `Templates` | `[]` (at least one required) | Matched in order against the post-forwarding `Request.Host`. `{tenant}` captures one label, `?` matches one label, `*` matches zero or more labels, and a bare `{tenant}` captures the whole host. Case-insensitive, port excluded, one trailing dot stripped. IP literals and hosts over 253 characters yield `None`. Matching is linear in the host length and has no match timeout, so a busy machine cannot reject a valid host. The string overload appends to the list. |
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
- **Logs.** No tenancy log event carries a raw host, route value, header value, or identifier. Should a host template match ever time out, it maps to `Invalid` and logs one warning per process that names only the template.
- **Route links.** `AddRouteSource` makes `Url.Action`, `GetPathByAction`, and `GetPathByName` keep the current request's `{tenant}` segment, which ASP.NET Core would otherwise drop. An explicit `tenant` value always wins. `PromoteAmbientRouteValue = false` turns this off per call. A link from a tenant request to an endpoint without a `{tenant}` segment carries the value as a query string (`/plain?tenant=acme`). A link from a request with no tenant segment to a tenant endpoint returns `null` unless you pass a value.
- **Middleware order.** Placed before `UseRouting()`, `UseHeadlessTenantCatalogResolution()` still resolves host, header, and delegate sources but loses the `[SkipTenantResolution]` opt-out (one warning per host). A route source then finds nothing and every request runs as host context. The host logs that once at Error level as `HEADLESS_TENANT_CATALOG_ROUTE_SOURCE_MISORDERED`, but only after a request reaches the middleware, so a host whose requests all 404 or all reject never logs it.
- **Mismatch-check limits.** A principal with no tenant claim, or an endpoint where authorization never runs (`[AllowAnonymous]`, or no policy and no fallback policy), passes a source-selected tenant unchecked. Map such credentials to a tenant claim so the check applies, and never derive authorization on such endpoints from the ambient tenant.

Ignored identifiers (for example `www`) live on `TenantCatalogOptions.IgnoredIdentifiers` in `Headless.MultiTenancy`. No source has its own list. An ignored identifier, an apex host, and an unmatched host all fall through to host context with no store call, so put every endpoint that needs a tenant under `TenantRequirement`. A whole-host (bare `{tenant}`) template needs `TenantCatalogOptions.MaxIdentifierLength = 253` and an `IdentifierPattern` shaped for hostnames that is `RegexOptions.NonBacktracking` or carries a match timeout. Both settings are catalog-wide, so mixing a subdomain source with a custom-domain source relaxes the subdomain shape too. Bound hostile identifier cardinality with your own rate limiting: negative caching covers only repeated identifiers.

#### API surfaces

An API surface is a named set of endpoints that share routing, authorization, and tenancy defaults, plus an OpenAPI document. Minimal API, telemetry, and OpenAPI read the same definitions.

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

#### URL canonicalization

`RedirectToCanonicalUrlRule` answers a non-canonical GET with a 301 to one canonical URL: a trailing slash appended or stripped per `RouteOptions.AppendTrailingSlash`, and the path (`PathBase` included) and query string lowercased per `RouteOptions.LowercaseUrls` while keeping `%XX` percent-encoding hex digits in the query string untouched and writing an ASCII percent-encoded `Location` header. `ConfigureHeadlessDefaultApi()` sets those to `false` and `true`.

Register it after `UseRouting()`:

```csharp
app.UseRouting();
app.UseRedirectToCanonicalUrl(); // or: UseRedirectToCanonicalUrl(appendTrailingSlash: false, lowercaseUrls: true)
```

**Verify:** with an `/orders` route mapped, `GET /Orders/` answers 301 to `/orders`.

Two methods opt an endpoint or a route group out. `[NoTrailingSlash]` and `[NoLowercaseQueryString]` do the same on a handler method. Both are read from endpoint metadata, which exists only after routing matched the request:

- `.NoTrailingSlash()`: stops the rule from appending a trailing slash.
- `.NoLowercaseQueryString()`: keeps query-string casing for case-sensitive tokens such as OAuth `state` and `code` values or signed URLs.

A request with no routed endpoint is left unchanged. Registered before `UseRouting()`, the rule canonicalizes nothing, rather than redirect past an opt-out it cannot see, and logs `HEADLESS_CANONICAL_URL_ENDPOINT_UNAVAILABLE` once.

### Runtime behavior

- `AddHeadlessProblemDetails()` registers `IHttpContextAccessor`.
- `AddHeadlessCors(...)` and `AddHeadlessCorsOriginSource(...)` call `AddCors()`. An origin source decorates `ICorsPolicyProvider` once, and an approved origin gets a per-request policy that admits exactly that origin.
- `AddRouteSource` calls `AddRouting()`.
- `ConfigureHeadlessDefaultApi()` configures Kestrel limits, turns off the `Server` header, sets lowercase routes with no trailing slash, sets form and HSTS options, and registers the `self` liveness check tagged `live`.
- `AddHeadlessApiResponseCompression()` configures the Zstandard, Brotli, and Gzip providers.

---

## Headless.Api.ServiceDefaults

The one-line bootstrap for Headless APIs. It composes the `Headless.Api` primitives with Aspire-style host conventions: OpenTelemetry, OpenAPI, service discovery, and HttpClient resilience.

### API and behavior

- `AddHeadless()`: registers every primitive and convention in one call.
- `UseHeadless()`: applies the edge middleware in a fixed order. See [Standard middleware order](#standard-middleware-order).
- `MapHeadlessEndpoints()`: maps `/health`, `/alive`, the OpenAPI JSON documents, and static assets.
- `MapHeadlessHostManifest(pattern, authorizationPolicy)`: opt-in host manifest endpoint, behind authorization by default.
- The Headless logging profile (`AddHeadlessLogging`, see [logging.md](logging.md#headlesslogging)), and request fields on every entry written during a request: `UserId`, `AccountId`, `CorrelationId`, and `ClientIp` from `IRequestContext`, read on each entry so the user set by authentication and the client address set by forwarded headers appear on later entries; and `UserAgent` and `XClientVersion`, read once per request. `CorrelationId` and the header values pass through `LogSanitizer` (see [extensions.md](extensions.md#design-and-runtime-behavior)), which strips control characters (line breaks, tab, and the ESC of an ANSI sequence), U+2028 and U+2029, bidi overrides, and surrogate code units, and are then cut to `options.Logging.MaxHeaderLength` characters (default 512) with no suffix. A field with no value is left out.
- OpenTelemetry logging, metrics, and tracing. Traces and meters subscribe to `Headless.*`, the application name (`IHostEnvironment.ApplicationName`), and every source and meter under it (`{ApplicationName}.*`). Name your `ActivitySource` and `Meter` like `MyApp.Api.Orders` and you need no `AddSource` call. Metrics also include `Microsoft.Extensions.Caching.Memory.MemoryCache`, the meter of every `MemoryCache` created with `TrackStatistics = true`. Each request produces one server span (`Microsoft.AspNetCore.Hosting.HttpRequestIn`) that carries each semantic-convention attribute (`http.request.method`, `http.route`, `http.response.status_code`, `url.path`, `server.address`) once, so do not add a second ASP.NET Core instrumentation or a span processor that copies those tags.
- OpenAPI document registration and mapping, service discovery, HttpClient resilience, and MVC and Minimal API JSON defaults.
- Arabic (`ar`) and Egyptian Arabic (`ar-EG`) text for Minimal API DataAnnotations validation messages. See [DataAnnotations messages](#dataannotations-messages).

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

### DataAnnotations messages

`AddHeadless()` calls `AddLocalization()` and wraps `ValidationOptions.LocalizerProvider`, so ASP.NET Core's Minimal API validation answers in Arabic for the default messages of the built-in `System.ComponentModel.DataAnnotations` attributes. The 400 response keeps its shape and gets no error code. You still call `builder.Services.AddValidation()` in your own web project for attributes on the members of a type, and `UseRequestLocalization()` with the Arabic cultures:

```csharp
builder.AddHeadless();
builder.Services.AddValidation();

var app = builder.Build();
app.UseHeadless();
app.UseRequestLocalization(options =>
    options.SetDefaultCulture("en").AddSupportedCultures("en", "ar", "ar-EG").AddSupportedUICultures("en", "ar", "ar-EG")
);
```

Which text a failed attribute gets:

- **English and other languages:** .NET's own message, unchanged.
- **Your resources win.** ASP.NET Core looks up `{Type}_{Member}_{Attribute}_Error`, `{Type}_{Attribute}_Error`, and `{Attribute}_Error`, such as `RequiredAttribute_Error`, in the localizer your `LocalizerProvider` returns. The framework text applies only when none of them exists. To read them from one shared resource, set `options.LocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource))` in `AddValidation(...)`. A `PostConfigure<ValidationOptions>` registered after `AddHeadless()` that replaces `LocalizerProvider` removes the framework text.
- **`ErrorMessage` and `ErrorMessageResourceType` win over the framework text**, and `[CustomValidation]` keeps the message its method returns. A literal `ErrorMessage` does not win over your own resources: ASP.NET Core looks it up first and then tries the keys above, so a `{Attribute}_Error` entry replaces it.
- **Your own attributes keep their messages.** An attribute that derives from a built-in one under another name gets .NET's behavior. If your application or a library defines a `ValidationAttribute` with the same simple name as a built-in one, such as its own `LengthAttribute`, without deriving from it, Headless skips its Arabic text for that name everywhere in the process, for the built-in attribute too. Add `LengthAttribute_Error` to your resources if one text suits both.
- **Field names** are the property or parameter name, or the `[Display]` name.
- **Limits of the Arabic text:** `[Range]` does not say that a bound is exclusive, and `[StringLength]` without `MinimumLength` reads as between 0 and the maximum. Override the key when that matters.

**MVC controllers are not covered.** MVC validates with its own pipeline, which does not read `ValidationOptions`, so `[Required]` on an action's model answers in English under `Accept-Language: ar`. To translate MVC messages, use MVC's `AddDataAnnotationsLocalization()` with your own resources.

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
- Registers `ICurrentUser` over the request principal, reading the `user_id`, `account_id`, `account_type`, and `role` claims. It replaces only the `NullCurrentUser` fallback that EF Core, relational audit-log storage, and Settings register, in either call order. An `ICurrentUser` you registered is kept.
- Registers a fallback `IUserAgentParser` that identifies nothing. `AddHeadlessUserAgentParser()` replaces it in either call order.
- Registers no JWT, Identity, or authentication-scheme services, and no field-encryption or blind-index service. It needs no `Headless:Encryption` configuration.
- Registers antiforgery services only when `options.Antiforgery.Enabled` is `true`.
- Configures the MVC and Minimal API JSON serializer defaults.
- Registers `IStringLocalizerFactory` through `AddLocalization()` (a factory you registered is kept) and supplies the Arabic [DataAnnotations messages](#dataannotations-messages). ASP.NET Core then reads your own localization resources for validation messages, even if your application never called `AddLocalization()`.
- Checks a `System.ComponentModel.DataAnnotations` attribute on a Minimal API handler's own parameter, such as `[Range(1, 10)] int size`, but not one on a member of a parameter's type. ASP.NET Core generates the member checks in the project that calls `builder.Services.AddValidation()`, for the types that project can see, so call it in your own web project when you use such attributes. FluentValidation validators need no call: see `.ValidateArguments()`.
- Registers OpenTelemetry when `OpenTelemetry.Enabled` is `true`, and OpenAPI when `OpenApi.Enabled` is `true`.
- Configures HttpClient defaults: standard resilience, service discovery when `HttpClient.UseServiceDiscovery` is `true`, and the application `User-Agent`.
- Fails host start with an `InvalidOperationException` naming every missing call when `UseHeadless()`, `UseStatusCodesRewriter()`, or `MapHeadlessEndpoints()` was not applied.

---

## Headless.Api.FluentValidation

FluentValidation rules for ASP.NET Core file uploads and the reusable Headless API request contracts. The file rules are the `Headless.FluentValidation` rules read from an `IFormFile`, with the same checks, error codes, and messages.

### API and behavior

- `FileNotEmpty()`: the file has content.
- `GreaterThanOrEqualTo(bytes)` and `LessThanOrEqualTo(bytes)`: minimum and maximum file size.
- `ContentTypes(list)`: MIME type allowlist. Comparison is case-insensitive on the parsed media type, ignoring optional parameters such as `charset=utf-8`. The rule copies the list when it is built. A failure reports `g:file_unexpected_content_type` and lists the accepted types.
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

**Verify:** for a request from a desktop Chrome browser, `IWebClientInfoProvider.DeviceInfo` returns a summary such as `"Windows Chrome"` instead of `null`. After the host starts, the log reports `Warm-up UserAgentParser completed`. Invalid options fail startup.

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
- The device database loads in the background after the host starts, as the `UserAgentParser` [warm-up](utilities.md#warm-up). Do not write a hosted service that parses an agent at startup. The warm-up does not hold readiness, so a request that parses an agent before the load finishes waits for the rest of it. It parses through the framework's parser only, so a substituted `IUserAgentParser` never sees its agent.
- The parser uses its own bounded cache, never the application's `IMemoryCache`, and disposes it with the singleton.
- The cache reports `dotnet.cache.requests` (tag `dotnet.cache.request.result`: `hit` or `miss`), `dotnet.cache.entries`, and `dotnet.cache.evictions` on the `Microsoft.Extensions.Caching.Memory.MemoryCache` meter, with `dotnet.cache.name` set to `Headless.Api.UserAgent`. `AddHeadless()` subscribes to that meter. Without it, call `AddMeter` with that name. Many evictions with a low hit rate mean `MaxEntries` is too small.
- A User-Agent is self-reported and easy to forge. Use it for diagnostics, session display, and analytics, never as an authorization input.
- Store `DeviceType` by name, not by number, so new members do not need a row rewrite.
- To stub device detection in tests, substitute `IUserAgentParser`.
- Replaces any registered `IUserAgentParser`, including the identify-nothing fallback that `AddHeadless()` registers, whichever call runs first.
