# Headless.Api.MinimalApi

Framework integration for ASP.NET Core Minimal APIs with JSON configuration, mediator dispatch, `Result<T>` responses, and validation filters.

## Why use this package

Provides consistent JSON serialization, validation, and one-line mediator endpoints that bind from the route, the query string, and the body and whose `Result<T>` responses document themselves in OpenAPI, matching the framework's conventions. A class that implements `IEndpointGroup` declares a set of endpoints, and a source generator in the package maps every one of them with a single call. Exception-to-ProblemDetails mapping is handled globally by `Headless.Api`'s `HeadlessApiExceptionHandler` (registered via `AddHeadlessProblemDetails()`).

## Install

```bash
dotnet add package Headless.Api.MinimalApi
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [API & Web guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/api/minimal-api.md#headlessapiminimalapi)
