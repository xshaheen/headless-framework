---
domain: API & Web
packages: Api.Mvc
---

# MVC

> Part of [API & Web](../api.md). Base controllers, exception filters, ETag concurrency, URL canonicalization, and API surfaces for MVC controllers.

## Headless.Api.Mvc

ASP.NET Core MVC integration: controllers, filters, JSON configuration, and URL canonicalization.

### API and behavior

- `ApiControllerBase`: base controller with common helpers, including `OkCollection<T>(items)` (wraps a collection in `CollectionEnvelope<T>` as `{ "items": [...] }`), `LocaleValuesEnvelope<T>()` (returns `CollectionEnvelope<EnumLocale<T>>`), and `LocaleValues<T>()` (returns a raw `EnumLocale<T>[]`).
- `BlockInEnvironmentAttribute` and `RequireEnvironmentAttribute`: answer 404 outside their environment, and `Headless.OpenApi` leaves the action out of documents generated there.
- `UseRedirectToCanonicalUrl()`: URL canonicalization (`RedirectToCanonicalUrlRule`). See [URL Canonicalization](#url-canonicalization).
- Preconfigured JSON and MVC options.
- **Enum binding.** With an [enum naming](../serialization.md#enum-naming), an enum outside the body binds the text a JSON body accepts. Without one, an enum bound from a route, query, header, or form value binds by member name in any casing (`?status=Active`, `active`), and as comma-separated names for `[Flags]`. A value with a numeric part (`1`, `-1`, `Read,2`) or an unknown name is a binding failure. A `[JsonStringEnumMemberName]` alias binds only from the body. An explicit `[ModelBinder]` on the parameter still wins.
- **Binding failures.** Under `[ApiController]`, a value that cannot be bound answers 400 before the action runs: `g:invalid_parameter_value` naming the first failing route, query, header, or form value, or the plain bad-request problem for a missing or unreadable body. Headless removes MVC's validator providers, so model state holds only binding failures. A controller without `[ApiController]` gets ASP.NET Core's default behavior.
- **Argument validation (opt-in).** `services.AddHeadlessMvcArgumentValidation()` validates every action argument whose type has a registered `IValidator<T>` before the action runs, and answers all failures as one 422. `ConfigureHeadlessMvc()` does not add it. A request whose binding failed is not validated: under `[ApiController]` it already answered 400, and without it the action receives the model state as ASP.NET Core leaves it. Leave it off when actions send their arguments through a mediator registered with `AddMediatorValidationRequestBehavior()`, or every validator runs twice.
- An `ObjectResult` carrying a Headless problem runs `ProblemDetailsOptions.CustomizeProblemDetails` once before serialization.
- **`Result<T>` and `Result` conversions.** `result.ToActionResult(controller, creator)` answers 200 with the value, or 204 for a `Result`, and maps a failure to the same problem as the equivalent exception. It returns `ApiActionResult<T>`, or `ApiActionResult` for a `Result`. `ToCreatedActionResult(controller, creator, value => location)` answers 201 with the value and a `Location` field (`ApiCreatedActionResult<T>`). `ToAcceptedActionResult(controller, creator)` answers 202 with the value (`ApiAcceptedActionResult<T>`), or with no body for a `Result` (`ApiAcceptedActionResult`). An overload of it adds `Location`: from a callback that receives the value, or from a string for a `Result`.
  - An action that declares one of these as its return type (`Task<ApiActionResult<Order>>`) publishes 200 with `T`, or a bodyless 204, to OpenAPI with no `[ProducesResponseType]` attributes. `Headless.OpenApi` documents the error responses.
  - MVC converts the result to the controller helper's result (`OkObjectResult`, `NotFoundObjectResult`) before result filters run. `Result` exposes it to tests.
  - `Error.ToActionResult(...)` returns a plain `ActionResult` and publishes nothing.
- Opt-in strong `ETag` responses and `If-Match` validation.
- `[VaryByAcceptLanguage]`: adds `Accept-Language` to the `Vary` header of the action's or controller's responses. See [Vary on the request language](errors-and-localization.md#vary-on-the-request-language).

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
| `VersionMismatchException` on a request that sent an accepted `If-Match` tag (for example a stale `SetVersionedAsync` save) | 412 `g:precondition_failed` |
| `VersionMismatchException` on a request without an accepted `If-Match` tag | 409 with the exception's `errors` (such as `g:setting_version_mismatch`, `g:feature_version_mismatch`, or `g:permission_version_mismatch`) |

A 412 for `DbUpdateConcurrencyException` or `VersionMismatchException` means only that the request carried an accepted `If-Match` tag and the save lost a concurrency check. When one save writes several rows, a conflict on a row the tag does not guard also answers 412.

To check the tag's representation after it is parsed, pass `AddHeadlessMvcEntityTagConcurrency(options => ...)`. For PostgreSQL `xmin`, set `options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)`. The same option exists for Minimal APIs. Then read the version in the handler with `ifMatch.GetRequiredUInt32()`; without the validator, the same call still answers a non-numeric tag with 400 `g:if_match_invalid`, only after the handler starts.

To answer 412 for a stale tag even when the request changes nothing, check the decoded version against the loaded row with [`RequireConcurrencyToken`](../orm.md#stale-tokens) before the handler returns early.

`EntityTag` is an HTTP representation value, independent of persistence. Keep database concurrency versions provider-native (`uint` for PostgreSQL `xmin`, `byte[]` for SQL Server `rowversion`) and convert them with `EntityTag.FromUInt32(...)` or `EntityTag.FromBytes(...)` at the response boundary.

#### URL Canonicalization

`RedirectToCanonicalUrlRule` answers a non-canonical GET with a 301 to one canonical URL: a trailing slash appended or stripped per `RouteOptions.AppendTrailingSlash`, and the path (`PathBase` included) and query string lowercased per `RouteOptions.LowercaseUrls` while keeping `%XX` percent-encoding hex digits in the query string untouched and writing an ASCII percent-encoded `Location` header. `ConfigureHeadlessDefaultApi()` sets those to `false` and `true`.

Register it after `UseRouting()`:

```csharp
app.UseRouting();
app.UseRedirectToCanonicalUrl(); // or: UseRedirectToCanonicalUrl(appendTrailingSlash: false, lowercaseUrls: true)
```

**Verify:** with an `/orders` route mapped, `GET /Orders/` answers 301 to `/orders`.

Two attributes opt an endpoint out. Both are read from endpoint metadata, which exists only after routing matched the request:

- `[NoTrailingSlash]`: stops the rule from appending a trailing slash. The same attribute is a resource filter that answers 404 to trailing-slash requests (except the root path `/`, which is always allowed).
- `[NoLowercaseQueryString]`: keeps query-string casing for case-sensitive tokens such as OAuth `state` and `code` values or signed URLs.

A request with no routed endpoint is left unchanged. Registered before `UseRouting()`, the rule canonicalizes nothing, rather than redirect past an opt-out it cannot see, and logs `HEADLESS_CANONICAL_URL_ENDPOINT_UNAVAILABLE` once.

### Configuration

#### API surfaces

Register `AddHeadlessMvcApiSurfaces()` with `AddControllers()` and `AddHeadlessApiSurface(...)`, and mark controllers with `[ApiSurface("portal")]`. The convention adds the surface's prefix, named authorization policy, and tenancy defaults to their actions.

- Controller and action tenancy metadata wins over surface defaults. Authorization policies add up, and `[AllowAnonymous]` bypasses them. `RequireTenant` metadata needs the policy and services described under [API surfaces](../api.md#api-surfaces-1) in `Headless.Api`.
- An unknown surface name fails MVC model construction.
- A controller with a configured prefix must use relative controller and action routes. Absolute templates are rejected, because they escape the prefix.
- Existing `ApiExplorerSettings.GroupName` values are kept for versioning. Calling `AddHeadlessMvcApiSurfaces()` twice adds one convention.

Other MVC features need no configuration.

### Runtime behavior

- Configures `MvcOptions` and `JsonOptions` for controllers.
- Adds a result filter that applies problem-details customization to Headless-generated MVC object results.
- `AddHeadlessMvcApiSurfaces` applies surface defaults during model construction.
- When opted in, writes `ETag` headers for `IHasEntityTag` responses.
