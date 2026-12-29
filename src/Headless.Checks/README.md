# Headless.Checks

Guard clause library for argument validation and defensive programming, and the carrier of the generated application modules and the framework's build rules.

## Why use this package

Provides a fluent, expressive API for validating method arguments and ensuring preconditions, eliminating boilerplate validation code and standardizing error messages.

It also completes the module of a project at build time. Declare `public sealed partial class OrdersModule : IModule;` in the project, and `services.AddModule<OrdersModule>()` registers everything the project declares, such as its endpoint groups, with no assembly scan. The build of the host then warns when a referenced module is not added, when two projects own one job or request, or when a request has no handler. And the host does not start while a permission, setting, or feature key that a module declares has no definition. A host can also commit [`AppMap.txt`](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/core.md#app-map), a list of what its projects declare that the build keeps up to date.

The package carries the framework's build rules too. Every project that reaches this package, directly or through another package, gets them; for example, a send result that nothing reads is a build warning.

It depends on [`Headless.Docs`](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/utilities.md#headlessdocs), so the guides of the installed version, with every rule explained, are on disk.

## Install

```bash
dotnet add package Headless.Checks
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Core guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/core.md#headlesschecks)
