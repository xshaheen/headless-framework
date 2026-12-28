# Headless.Generator.Resources

JSON-first Roslyn incremental source generator and analyzer for strongly-typed localized error, message, and text catalogs.

## Why use this package

Replaces hand-maintained `.resx` files, `*ErrorCodes` + `*ErrorDescriber` pairs, `ResourceManager`, and satellite assemblies with one pair of locale `.res.json` files per slice. Each error entry becomes a method that returns the `Error` kind its group names, such as `NotFoundError`, so a caller returns it, throws it, or validates with it. Generates one shared instance per culture for parameterless errors and messages, generic `string.Create` formatting without boxing, regional culture fallback, CLDR plural selection, zero-reflection wire-contract registration, and compile-time parity and raw-literal diagnostics (`HRESX*`).

## Install

```bash
dotnet add package Headless.Generator.Resources
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Utilities guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/utilities.md#headlessgeneratorresources)
