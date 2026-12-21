# Headless.Authentication.Abstractions

Contracts for Headless sign-in infrastructure: challenges, encrypted TOTP authenticators and recovery codes, credential verifiers, single-row rotating sessions, RFC 8693 impersonation, JWT/JWKS issuance, claims enrichment, and step-up flow policy.

## Why use this package

Lets application and domain libraries depend on `IChallengeService`, `ITotpService`, `ICredentialVerifier<T>`, `ISessionManager`, `IImpersonationManager`, and `IAuthenticationFlowEvaluator` without pulling in database drivers, ASP.NET Core, or Identity.

## Install

```bash
dotnet add package Headless.Authentication.Abstractions
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Authentication guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#headlessauthenticationabstractions)
- [Where Headless fits with OAuth 2.0 and OIDC](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#where-headless-fits-with-oauth-20-and-oidc)
