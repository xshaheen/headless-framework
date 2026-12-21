# Headless.Authentication.PostgreSql

PostgreSQL storage provider for Headless authentication challenges and sessions.

## Why use this package

Persists purpose-bound challenges and single-row rotating session chains in PostgreSQL with atomic SQL attempt counting, CAS generation rotation, database-clock expiry, and `resources provision` schema management.

## Install

```bash
dotnet add package Headless.Authentication.PostgreSql
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Authentication guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#headlessauthenticationpostgresql)
- [Where Headless fits with OAuth 2.0 and OIDC](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#where-headless-fits-with-oauth-20-and-oidc)
