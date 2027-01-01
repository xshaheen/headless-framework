---
domain: OpenAPI
packages: OpenApi, OpenApi.Scalar
---

# OpenAPI

> OpenAPI 3.2 documents from the native `Microsoft.AspNetCore.OpenApi` generator, enriched by Headless transformers, plus Scalar UI rendering.

## Orientation

| Package | Role | When you need it |
|---|---|---|
| `Headless.OpenApi` | **Enriches** the native ASP.NET Core OpenAPI documents through document, operation, and schema transformers | Every API that publishes an OpenAPI document. `Headless.Api.ServiceDefaults` already depends on it |
| `Headless.OpenApi.Scalar` | **Renders** the served documents as an interactive UI | When you want a docs UI |

With `AddHeadless()` you add nothing: it registers the `v1` document, or one document per API surface, with the Headless transformers, and `MapHeadlessEndpoints()` serves them at `/openapi/{documentName}.json`.

```csharp
builder.AddHeadless();
builder.Services.ConfigureHeadlessOpenApi(options => options.AddApiKeySecurity = true);

var app = builder.Build();
app.UseHeadless();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapHeadlessEndpoints(); // serves /openapi/{documentName}.json
app.MapScalarOpenApi();     // serves /scalar
```

Without `AddHeadless()`:

```csharp
builder.Services.AddHeadlessOpenApi(); // the "v1" document
var app = builder.Build();
app.MapOpenApi("/openapi/{documentName}.json");
app.MapScalarOpenApi();
```

**Verify:** `GET /openapi/v1.json` answers 200 with an `openapi` field that starts with `3.2`. Check that `info.title` matches the application product title even through `WebApplicationFactory`. For a surface document, request `/openapi/{surface document name}.json` and check its configured title. `GET /scalar` answers 200 with the UI.

## Agent Rules

- Register documents with `AddHeadlessOpenApi(documentName, configure)`, `AddHeadlessApiSurfaceDocuments(...)`, or native `AddOpenApi(name, options => options.AddHeadlessTransformers())`. A native `AddOpenApi(...)` without `AddHeadlessTransformers()` publishes an unenriched document.
- Do not register a document name twice. `AddHeadless()` already registers `v1` or the surface documents. To register them yourself, set `options.OpenApi.Enabled = false` first. `AddHeadlessTransformers()` is idempotent per document, so calling it inside `AddHeadlessOpenApi`'s callback adds nothing twice.
- Configure the enrichment once, with `ConfigureHeadlessOpenApi(...)`. Every Headless document shares these options, and startup validates them. Call order relative to the document registrations does not matter.
- Call `AddHeadlessTransformers()` before you add your own transformers in the same callback. Transformers run in registration order, so yours then see the Headless output and can override it. `AddHeadlessOpenApi`'s `configure` callback and `AddHeadlessApiSurfaceDocuments`' per-surface callback already run after the Headless transformers.
- `MapOpenApi()` and `MapHeadlessEndpoints()` map endpoints, so authorization applies to the documents. Under a fallback authorization policy they answer 401. To publish them anonymously, chain `.AllowAnonymous()` on `MapOpenApi()`. The documents need no middleware ordering.
- The document is OpenAPI 3.2, the ASP.NET Core 11 default. Exclusive bounds are numbers (`exclusiveMinimum: 1`), nullability is a `null` type or a `oneOf` with `null`, and examples are JSON values. Set `OpenApiOptions.OpenApiVersion` to `OpenApiSpecVersion.OpenApi3_1` only for a client generator that rejects 3.2. Scalar renders 3.2, and NSwag 14.8 generates a compiling C# client from it with `ProblemResponseRanges = false`.
- Write a custom transformer against Microsoft.OpenApi 3. A response or request body maps media types as `IOpenApiMediaType`: cast an entry to `OpenApiMediaType` before you set its `Schema`, `Example`, `Examples`, or `Encoding`, because a referenced media type is read-only.
- Turn on `GenerateDocumentationFile` in the project that declares a documented type or action. Every Headless document reads XML comments from the `.xml` file each assembly ships, and an assembly without the file contributes nothing:
  - A type's and a property's summary (or a positional record's `param`) become schema descriptions. This includes a type that only a property reaches, such as an enum or a nested object: its shared component takes the type's summary, and each property that refers to it keeps its own comment beside the `$ref` (on the `oneOf` of a nullable one).
  - A type's or a property's `<example>` becomes the schema's `examples`. Write the wire value: JSON, or plain text for a string. Text that is not a value of the schema's type, `null` included, is left out.
  - A primitive's own type summary is not published, because the document shows the underlying value. Comment the property or parameter that uses `MoneyAmount`, `UserId`, or your own primitive.
  - An action's summary, remarks, and parameter comments become the operation's.
  - `<c>` and `<see langword="..."/>` render as Markdown inline code.
  - A package's `.xml` file reaches `bin` only through `CopyDocumentationFilesFromPackages`. The `Headless.OpenApi` package turns it on in every project that references it, directly or through another package, so the comments on Headless types come through too. Set it to `false` to keep package documentation out of the build and publish output; Headless types then publish no descriptions or examples.
  - A single-file host reads the `.xml` files that `dotnet publish` leaves beside the executable, so deploy them with it.
  - A description already set by an attribute or by the native XML-comment generator wins.
- Reference `Microsoft.AspNetCore.OpenApi` directly in a project that calls `AddOpenApi(...)`. With only a transitive reference the build fails with CS9137 (interceptors not enabled), because the package's build targets do not flow transitively.
- Set a stable operation id with `WithOperationId(...)` or `[OperationId(...)]`, never with `WithName`. An endpoint name must be unique across the app, so a repeated `WithName` fails every request, and it cannot repeat across surface documents. See [Operation ids](#operation-ids).
- Declare each error code your endpoint answers with `.ProducesErrorCode(StatusCodes.Status409Conflict, MyErrors.Codes.X)` or `[ProducesErrorCode(StatusCodes.Status409Conflict, MyErrors.Codes.X)]`, never only in a description. A generated client reads codes from `x-headless-problem-codes`; a code in prose is invisible to it. See [Client semantics extensions](#client-semantics-extensions).
- Headless ships no Swagger UI. Use `MapScalarOpenApi()` or any UI that reads `/openapi/{documentName}.json`.

## Core Concepts

**Transformers, in order.** `AddHeadlessTransformers()` adds them in an order that matters:

| Kind | Transformer behavior |
|---|---|
| Schema | Headless primitives (`IPrimitive<T>`: `MoneyAmount`, `Month`, `AccountId`, `UserId`, and every generated primitive) become their underlying JSON type, inlined rather than published as components. A collection of them (`IReadOnlyList<UserId>`) gets that type as its `items`, which the native generator leaves out |
| Schema | `LocalizedText` (`Headless.Primitives`) becomes a named `LocalizedText` object component with string `additionalProperties` (`{ "type": "object", "additionalProperties": { "type": "string" } }`), matching `LocalizedTextJsonConverter`. Collections (`IReadOnlyList<LocalizedText>`) and dictionaries (`Dictionary<string, LocalizedText>`) get that component as their `items` or `additionalProperties` |
| Schema | Numbers become plain `integer` or `number`. The Headless web JSON options read numbers from strings, so the native generator writes `["integer", "string"]` plus a digits pattern. The string alternative and its pattern are removed, except where `JsonNumberHandling.WriteAsString` applies (property, declaring type, or options), because those numbers are written as strings |
| Schema | FluentValidation rules become constraints (see below) |
| Schema | Every non-nullable property joins the object's `required` set |
| Operation | A member typed by a generic type parameter, in every response and JSON body schema, follows the annotation of the type argument where the type is used: `DataEnvelope<User>` publishes `data` as non-nullable and required, `DataEnvelope<User?>` as nullable, each in its own component (see below) |
| Operation | Operation ids: an explicit `[OperationId]` or `WithOperationId(...)` first, then one for each operation the native generator leaves unnamed |
| Operation | `deprecated` from `[Obsolete]`. Parameter descriptions from model metadata |
| Operation | Query parameter names in camelCase, except names that start with `$` |
| Operation | 401 when the endpoint requires authentication, including through the fallback policy. 403 when its named policy, roles, required permission, required tenant, or applied policy requirements can refuse an authenticated user |
| Operation | `If-Match` header plus 400, 412, and 428 on `[RequireIfMatch]` endpoints, the 412 for a stale tag. A header the endpoint binds itself is marked required instead of repeated. With `AllowCreateOnly`, `If-Match` is optional, an optional `If-None-Match` header documents `*`, and the 412 also covers a create-only write whose resource already exists |
| Operation | The rate limiter's rejection status (429 under `UseHeadlessProblemDetails()`, else 503) on endpoints a limiter applies to |
| Operation | [File downloads](#file-downloads) use a string schema for each declared media type, with `format: binary` outside `text/*` |
| Operation | `ETag` header on 2xx responses whose body type implements `IHasEntityTag`, or is a `DataEnvelope<T>`, `ValueEnvelope<T>`, or `OperationsDataEnvelope<T>` whose `T` implements it |
| Operation | `x-headless-idempotency` and `x-headless-problem-codes` from the `If-Match` requirement, the idempotency contract, and `ProducesErrorCode` declarations, plus the problem response of a declared status the operation does not list yet (see [Client semantics extensions](#client-semantics-extensions)) |
| Operation | 400 on operations that bind a body or a route, query, header, or form value. 413 on operations with a request body. The antiforgery token header and its 400 on endpoints that validate one, or the cross-site reason in the 400 of a form endpoint when the app registers no antiforgery |
| Operation | The FluentValidation constraints and `required` of each part of an MVC `[FromForm]` model, dotted nested parts included (see below) |
| Operation | Root-validator rules on dotted JSON member paths as use-site `allOf` overlays, without changing the nested type's shared component |
| Operation | The multipart encoding `contentType` and a description of each file part that a form's `ContentTypes`, `FileNotEmpty`, `GreaterThanOrEqualTo`, or `LessThanOrEqualTo` rule constrains |
| Operation | Security requirements on operations that require authentication |
| Operation | 404, 409, and 422 on every operation, the standard problem responses, unless a marker, the surface, or `StandardProblemResponses` turns them off |
| Operation | Typed problem-details schema and example under `application/problem+json` for 400, 401, 403, 404, 408, 409, 412, 413, 422, 428, 429, 500, 501, and 503, plus the `Retry-After` header on 429 and 503 |
| Operation | `tenantRequired` 403 example on endpoints that require a tenant |
| Operation | Under tenant catalog resolution: the tenant header, and the 400, 404, and (with detailed errors) 403 rejections with their examples and `Cache-Control` header |
| Operation | `4XX` and `5XX` range responses typed with `HeadlessProblemDetails` on every operation, last, so they cover only the statuses the operation does not list |
| Operation | Every header parameter's schema typed `{ "type": "string" }`, after every transformer that declares a header. When the host sets an [enum naming](serialization.md#enum-naming), an enum header also lists its names |
| Document | Title `{Application assembly product} API` and the framework response-conventions description |
| Document | Every configured security scheme, and one per credential of each authentication scheme that describes its credentials, under `components.securitySchemes` |
| Document | A `servers` entry with a `tenant` variable per tenant host template |
| Document | Duplicate operation ids numbered (`Orders_Find`, `Orders_Find2`) |
| Document | `x-headless-entity-tag-source` on an `If-Match` write with a declared GET or a matching GET that documents `ETag` |
| Document | `x-headless-error-codes`, `x-headless-message-codes` (when message catalogs exist), and `x-headless-headers` at the root: error and message codes from the application's assemblies, referenced Headless packages, `ErrorCodeAssemblies`, and endpoint `ProducesErrorCode` declarations, plus the header names |
| Document | A generic component removed when every use moved to its nullable variant |
| Document | The `null` alternative of every `oneOf` or `anyOf` listed last, so a nullable object reads as the object first in generated clients |
| Document | Native `ProblemDetails`, `HttpValidationProblemDetails`, and `ValidationProblemDetails` components removed once no response references them |

An endpoint that answers 404 in the current host environment, because its `IEnvironmentRestrictionMetadata` (`Headless.Api.Abstractions`, for example `[RequireEnvironment]` or `[BlockInEnvironment]`) says so, is left out of every Headless document, path and schemas alike.

**What the native generator already does.** Response content types come from API Explorer's supported formats, parameter defaults and `required` come from binding metadata, inheritance is flattened, and string enums list their names. The transformers do not repeat that work. The one exception is a host with an [enum naming](serialization.md#enum-naming): `AddHeadlessTransformers()` lists the names there, and a native document without it shows such an enum with no type and no names.

**A `MapControllers()` convention documents a controller action.** A convention on `MapControllers()` (`RequireAuthorization(...)`, `RequireRateLimiting(...)`, `WithMetadata(...)`, `RequireIdempotencyKey()`) documents the action the way the matching attribute or Minimal API call does. `AddHeadlessOpenApi()`, `AddHeadlessApiSurfaceDocuments()`, and `ConfigureHeadlessOpenApi(...)` turn this on. A document built with native `AddOpenApi()` and only `AddHeadlessTransformers()` reads the controller and action attributes alone. The native generator's own parameters and responses still come from the action attributes.

---
## Headless.OpenApi

Headless document, operation, and schema transformers for the native ASP.NET Core OpenAPI generator.

### API and behavior

- `AddHeadlessOpenApi(string documentName = "v1", Action<OpenApiOptions>? configure = null)` registers one native document with the Headless transformers, then runs `configure`.
- The default title reads the product of the assembly named by `IHostEnvironment.ApplicationName`. For example, `Orders.Service` becomes `Orders Service API`. A test host can serve the same title without rewriting snapshots. If the host name is missing or the assembly cannot load, Headless uses the process entry assembly. Without a product, the existing title stays in place.
- `AddHeadlessApiSurfaceDocuments(IEnumerable<string>? documentNames = null, Action<OpenApiOptions, ApiSurfaceDescriptor>? configure = null)` registers one document per API surface, filtered to that surface's endpoints and titled from `surface.OpenApi.Title`.
- `ConfigureHeadlessOpenApi(Action<HeadlessOpenApiOptions>)` and `ConfigureHeadlessOpenApi(Action<HeadlessOpenApiOptions, IServiceProvider>)` configure the shared enrichment.
- `OpenApiOptions.AddHeadlessTransformers()` adds the transformers to a natively registered document.
- `FluentValidationRule` and `RuleContext` are the extension points for FluentValidation-to-schema rules.
- `HeadlessOpenApiOptions.StandardProblemResponses` (default `true`) documents 404, 409, and 422 on every operation. `false` turns them off API-wide.
- `HeadlessOpenApiOptions.ProblemResponseRanges` (default `true`) documents the `4XX` and `5XX` range responses on every operation. `false` turns them off API-wide, for a client generator that mishandles range keys.
- `StandardProblemResponsesAttribute` (`[StandardProblemResponses]`, `[StandardProblemResponses(false)]`) on a controller or action, and `WithStandardProblemResponses()` or `WithoutStandardProblemResponses()` on a Minimal API endpoint, route group, `MapControllers()`, or `MapApiSurface(...)`, from `Headless.Api`, turn the standard problem responses on or off for that endpoint. `ApiSurfaceOpenApiOptions.StandardProblemResponses` (`bool?`, `null` inherits) sets a surface default.
- `OperationIdAttribute` (`[OperationId("Orders_Get")]`) on an MVC action or a Minimal API handler method, and `WithOperationId("Orders_Get")` on a Minimal API endpoint, from `Headless.Api`, set the operation id the document publishes. See [Operation ids](#operation-ids).
- To document your own endpoint or feature without a reference to this package, attach the metadata it reads. From `Headless.Api.Abstractions`: `HttpContractMetadata` (endpoint headers and responses), `IEnvironmentRestrictionMetadata` (environment-restricted endpoints), `IHttpCredentialSchemeOptions` (on authentication scheme options, the credentials the scheme reads), `OperationIdAttribute`, `StandardProblemResponsesAttribute`, and `TenantCatalogResolutionDescription`. From `Headless.FluentValidation`: `IFileSizeValidator` and `IFileContentTypeValidator` (file rules).
- Problem-details schema types: `HeadlessProblemDetails`, `BadRequestProblemDetails`, `BadRequestValidationProblemDetails`, `UnauthorizedProblemDetails`, `ForbiddenProblemDetails`, `EntityNotFoundProblemDetails`, `RequestTimeoutProblemDetails`, `ConflictProblemDetails`, `PreconditionFailedProblemDetails`, `PayloadTooLargeProblemDetails`, `UnprocessableEntityProblemDetails`, `PreconditionRequiredProblemDetails`, `TooManyRequestsProblemDetails`, `InternalServerErrorProblemDetails`, `NotImplementedProblemDetails`, and `ServiceUnavailableProblemDetails`.

### Install

```bash
dotnet add package Headless.OpenApi
```

### Setup and use

To publish several documents, register each by name and set the group name of its endpoints (`WithGroupName("v2")`, `[ApiExplorerSettings(GroupName = "v2")]`). The native default `ShouldInclude` keeps the descriptions whose group matches the document name:

```csharp
builder.Services.AddHeadlessOpenApi("v1");
builder.Services.AddHeadlessOpenApi("v2");
```

Per-document customization runs after the Headless transformers:

```csharp
builder.Services.AddHeadlessOpenApi(
    configure: options =>
        options.AddDocumentTransformer(
            (document, _, _) =>
            {
                document.Info.Version = "2024-01";
                document.Servers = [new OpenApiServer { Url = "https://api.example.com" }];
                return Task.CompletedTask;
            }
        )
);
```

**Verify:** `GET /openapi/v1.json` and `GET /openapi/v2.json` each answer 200 and list only their own paths, plus every endpoint that has no group name. A customization shows in the document, here `info.version` of `2024-01` and the `servers` entry.

#### API surfaces

`AddHeadlessApiSurfaceDocuments()` infers every surface registered before it and closes surface registration, so a later surface registration throws. An explicit list publishes only the named documents. Each name must match a configured `OpenApi.DocumentName`, and an unknown name fails startup. The surface filter runs before schema generation, so another surface's paths and schemas cannot leak into a document. The filter is independent of API Explorer groups. To narrow a surface to one API Explorer group, set `ShouldInclude` in the callback, which composes with the surface filter.

```csharp
builder.Services.AddHeadlessApiSurfaceDocuments(
    configure: (options, surface) =>
    {
        options.ShouldInclude = description => description.GroupName is null or "v1";
        options.AddDocumentTransformer(
            (document, _, _) =>
            {
                document.Info.Description = $"The {surface.SurfaceName} API.";
                return Task.CompletedTask;
            }
        );
    }
);
```

**Verify:** each surface's `GET /openapi/{surface.OpenApi.DocumentName}.json` answers 200 with that surface's title and only its paths. A path from another surface in the document means the surface was registered after `AddHeadlessApiSurfaceDocuments()`.

#### Security schemes

The document publishes these security schemes under `components.securitySchemes`:

- `AddBearerSecurity` (default `true`) publishes an HTTP bearer scheme named `Bearer`.
- `AddApiKeySecurity` publishes an API-key scheme named `ApiKey` that reads `ApiKeyHeaderName`.
- `SecuritySchemes` adds any number of named schemes.
- Each registered authentication scheme whose options implement `IHttpCredentialSchemeOptions` publishes one scheme per credential: the first under the authentication scheme's name, each further one under that name plus its location. The `Headless.Api.Identity` handlers implement it. `AddApiKey()` publishes `ApiKey` (the configured `ApiKeyHeaderName` header) and, with `AllowApiKeyInQueryString`, `ApiKeyQuery` (the `ApiKeyParamName` query parameter). `AddBasicScheme()` publishes `Basic` (HTTP `basic`).

Leave `AddApiKeySecurity` off when you use those handlers. A configured scheme wins over a discovered one with the same name. Each entry in an operation's `security` array is an alternative.

For MVC and Minimal APIs, Headless combines named policies, explicit authentication schemes and inline policies through ASP.NET Core's `AuthorizationPolicy.CombineAsync`. It uses your application's `IAuthorizationPolicyProvider`, including its default and fallback policies. An unknown policy on a protected endpoint fails generation. `AllowAnonymous` skips policy lookup and scheme selection.

- When the policy names authentication schemes, the operation offers matching components by exact name and any additional credentials discovered on those handlers. An unmapped scheme adds no entry, even if that leaves the operation without `security`.
- When the policy names no schemes, the operation offers every registered component.
- Set `SecuritySchemeSelector` to override both rules. Read the combined `AuthorizationPolicy` from the selector's `ApiDescription` to map a handler to a component alias or check whether another requirement rules out delegated credentials. The selector changes only the document.

```csharp
builder.Services.ConfigureHeadlessOpenApi(options =>
{
    options.AddBearerSecurity = false;
    options.SecuritySchemes["TenantBearer"] = new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "Tenant access token.",
    };
    options.SecuritySchemes["AdministratorBearer"] = new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
    };
    // The application registers authentication handlers named Tenant and Admin.
    options.SecuritySchemeSelector = description =>
        description.GetProperty<AuthorizationPolicy>()!.AuthenticationSchemes.Select(name => name switch
        {
            "Admin" => "AdministratorBearer",
            "Tenant" => "TenantBearer",
            _ => name,
        });
});
```

**Verify:** check that an operation whose policy specifies only `Admin` lists only `AdministratorBearer` in `security`. An anonymous operation has no generated security requirement. A selector that returns an unregistered name fails document generation.

`HeadlessOpenApiOptions`:

| Property | Default | Description |
|---|---|---|
| `AddBearerSecurity` | `true` | Publishes the `Bearer` HTTP bearer (JWT) scheme |
| `AddApiKeySecurity` | `false` | Publishes the `ApiKey` header scheme |
| `ApiKeyHeaderName` | `"X-Api-Key"` | Header the built-in `ApiKey` scheme reads, the `Headless.Api.Identity` handler's default |
| `SecuritySchemes` | empty | Additional schemes by component name |
| `SecuritySchemeSelector` | `null` | Overrides the policy's scheme selection with OpenAPI component names |
| `FluentValidationRules` | empty | Rules that add to or replace `FluentValidationRule.DefaultRules` by `RuleName` |
| `ThrowOnSchemaProcessingError` | `false` | Fail generation when a FluentValidation rule throws, instead of logging and skipping it |
| `ErrorCodeAssemblies` | empty | Additional assemblies whose generated resource catalogs and public `*ErrorCodes` classes join the root `x-headless-error-codes` and `x-headless-message-codes` tables, for an external package or unloaded assembly outside the application's dependency graph |

Startup validation fails the host on an empty `ApiKeyHeaderName` while the API-key scheme is on, on an empty or `null` scheme entry, on a `null` `ErrorCodeAssemblies` entry, and on a custom scheme named `Bearer` or `ApiKey` while the matching built-in scheme is on.

#### File downloads

For a handler returning `Results<FileContentHttpResult, ProblemHttpResult>`, declare all formats for 200 in one call. Repeating `Produces` for the same status can drop earlier formats. The return type alone leaves the 200 without content because the handler chooses the media type at runtime.

```csharp
var route = app.MapGet("/reports/{format}", Download)
    .Produces<FileContentHttpResult>(200, "application/pdf", "text/markdown")
    .ProducesProblem(400);
```

For MVC, put `[ProducesResponseType<FileContentResult>(200, "application/pdf", "text/markdown")]` on the action. For a stream, use `FileStreamHttpResult` or MVC's `FileStreamResult`. These declarations describe the response. The handler still supplies the bytes and content type.

If `TypedResults.File` or `ControllerBase.File` supplies a download name, document the header with `HttpContractMetadata` from `Headless.Api`. Chain the following metadata on the Minimal API route. In MVC, add the same metadata to the matching action in a `MapControllers().Add(...)` convention. Set `Required` only if every 200 sends the header.

```csharp
var attachment = new HttpContractMetadata
{
    ResponseHeaders = [new("Content-Disposition", 200, "Attachment filename.") { Required = true }],
};
route.WithMetadata(attachment);
```

**Verify:** In `/openapi/v1.json`, check that the 200 lists both media types. PDF has `type: string` and `format: binary`. Markdown has `type: string`. Check the header against an actual download before regenerating the client.

### Design constraints

**Authorization responses follow the policies the middleware applies.**

- Headless adds 401 and selects security schemes for `[Authorize]` or `RequireAuthorization()` data, an `AuthorizationPolicy` or `IAuthorizationRequirementData` in the metadata, an MVC `AuthorizeFilter`, or a `FallbackPolicy` (which applies to every endpoint with no authorization data or policy). `[AllowAnonymous]` suppresses both additions.
- 403 also needs a named policy, roles, an effective `RequireTenant`, or any authorization requirement in an applied policy or requirement data beyond authentication alone (such as claims, roles, `PermissionRequirement`, `PermissionsRequirement`, feature, step-up, impersonation, or custom requirements; `DisableFeatureCheck` suppresses `FeatureRequirement`). `RequirePermission` adds a `PermissionRequirement`. MVC's `[Authorize("<permission>")]` is a named policy.
- A bare `[Authorize]` or `RequireAuthorization()` applies `DefaultPolicy`. With the default `DefaultPolicy` it only authenticates, so it produces 401 but not 403. A `DefaultPolicy` or `FallbackPolicy` that holds `TenantRequirement` adds 403 and the `tenantRequired` example, unless the endpoint's later tenancy metadata is `AllowMissingTenant`.
- A named policy always counts as able to refuse. Its requirements also contribute to the tenant header and the `tenantRequired` example.
- The roles of `[Authorize(Roles = ...)]` become the requirement's scopes, which OpenAPI 3.1 and later allow for any scheme type.
- A selector that returns an unregistered scheme name fails generation, because the requirement would reference a missing component.

**Errors are documented where the framework writes them.** An operation documents the error responses it declares, those its metadata and options show (authorization, `If-Match`, rate limits, feature contracts, tenancy), and the ones the server writes for an operation's shape before any handler runs:

- 400 goes on every operation that binds a body, route, query, header, form, or model-bound value. A value that fails to bind raises `BadHttpRequestException`, which the Headless exception handler writes as a 400 problem.
- 413 goes on every operation with a request body, because the server's body size limit applies to it. An endpoint whose `IRequestSizeLimitMetadata` (`[RequestSizeLimit]`) sets a limit names it. An endpoint that lifts the limit (`[DisableRequestSizeLimit]`) gets no 413.
- An endpoint whose last `IAntiforgeryMetadata` requires validation, or an MVC action guarded by `[ValidateAntiForgeryToken]` or `[AutoValidateAntiforgeryToken]` (on unsafe HTTP methods) without `[IgnoreAntiforgeryToken]`, in an app that registers antiforgery, gets an optional `AntiforgeryOptions.HeaderName` header parameter and the token reason in its 400. The token may come in the `FormFieldName` form field instead. An invalid token ends the request with 400, which the status-codes rewriter writes as a problem.
- The same endpoint in an app that registers no antiforgery gets the reason "a browser sent it from another site" in its 400, because `WebApplication` refuses a cross-site form by itself. Setting `DisableCsrfProtection` to `true` in the host configuration turns that check off, and the reason goes with it.

A status the operation already documents keeps its description. Every operation also documents the standard problem responses and the range responses below. Any other status, such as 500, is covered by the `5XX` range and appears as an exact status only when declared.

**Every operation documents 404, 409, and 422.** The exception handler and the `Result<T>` conversions write these statuses for not-found, conflict, and validation failures. Any handler or service can raise them, so endpoint metadata cannot tell which operations return them. They are documented whether the handler returns a converted `Result<T>` or a plain value and throws. An operation that does not raise them over-states its contract, and a client generated from it only gains branches it never takes.

- Every status the application mapped its own exceptions and errors to through `AddHeadlessProblemDetails(problems => ...)` joins them. It is typed with `HeadlessProblemDetails` unless the status already has a Headless problem shape (429, for example), and it follows the same control.
- The innermost setting decides, in both directions: a `StandardProblemResponsesAttribute` on the action, then on its controller, then a marker on the endpoint, its route group, or a `MapControllers()` convention, then the surface's `OpenApi.StandardProblemResponses`, then `HeadlessOpenApiOptions.StandardProblemResponses`. A marker always beats the surface setting, even on a route group around `MapApiSurface(...)`.
- Turning them off changes the document only. The endpoint still returns these statuses, and a `ValidateArguments()` endpoint with them off answers 422 with only the `4XX` range documenting it.
- An app that reads API Explorer metadata without this package (its own Swashbuckle setup, for example) sees no error statuses from the converted `Result<T>` types.

**Range responses cover the statuses no rule predicts.** Every operation lists `4XX` and `5XX` responses typed with `HeadlessProblemDetails`, the base shape every Headless problem shares, after its exact statuses, so those keep their specific schemas. Every error the framework writes is problem details, so a range is always true: a timeout, an unavailable dependency, or an application's own mapped exception reaches a generated client as a typed problem. The endpoint markers and the surface setting do not remove the ranges. `HeadlessOpenApiOptions.ProblemResponseRanges = false` does, API-wide.

Client generators differ in how they read range keys. These results come from the upstream trackers and are not checked against this package's output:

- Kiota resolves an exact status, then the range, then `default`.
- NSwag does not support range keys, and its C# generator emits code that does not compile for them ([RicoSuter/NSwag#4141](https://github.com/RicoSuter/NSwag/issues/4141)).
- openapi-generator's `typescript-fetch` ignores them ([OpenAPITools/openapi-generator#16146](https://github.com/OpenAPITools/openapi-generator/issues/16146)).

For a document that feeds NSwag or `typescript-fetch`, set `ProblemResponseRanges = false`. Its clients then read an unlisted status as an untyped error.

**Tenant catalog resolution documents what it does before authentication.** It applies when the tenant posture records the catalog resolution capability and an identifier source is registered (`Http(http => http.ResolveFromCatalog(...))`). The document reads this from registrations, so a document generated without running the pipeline is the same. An endpoint with `[SkipTenantResolution]` gets none of it.

- Each `HeaderTenantIdentifierSourceOptions.HeaderNames` entry becomes an optional header parameter. A single header becomes required when the endpoint requires a tenant and no other identifier source is registered.
- Every resolving operation documents 400 `g:tenant_identifier_invalid`. As `TenantCatalogOptions.DetailedResolutionErrors` decides, it also documents either the collapsed 404 `g:tenant_resolution_failed`, or 404 `g:tenant_unknown` plus 403 `g:tenant_disabled` and `g:tenant_identifier_mismatch`. Each carries an optional `Cache-Control` header (`no-store`).
- A status the operation already documents keeps its description, and its example stays under a name (`badRequest`, `notFound`, `forbidden`) beside the tenant examples. With the standard problem responses on, the tenant 404 always joins the standard 404. A 400 declared as a validation problem gets no tenant example, because its schema has no `error` member.
- Each host template of `AddHostSource` without a `?` or `*` label adds a server `https://{template}` with a `tenant` variable, after the servers the document already lists.

**Rate-limit and entity-tag responses follow metadata and options.** A limiter applies when the endpoint carries `EnableRateLimitingAttribute` (`RequireRateLimiting(...)`, `[EnableRateLimiting]`) or `RateLimiterOptions.GlobalLimiter` is set. `DisableRateLimiting` anywhere in the metadata removes it, as in the middleware. The documented status is `RateLimiterOptions.RejectionStatusCode`: 429 after `UseHeadlessProblemDetails()`, the native 503 otherwise. The document cannot see whether `UseRateLimiter()` runs. A 2xx response whose body type implements `IHasEntityTag`, or is a single-value envelope (`DataEnvelope<T>`, `ValueEnvelope<T>`, `OperationsDataEnvelope<T>`) whose `T` implements it, documents an optional `ETag` header. The body type decides, because the document cannot see whether the entity-tag profile (`AddHeadlessMvcEntityTagConcurrency()`, or `AddHeadlessMinimalApiEntityTagConcurrency()` with `.WithEntityTag()`) is on.

**Feature contracts render without feature references.** An endpoint's `HttpContractMetadata` (`Headless.Api.Abstractions`) becomes header parameters, responses, and response headers:

- Each request header becomes a `header` parameter with a `string` schema.
- Each response becomes an operation response. Its error statuses then get their typed problem-details schema and example.
- Each response header becomes a `string` header on every documented response whose status falls in its range.

An entry the operation already has keeps its own description. A header the handler binds is reused and becomes required only when the metadata requires it. A declared response or response header is not replaced. `.RequireIdempotencyKey()` and `.WithIdempotency(...)` attach this metadata, so an idempotent endpoint documents its key header and rejections. See [Headless.Idempotency.ResponseReplay](idempotency.md#headlessidempotencyresponsereplay). A controller action renders the metadata a `MapControllers()` convention attaches (`MapControllers().WithMetadata(...)`, `.RequireIdempotencyKey()`) as well as its attributes.

**A converted `Result<T>` or `Result` publishes only its success response.** The types with a `T` publish 200, 201, or 202 with `T`. The types without one publish 204, or 202 with no body. They are `Results<Ok<T>, ApiErrorHttpResult>` and its `NoContent`, `Created<T>`, `Accepted<T>`, and `Accepted` forms, and `ApiErrorHttpResult` publishes nothing by itself.

Their error responses come from the transformers like any other operation's, so an anonymous endpoint lists no 401 or 403.

**Every non-nullable property is required.** The native generator requires only `required` members and constructor parameters. Headless treats a non-nullable property as always present, so a generated client gets a non-optional member for it, and a request body must send it. A nullable property of a component type (`Address? ShippingAddress`) stays out of `required` and is published as `oneOf: [null, $ref]`.

**A type parameter member follows the type argument at the use site.** `DataEnvelope<User>` and `DataEnvelope<User?>` are one runtime type, so the native generator publishes one schema for both, with every reference-typed `T` member nullable. Headless reads the annotation where the type is used: the MVC action's or Minimal API handler's declared return type (through `Task<>`, `ActionResult<>`, `Results<...>`, `Ok<>`, and similar wrappers), the JSON body parameter, and the members of every type those reach, nested generic types and generic base types included.

- The component named for the type (`DataEnvelopeOfUser`) describes the use with non-nullable arguments: its `T` member is non-nullable and `required`.
- A use with a nullable reference argument gets a component named with `Nullable` before that argument (`DataEnvelopeOfNullableUser`) whose `T` member is nullable. The plain component is dropped when nothing refers to it any more.
- A use whose schema comes out the same, such as `Page<User?>` whose only `T` use is in `IReadOnlyList<T>`, keeps the plain component.
- A member declared `T?` stays nullable for every argument.
- A value-type argument is part of the runtime type. `DataEnvelope<int>` publishes `DataEnvelopeOfint`, and `DataEnvelope<int?>` publishes `DataEnvelopeOfNullableint`. Native naming gives both `DataEnvelopeOfint`, and the second reuses the first one's schema. A custom `OpenApiOptions.CreateSchemaReferenceId` keeps its own ids for these types. Nullable reference variants always use the default naming.
- A use with no annotation reads as non-nullable, as the native generator reads an oblivious type. This covers `[ProducesResponseType(typeof(DataEnvelope<User>), 200)]` on an `IActionResult` action, and a Minimal API lambda whose return type is inferred, because the compiler emits no nullable annotations for an inferred lambda return type. To publish a nullable argument, declare the return type (`DataEnvelope<User?> () => ...`) or use a method.
- The element of a collection (`IReadOnlyList<T>` items) is always published non-nullable by the native generator, whatever the argument.

**Primitives are inlined.** A type that implements `IPrimitive<T>` serializes as its underlying value through its own converter, which the native generator cannot see through. Its schema becomes the underlying JSON type and format (`MoneyAmount` is `number`/`decimal`, `Month` is `integer`/`int32`, `AccountId` and `UserId` are `string`), nullable for `T?` in JSON bodies (and non-nullable on header, query, path, and form parameters), and it gets no component. Collections and dictionaries of primitives publish typed `items` and `additionalProperties` schemas. A string primitive with `[PrimitiveLength(min, max)]` (`Headless.Primitives.Generator`) also gets `minLength` and `maxLength`, unless the attribute sets `validate: false`. A primitive that wraps another primitive (`Price : IPrimitive<Amount>`) takes the innermost value's type and format, and the tightest `[PrimitiveLength]` bounds across the chain, because a value must pass every primitive in it. Nothing else about a primitive reaches the document. Primitives from every assembly need no registration.

**`LocalizedText` publishes as a string-map component.** `LocalizedText` (`Headless.Primitives`) serializes through `LocalizedTextJsonConverter` as a flat JSON object mapping BCP-47 culture tags to strings (`{"ar":"...","en":"..."}`) and does not implement `IPrimitive<T>`. Headless publishes its `LocalizedText` component with `"type": "object"` and `"additionalProperties": { "type": "string" }` (no `properties`), preserving its XML summary, nullable `oneOf: [$ref, null]` properties, and typed `items` / `additionalProperties` on collections and dictionaries of `LocalizedText`. When a custom `CreateSchemaReferenceId` returns `null` for `LocalizedText`, the object map is inlined instead (with `"type": ["object", "null"]` on nullable properties).

**FluentValidation rules.** The type's `IValidator<T>` is resolved from the document-generation scope. Rules map to schema keywords as follows:

| Rule | Schema effect |
|---|---|
| `NotNull`, `NotEmpty` | Adds the property to `required` and removes nullability (a nullable reference collapses from `oneOf: [null, $ref]` to the reference) |
| `NotEmpty` | Also sets `minLength: 1` on strings, `minItems: 1` on arrays, or `minProperties: 1` on objects (keeping the tightest bound when combined with `Length` or `MinimumLength`) |
| `Length`, `MinimumLength`, `MaximumLength`, `ExactLength` | `minLength`, `maxLength` |
| `Matches` | `pattern` |
| Comparisons, `InclusiveBetween` | `minimum`, `maximum` |
| `GreaterThan`, `LessThan`, `ExclusiveBetween` | The numeric `exclusiveMinimum`, `exclusiveMaximum`, with no `minimum` or `maximum` |
| `EmailAddress` (ASP.NET Core-compatible mode) | `pattern: ^[^@]+@[^@]+$` |

- Unconditional `Include()` chains are followed, each validator once, so an include cycle ends.
- A child validator chosen from the instance (`SetValidator(x => new NameValidator(x.Kind))`, `Include(x => ...)`) cannot be built without a request. It is logged as a warning and skipped. With `ThrowOnSchemaProcessingError` set, it fails generation instead.
- A rule or component under `When` or `Unless` is skipped, because it does not hold for every request.
- `RuleForEach` constraints land on `items`. A `RuleForEach` `NotNull` or `NotEmpty` never makes the collection itself required, because FluentValidation skips a null collection.
- A parameter bound from one property or constructor parameter of an `[AsParameters]` or `[FromQuery]` type takes the concrete bound type's rules (including inherited properties and unconditional `Include()` chains).
- An MVC `[FromForm]` model publishes each leaf property as its own multipart part (`Avatar`, `Name.First`). Each part takes the same rules and `required` that a JSON body member gets, from the model's validator under the part's path (`RuleFor(x => x.Name.First)`) and, at each nested level, from the validator registered for that level's type or attached with `SetValidator`. A part is `required` when its property is non-nullable or a `NotNull` or `NotEmpty` rule applies. The exception is a part below a nullable or optional object (`Backup.Number` with `ProfilePhone? Backup`), because a flat form cannot express "required when the parent is sent". A file part stays a `$ref` to the shared `IFormFile` component, so its constraints are only `required` and the file description below.
- A Minimal API `[FromForm]` model is published as a component, which takes the rules like a JSON body.
- The `Headless.Api.FluentValidation` file rules on a form model (`[FromForm]` in a Minimal API, or the type that declares an MVC form property) describe its file parts. `ContentTypes` sets the part's multipart encoding `contentType`, and several rules intersect. The accepted types and the size bounds of `FileNotEmpty`, `GreaterThanOrEqualTo`, and `LessThanOrEqualTo` (the tightest win) join the part's description, beside its `$ref`, so the shared `IFormFile` component stays unchanged. OpenAPI has no keyword for the size of a binary part (`maxLength` counts characters), so the bounds are text only. A custom rule takes part by implementing `IFileSizeValidator` or `IFileContentTypeValidator`.

**Explicit MVC binder names prefix property paths.** `[FromForm(Name = "upload")] UpdateAvatar form` publishes `upload.Avatar`, the name MVC binds, rather than `Avatar`. `[FromQuery(Name = "filter")]` on a complex parameter likewise publishes `filter.First` and its other property paths. A parameter's explicit name wins over the type's `[ModelBinder(Name = "...")]` name. With neither name, the paths stay unprefixed. Prefixed form parts keep their validation constraints, `required` status, file descriptions, and encoding keys. JSON bodies are not expanded into parameter paths.

**Nested JSON rules constrain only their use site.** A root rule such as `RuleFor(x => x.Name.First).NotEmpty().MaximumLength(20)` constrains the `name` property of that root type, not the shared `PersonName` component. The property becomes `allOf: [$ref, overlay]`: the first entry keeps the `PersonName` reference, and the overlay's `properties.first` has `type: string`, `minLength: 1`, and `maxLength: 20`.

- The overlay lists `first` in `required` only when a `NotNull` or `NotEmpty` rule applies.
- Another type that uses `PersonName` without the root rule keeps its plain reference.
- Deeper member chains nest the overlay's properties, and property names follow the configured JSON names.
- A nullable `Name?` keeps its null alternative outside the `allOf`, so a nested required rule does not make `Name` itself required or non-nullable.
- The rules apply to JSON request and response types and follow unconditional `Include()` chains.
- A nested `RuleForEach` constrains the items of the overlay's array. `RuleForEach(x => x.Address.Lines).MaximumLength(50)` gives the overlay's `properties.lines` `type: array` and `items` with `type: string` and `maxLength: 50`, while the shared `Address` component keeps its plain items. A `RuleForEach` `NotNull` or `NotEmpty` constrains the items and never lists the collection in the overlay's `required`.
- A `RuleForEach` over a collection published without `items`, such as a dictionary, is skipped.

**Problem-details schemas describe what the response carries.** Each known status gets its typed schema as a shared component, referenced from every operation, with a nested `ProblemDetailsError` component (`code`, `message`, and an optional `params`). The `4XX` and `5XX` ranges reference `HeadlessProblemDetails`, which carries only the members every problem shares.

- `error` is required on 400, 401, 403, 404, 409, 412, 428, 429, and 503, and optional and nullable on 408 and 501. 413 and 500 publish no `error`, although the 413 of an idempotent endpoint whose body is too large to hash sends one (`g:idempotency_body_too_large`). 422 carries `errors` by field instead.
- `retryAfter` is required on 429 and optional on 503, matching the `Retry-After` header (required on 429, optional on 503).
- `limit` and `windowSeconds` on 429 (`TooManyRequestsProblemDetails`) are optional and nullable. They appear only when the rejecting limiter publishes `HeadlessRateLimitMetadata.Limit` or `HeadlessRateLimitMetadata.Window` (such as `PartitionedAttemptRateLimiter`).
- `buildNumber` and `commitNumber` are required and nullable (`["null", "string"]`) on every problem schema. The keys are always present on the wire, and their values are `null` when the host has no such build metadata (for example, `commitNumber` when the assembly informational version has no `+commit` suffix, or `buildNumber` when no file version is declared).
- A 400 declared as `HttpValidationProblemDetails` (`ProducesValidationProblem()`, or the .NET `AddValidation()` filter) gets `BadRequestValidationProblemDetails` instead: the native title, no `detail`, and `errors` as member names mapped to plain message arrays, plus the Headless diagnostics members.
- The native `ProblemDetails` and `HttpValidationProblemDetails` components a declaration published are removed when no response references them any more.
- Other media types the endpoint declared for an error response keep their schema. Only `application/problem+json` is typed, and only when the endpoint declared no problem type of its own there. `Produces<SeatTakenProblem>(409, "application/problem+json")` keeps the `SeatTakenProblem` schema and gets no example. The native `ProblemDetails` and `HttpValidationProblemDetails` that `ProducesProblem()`, `ProducesValidationProblem()`, and `[ProducesResponseType<ProblemDetails>]` declare are replaced.
- Example text is English, because a cached document is served to readers of every culture.

#### Operation ids

An explicit id wins: `WithOperationId("Orders_Get")` on a Minimal API endpoint, or `[OperationId("Orders_Get")]` on an MVC action or a Minimal API handler method. The innermost one wins, so an endpoint's own id beats its route group's. Next comes a route or endpoint name (`WithName`, `[HttpGet(Name = ...)]`). An unnamed MVC action becomes `{Controller}_{Action}` without an `Async` suffix. An unnamed Minimal API endpoint takes the name of its action:

- An endpoint mapped for a mediator request takes the request's name: `MapPost<CancelOrder>(...)` is `CancelOrder`.
- An endpoint mapped to a handler method takes the method's name, without a leading `_` or an `Async` suffix: `MapPost("/{id}/cancel", CancelOrder)` is `CancelOrder`. Name the handler after the whole action, not `Cancel`, because the client sees the name without its class.
- Handlers that share a name in one document all take their path's id instead, so `GetById` in two groups gives `GetOrdersById` and `GetCustomersById`. So does a handler whose name repeats an explicit id.

A lambda, a local function, and a generic request have no usable name, so their endpoint becomes its method plus its path segments:

- A literal segment adds its words.
- A segment that is only a parameter adds `By` and the parameter name, with its constraint, default, optional, and catch-all markers dropped. The list and the item of one resource therefore get distinct ids whatever order they are mapped in: `GET /things` is `GetThings`, `GET /things/{id:guid}` is `GetThingsById`, `GET /orders/{orderId}/items/{itemId?}` is `GetOrdersByOrderIdItemsByItemId`, and `GET /files/{**path}` is `GetFilesByPath`.
- A parameter that shares its segment with literal text adds nothing. It is a prefix every operation of a group shares, such as an API version, so `GET /v{version}/things` is `GetVThings` and `GET /v{version}/things/{id}` is `GetVThingsById`.
- Derived ids that still repeat inside one document are numbered in path order, as a last resort. A derived id that collides with an explicit id is numbered, and the explicit id keeps its name.

An explicit id must be unique within its document. Two operations with the same explicit id fail the document: generating it throws an `InvalidOperationException` that names the document, the id, and each operation, so the request for `/openapi/{documentName}.json` fails. `WithOperationId(...)` on a route group gives its id to every endpoint below it that sets none of its own, so a group with two such endpoints fails the same way. Set the id on each endpoint instead.

Set an id with `WithOperationId(...)` when it must not follow the handler or the path, such as when you move a controller to Minimal API and generated clients must keep their method names. Do not use `WithName` for that. `WithName` registers an endpoint name for link generation, and ASP.NET Core requires endpoint names to be unique across the app: a repeated name fails every request with `InvalidOperationException` (`Duplicate endpoint name ... Endpoint names must be globally unique`). An explicit id registers nothing, so endpoints in different documents, such as two API surfaces, may publish the same id.

```csharp
// Minimal API: on the endpoint.
app.MapGet("/orders/{id:guid}", (Guid id) => TypedResults.Ok(id)).WithOperationId("Orders_Get");

// MVC: on the action.
[HttpGet("{id:guid}")]
[OperationId("Orders_Get")]
public IActionResult Get(Guid id) => Ok(id);
```

**Verify:** `GET /openapi/{documentName}.json` lists the operation with `"operationId": "Orders_Get"`.

#### Client semantics extensions

Every Headless document carries `x-headless-*` vendor extensions that tell a client generator, in any language, what an operation needs and what it can answer. The extensions reflect endpoint metadata and application options. A generator plugin may rely on their shapes. A tool that ignores `x-` extensions still sees the same document, except for two changes it can observe: every header parameter is a string, and a declared error code whose status the operation did not list adds that problem response.

| Extension | Where | Shape | Present when |
| --- | --- | --- | --- |
| `x-headless-idempotency` | operation | `{ "header": string, "required": boolean }` | The idempotency middleware covers the operation (`[RequireIdempotencyKey]`, `.RequireIdempotencyKey()`, `.WithIdempotency(...)`). `header` is the application-level `HttpIdempotencyOptions.HeaderName` (`Idempotency-Key` by default), and `required` is `KeyRequired`. The header parameter is still declared. |
| `x-headless-problem-codes` | operation | `[{ "status": integer, "code": string }]`, ordered by status, then code | The operation can answer at least one known error code: the `If-Match` precondition codes of `[RequireIfMatch]` (400 `g:if_match_invalid`, 412 `g:precondition_failed`, 428 `g:if_match_required`, and 400 `g:if_none_match_invalid` for create-only writes), the idempotency codes of the endpoint's options, and every `(statusCode, code)` pair the endpoint declares with `ProducesErrorCode`. |
| `x-headless-entity-tag-source` | operation | string: an `operationId` | An `If-Match` write declares a GET in the document as its [tag source](#declare-an-entity-tag-source), or a GET on the same path template documents `ETag` on a successful response. |
| `x-headless-error-codes` | document root | `[{ "code": string, "constants": [{ "package": string, "type": string, "group": string, "name": string }], "description"?: string, "params"?: JsonSchema }]`, ordered by code | Always. Every error code from generated resource catalogs (`Headless.Resources.Generator`), public `*ErrorCodes` classes, and endpoint `ProducesErrorCode` declarations. Generated catalog entries include a JSON Schema 2020-12 object `params` built from their declared `@<key>.params` types and the application's `JsonSerializerOptions` (empty `properties` means none declared in the catalog; `additionalProperties: true` keeps extra `.WithParam(...)` entries valid, and `any` parameters are omitted from `required`) and an optional `description` from `@<key>.description`. The framework's own codes, `CommonErrorCodes` and the built-in validator codes of `FluentValidatorErrorCodes` included, publish `params` too; your hand-written `*ErrorCodes` classes and endpoint-only codes omit `params` and `description`. See [the wire contract](api/errors-and-localization.md#the-wire-contract-for-non-net-clients). |
| `x-headless-message-codes` | document root | `[{ "code": string, "constants": [{ "package": string, "type": string, "group": string, "name": string }], "description"?: string }]`, ordered by code | Present when one or more assemblies register generated `*Messages` catalogs via `ResourceCatalogAttribute`. Includes optional `description` from `@<key>.description`. |
| `x-headless-headers` | document root | `[{ "name": string, "package": string, "constant": string }]`, ordered by name | Always. The `HttpHeaderNames` table of the wire contract. |

Every header parameter's schema is `{ "type": "string" }`, because a header travels as text. A bound `[FromHeader] int` header is a string in the document, not an integer.

What the extensions leave out:

- An operation with no such metadata gets no `x-headless-problem-codes`. A code is never guessed: the 404, 409, and 422 that [standard problem responses](#headlessopenapi) add to every operation carry no listed code, and validation field codes depend on the validator, so they are not listed per operation.

**Add your own codes to the table.** Define catalogs with `Headless.Resources.Generator` (recommended; zero-reflection `[assembly: ResourceCatalogAttribute]` registration for both error and message codes) or keep constants in a public static `*ErrorCodes` class. The tables discover your application's project assemblies, MVC application parts, endpoint assemblies, and referenced Headless packages from the host's dependency graph, independent of runtime assembly load order, and exclude third-party packages. When codes live in an assembly outside that set, such as a shared NuGet contracts package with hand-written `*ErrorCodes` classes or a dynamically loaded plugin, add that assembly:

```csharp
builder.Services.ConfigureHeadlessOpenApi(options =>
    options.ErrorCodeAssemblies.Add(typeof(OrderErrors).Assembly)
);
```

Declare the error codes and HTTP statuses your own handler or services answer so a generated client can branch on them per operation. The declaration is optional: the root table already lists every catalog code. A status the operation does not document yet is added as a typed problem response:

```csharp
// Minimal API: on the endpoint or its route group.
app.MapPost("/orders", CreateOrder)
    .ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.OutOfStock)
    .ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.PriceChanged)
    .ProducesErrorCode(StatusCodes.Status422UnprocessableEntity, OrderErrors.Codes.PriceChanged);

// MVC: on the action or the controller, once per status/code pair.
[HttpPost]
[ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.OutOfStock)]
public IActionResult Create(CreateOrderRequest request) => Ok();
```

`ProducesErrorCodeAttribute` (`Headless.Api.Abstractions`) throws `ArgumentOutOfRangeException` when `statusCode` is outside 400 to 599 and `ArgumentException` when `code` is empty or whitespace.

To fail a test when an endpoint answers a code it does not declare, call `EndpointAssertions.ShouldBeValid` with `RequireErrorCodes`. See [Undeclared error codes](testing.md#undeclared-error-codes).

A middleware or filter you write declares its codes through `HttpContractMetadata`: set `ErrorCodes` on each `HttpResponseDescription`, and set `IdempotencyKey` to the key header when the feature makes retries safe (see [the API guide](api.md)).

**Verify:** `GET /openapi/v1.json` lists your code in the root `x-headless-error-codes` (and message codes in `x-headless-message-codes` when present), shows `x-headless-problem-codes` on the endpoint with your code beside its declared status, `x-headless-idempotency` on each idempotent write, and `x-headless-entity-tag-source` on each `If-Match` write with a declared or inferred source. In a test, request the document through `WebApplicationFactory` and assert each extension.

##### Declare an entity tag source

Name the GET that returns the strong `ETag` the write accepts. Either reference an MVC GET action by controller type and `nameof(...)` so renames stay compile-time checked (`[EntityTagSource<TController>(nameof(...))]`, `[EntityTagSource(typeof(TController), nameof(...))]`, or `WithEntityTagSource<TController>(nameof(...))`), or pass its published `operationId` with matching casing (pin the read's id with `WithOperationId` or `[OperationId]` to keep string references stable when routes change). Apply `WithEntityTagSource` or `[EntityTagSource]` from `Headless.Api` to the write, controller, or route group:

```csharp
app.MapGet("/orders/{id:guid}", ReadOrder).WithOperationId("Orders_Get");
app.MapPost("/orders/{id:guid}/approval", ApproveOrder)
    .RequireIfMatch()
    .WithEntityTagSource("Orders_Get");
```

```csharp
[HttpPost("{id:guid}/approval")]
[RequireIfMatch]
[EntityTagSource<OrdersController>(nameof(OrdersController.GetByIdAsync))]
public IActionResult Approve(Guid id) => ApproveOrder(id);
```

OpenAPI resolves a controller-and-action reference against the document's `GET` operations after operation id assignment and deduplication, so it emits the read's published `operationId` whether it came from `{Controller}_{Action}`, `[HttpGet(Name = ...)]`, `[OperationId(...)]`, or deduplication numbering. Always name the concrete routed controller type that serves the GET (not an abstract base controller that declares an inherited method). When one GET action carries several `[HttpGet]` route templates, OpenAPI picks the route matching the write's path template or else the first in path order. When more than one `GET` action method on the same controller matches in the same document (for example, overloaded `GET` methods), document generation throws `InvalidOperationException`; disambiguate with distinct action method names or pin the target read with `[OperationId]` and reference it by string.

An endpoint's or action's own declaration takes precedence over its route group's or controller's. The declaration changes OpenAPI only. The read must emit the tag at runtime, even when its successful response metadata omits the header. If the target does not match a GET in a particular document, such as a surface or version that excludes it, that document omits the extension for the write.

When there is no declaration, OpenAPI infers a source from a GET on the write's own path that documents an `ETag` response header on a `2xx` response, or else from the unique GET sharing the write's normalized path template (parameter names ignored, so `/orders/{id}` matches `/orders/{orderId}`). When multiple distinct GET paths share one template without an exact-path match, inference omits the extension rather than guessing. If the runtime already sends the tag from an untyped GET, declare that source explicitly or return a typed result that documents the tag.

### Runtime behavior

- `AddHeadlessOpenApi` and `AddHeadlessApiSurfaceDocuments` call native `AddOpenApi` and register `HeadlessOpenApiOptions` with startup validation.
- The environment-restriction filter applies to a document registered with native `AddOpenApi(...)` and `AddHeadlessTransformers()` only once `AddHeadlessOpenApi`, `AddHeadlessApiSurfaceDocuments`, or `ConfigureHeadlessOpenApi` is called. It runs after every `ShouldInclude` you set in a configure callback.
- Authentication schemes are read on every generation, so a scheme added at run time appears in the next document generated rather than served from a cache.
- The native generator builds the document per request. `MapHeadlessEndpoints()` caches the response with output caching unless `OpenApi.CacheDocument` is `false`.

---
## Headless.OpenApi.Scalar

Scalar API documentation UI that renders the OpenAPI documents served at `/openapi/{documentName}.json` as an interactive browser UI.

### API and behavior

- `MapScalarOpenApi(Action<ScalarOptions>?, string endpointPrefix)` mounts Scalar at the given prefix (default `/scalar`) and reads documents from `/openapi/{documentName}.json`.
- Every Scalar option is overridable in the `setupAction` callback. The [Configuration](#configuration) table lists the defaults the framework sets.

### Design constraints

**The UI reads a fixed document route.** `MapScalarOpenApi` sets `options.OpenApiRoutePattern = "/openapi/{documentName}.json"` before it calls your callback. This matches `MapHeadlessEndpoints()`'s default `OpenApi.RoutePattern`, `MapOpenApi("/openapi/{documentName}.json")`, and native `MapOpenApi()` without a pattern. If you change the document route, override `OpenApiRoutePattern` in `setupAction`, or the UI points at a 404.

**Any OpenAPI JSON source works.** The package does not reference `Headless.OpenApi`. It calls `Scalar.AspNetCore`'s `MapScalarApiReference`, which works with any OpenAPI JSON served at the route pattern. For surface documents, add one Scalar document per surface with `options.AddDocument(surface.OpenApi.DocumentName, surface.OpenApi.Title)`.

### Install

```bash
dotnet add package Headless.OpenApi.Scalar
```

### Setup and use

```csharp
var app = builder.Build();

app.MapOpenApi("/openapi/{documentName}.json");
app.MapScalarOpenApi();
```

With custom options:

```csharp
app.MapScalarOpenApi(
    setupAction: options =>
    {
        options.DarkMode = false;
        options.Layout = ScalarLayout.Classic;
    },
    endpointPrefix: "/docs"
);
```

**Verify:** `GET /scalar` (or the custom `endpointPrefix`, here `/docs`) answers 200, and the page loads the document from `/openapi/{documentName}.json` without a 404.

### Configuration

`MapScalarOpenApi` accepts an optional `Action<ScalarOptions>` and an `endpointPrefix` string (default `"/scalar"`) that sets where Scalar is mounted. The framework sets these values before it calls the callback, and you can override any of them in `setupAction`:

| Setting | Framework default |
|---|---|
| `OpenApiRoutePattern` | `/openapi/{documentName}.json` |
| `DarkMode` | `true` |
| `HideDarkModeToggle` | `false` |
| `Layout` | `ScalarLayout.Modern` |
| `TagSorter` | `TagSorter.Alpha` |
| `OperationSorter` | `OperationSorter.Method` |
| `EnabledTargets` | C#, Go, JavaScript, Node, PowerShell, Shell |
| `EnabledClients` | HttpClient, Curl, Axios, Fetch, XHR, WebRequest, Wget, HTTPie |

### Runtime behavior

- Mounts the Scalar UI at `{endpointPrefix}` (default `/scalar`) through `MapScalarApiReference`.
