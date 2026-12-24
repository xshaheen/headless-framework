# Headless.OpenApi

Headless enrichment for ASP.NET Core OpenAPI documents: typed problem details, authorization responses, security schemes, FluentValidation constraints, primitive mappings, stable operation ids, and the `x-headless-*` extensions a client generator reads.

## Why use this package

The native `Microsoft.AspNetCore.OpenApi` generator leaves gaps that matter to generated clients: numbers read from strings become `integer | string` unions, non-nullable properties are not required, controller actions have no operation id, error responses carry an untyped `ProblemDetails`, and nothing tells a client which operations need an `Idempotency-Key` or an `If-Match` tag, or which error codes each can answer. This package closes them with document, operation, and schema transformers, applied by one `AddHeadlessOpenApi()` call or by `AddHeadless()`.

For `If-Match` writes, `WithEntityTagSource(...)` on Minimal APIs and `[EntityTagSource(...)]` / `[EntityTagSource<TController>(...)]` on MVC actions or controllers can name the GET that supplies the tag. See [Declare an entity tag source](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/openapi.md#declare-an-entity-tag-source).

For [file downloads](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/openapi.md#file-downloads), declare the media types together with `Produces<FileContentHttpResult>` or MVC's `[ProducesResponseType<FileContentResult>]`. The document describes the bytes or text each format carries.

## Publish your application's error and message codes

Declare error and message codes with `Headless.Generator.Resources` (zero-reflection assembly registration) or in a public static `*ErrorCodes` class as `public const string` fields. The document's root `x-headless-error-codes` and `x-headless-message-codes` tables discover your application's project assemblies and referenced Headless packages deterministically alongside `ProducesErrorCode` declarations, excluding unrelated third-party packages. For an external package or unloaded assembly outside that graph, add it with `ConfigureHeadlessOpenApi(options => options.ErrorCodeAssemblies.Add(typeof(OrderErrors).Assembly))`.

Optionally declare an error code and its HTTP problem status on an endpoint so the operation's `x-headless-problem-codes` lists it for generated clients:

```csharp
app.MapPost("/orders", CreateOrder).ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.OutOfStock);

[ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.OutOfStock)] // on an MVC action or controller
```

The declarations are endpoint metadata (`ProducesErrorCodeAttribute`), so a test can read an endpoint's declared set without generating the document. The [OpenAPI guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/openapi.md#client-semantics-extensions) documents every `x-headless-*` extension.

## Install

```bash
dotnet add package Headless.OpenApi
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [OpenAPI guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/openapi.md#headlessopenapi)
