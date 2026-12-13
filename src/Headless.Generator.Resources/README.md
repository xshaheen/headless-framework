# Headless.Generator.Resources

JSON-first Roslyn incremental source generator and analyzer for strongly-typed localized error, message, and text catalogs.

## Why use this package

Replaces hand-maintained `.resx` files, `*ErrorCodes` + `*ErrorDescriber` pairs, `ResourceManager`, and satellite assemblies with one pair of locale `.res.json` files per slice. Generates zero-allocation pre-allocated singletons for parameterless `ErrorDescriptor` and `MessageDescriptor` entries, generic `string.Create` formatting without boxing, regional culture fallback, CLDR plural selection, zero-reflection wire-contract registration, and compile-time parity and raw-literal diagnostics (`HRESX*`).

## Install

```bash
dotnet add package Headless.Generator.Resources
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Utilities guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/utilities.md#headlessgeneratorresources)
