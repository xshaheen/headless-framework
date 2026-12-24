# Headless.Authentication.InMemory

In-memory challenge, session, and TOTP authenticator storage provider for Headless authentication.

## Why use this package

Runs the full challenge, encrypted TOTP and recovery-code, rotation, grace-window, reuse-detection, and impersonation contracts in process memory for tests and local development without external databases.

## Install

```bash
dotnet add package Headless.Authentication.InMemory
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Authentication guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#headlessauthenticationinmemory)
- [Where Headless fits with OAuth 2.0 and OIDC](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#where-headless-fits-with-oauth-20-and-oidc)
