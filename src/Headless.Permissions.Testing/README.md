# Headless.Permissions.Testing

Test-only helpers for permissions: doubles that bypass all permission and authorization checks, and an assertion that every endpoint declares a permission.

## Why use this package

Integration tests often need to exercise endpoints without wiring up real grants. This package supplies always-allow replacements for `IPermissionManager` and `IAuthorizationService`, kept out of `Headless.Permissions` so the production surface never ships an authorization bypass. Its endpoint inventory assertion fails a test when an endpoint ships with no permission, no `[AllowAnonymous]`, and no `[ExemptFromPermissions]`.

## Install

```bash
dotnet add package Headless.Permissions.Testing
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Permissions guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/permissions.md#headlesspermissionstesting)
