# Headless.EntityFramework.Testing

Tenant-isolation assertions and deterministic EF Core test interceptors for Headless contexts.

## Why use this package

Provides `TenantIsolationDbAssertions` (proving tenant query filters hide other tenants' rows and tenant write guards throw `CrossTenantWriteException`) together with provider-agnostic EF Core test interceptors (`DbCommandRecorderInterceptor`, `SaveChangesRaceInterceptor`, `DbCommandRaceInterceptor`, `SaveChangesFailureInterceptor`, and `DbCommandFailureInterceptor`) for SQL recording, query-count budgets, deterministic race-condition tests, and transient-fault injection. Kept out of `Headless.EntityFramework` so production packages ship no test helpers.

## Install

```bash
dotnet add package Headless.EntityFramework.Testing
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Testing guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/testing.md#headlessentityframeworktesting)
