# Headless.Authentication.Identity

ASP.NET Core Identity credential verifiers for Headless authentication: password, replay-guarded TOTP, and .NET 10 passkeys.

## Why use this package

Verifies passwords, authenticator TOTP codes, and WebAuthn passkey assertions through the common `ICredentialVerifier<T>` contract without minting sessions on its own, so both Headless sessions and OpenIddict custom grants can call them.

## Install

```bash
dotnet add package Headless.Authentication.Identity
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Authentication guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#headlessauthenticationidentity)
- [Where Headless fits with OAuth 2.0 and OIDC](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#where-headless-fits-with-oauth-20-and-oidc)
