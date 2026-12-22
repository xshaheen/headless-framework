# Headless.Authentication.AspNetCore

ASP.NET Core integration for Headless authentication: JWT bearer validation with automatic impersonation liveness checks, opt-in session liveness checks, and path-scoped query-string token transport; JWKS endpoint mapping; `HttpOnly` + `Secure` refresh-token cookies; and MVC and Minimal API step-up and same-origin CSRF gates.

## Why use this package

Wires Headless-issued JWTs into ASP.NET Core authentication and authorization with stateless validation for normal tokens, automatic store liveness checks for `act`-bearing impersonation tokens, hardened `__Host-` refresh-token cookies (one per realm, persistent or ending with the browser), fail-closed `[RequireSameOrigin]` / `.RequireSameOrigin()` CSRF guards, and `[RequiresStepUp]` / `.RequireStepUp(...)` gates on both MVC and Minimal API endpoints.

## Install

```bash
dotnet add package Headless.Authentication.AspNetCore
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Authentication guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#headlessauthenticationaspnetcore)
- [Where Headless fits with OAuth 2.0 and OIDC](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#where-headless-fits-with-oauth-20-and-oidc)
