# Headless.Authentication

Core sign-in engine for Headless: hashed purpose-bound challenges, encrypted TOTP authenticators with monotonic step tracking and single-use recovery codes, OTP and magic-link verifiers, single-row rotating session chains with HMAC-derived counter refresh tokens, impersonation, JWT/JWKS issuance, flow policy, and shared relational SQL stores.

## Why use this package

Owns the hard authentication invariants while letting your application own HTTP endpoints and sign-in flows. Enable only challenges and verifiers on OpenIddict hosts, or enable the full session and JWT stack on self-issuing hosts.

## Install

```bash
dotnet add package Headless.Authentication
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Authentication guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#headlessauthentication)
- [Where Headless fits with OAuth 2.0 and OIDC](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#where-headless-fits-with-oauth-20-and-oidc)
