# Headless.OpenApi

Headless enrichment for ASP.NET Core OpenAPI documents: typed problem details, authorization responses, security schemes, FluentValidation constraints, primitive mappings, stable operation ids, and the `x-headless-*` extensions a client generator reads.

## Why use this package

The native `Microsoft.AspNetCore.OpenApi` generator leaves gaps that matter to generated clients: numbers read from strings become `integer | string` unions, non-nullable properties are not required, controller actions have no operation id, error responses carry an untyped `ProblemDetails`, and nothing tells a client which operations need an `Idempotency-Key` or an `If-Match` tag, or which error codes each can answer. This package closes them with document, operation, and schema transformers, applied by one `AddHeadlessOpenApi()` call or by `AddHeadless()`.

For `If-Match` writes, `WithEntityTagSource(...)` on Minimal APIs and `[EntityTagSource(...)]` on MVC actions can name the GET that supplies the tag. See [Declare an entity tag source](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/openapi.md#declare-an-entity-tag-source).

## Publish your application's error codes

Keep each code your application answers in a public static `*ErrorCodes` class, as a `public const string` marked `[ErrorCodeStatus]`. The document's root `x-headless-error-codes` table lists it with its statuses beside the framework's codes, with no other step. For a class in an assembly nothing may have loaded yet, add it with `ConfigureHeadlessOpenApi(options => options.ErrorCodeAssemblies.Add(typeof(OrderErrorCodes).Assembly))`.

Optionally declare the code on the endpoint too. The operation's `x-headless-problem-codes` then lists it, so a generated client can branch on it per operation:

```csharp
public static class OrderErrorCodes
{
    [ErrorCodeStatus(409)]
    public const string OutOfStock = "orders:out_of_stock";
}

app.MapPost("/orders", CreateOrder).ProducesErrorCode(typeof(OrderErrorCodes), OrderErrorCodes.OutOfStock);

[ProducesErrorCode(typeof(OrderErrorCodes), OrderErrorCodes.OutOfStock)] // on an MVC action or controller
```

The declarations are endpoint metadata (`ProducesErrorCodeAttribute`), so a test can read an endpoint's declared set without generating the document. The [OpenAPI guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/openapi.md#client-semantics-extensions) documents every `x-headless-*` extension.

## Install

```bash
dotnet add package Headless.OpenApi
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [OpenAPI guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/openapi.md#headlessopenapi)
