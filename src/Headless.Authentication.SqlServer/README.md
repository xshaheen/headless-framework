# Headless.Authentication.SqlServer

SQL Server storage provider for Headless authentication challenges and sessions.

## Why use this package

Persists purpose-bound challenges and single-row rotating session chains in SQL Server with atomic SQL attempt counting, CAS generation rotation, database-clock expiry, and `resources provision` schema management.

## Install

```bash
dotnet add package Headless.Authentication.SqlServer
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Authentication guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#headlessauthenticationsqlserver)
- [Where Headless fits with OAuth 2.0 and OIDC](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/authentication.md#where-headless-fits-with-oauth-20-and-oidc)
