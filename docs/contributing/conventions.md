# Architecture and API conventions

Read this before adding or reshaping a package, registration entry point, provider, options class, relational `SchemaContribution`, public API, or package folder layout. [AGENTS.md](../../AGENTS.md) holds the always-loaded invariants and C# code rules.

## Package split and registration

Multi-provider features ship as one abstraction package (`Headless.<Feature>.Abstractions`), one root package (`Headless.<Feature>`), and one package per provider (`Headless.<Feature>.<Provider>`). For example, `Headless.Caching.Redis` implements `Headless.Caching.Abstractions`.

- **Root package:** owns `AddHeadless{Feature}(Action<Headless{Feature}SetupBuilder>)` and the provider gates. Its builder configures the feature's options through `ConfigureOptions`: a parameterless overload that binds the feature's canonical section, plus the overload trio below.
- **Provider package:** adds `Use{Provider}` members to the builder in one static `Setup{Provider}` class in `Setup.cs` at the package root, with the overload trio (`IConfiguration`, `Action<TOptions>`, `Action<TOptions, IServiceProvider>`).
- **Options validation:** validate options through FluentValidation using the `Headless.Hosting` `AddOptions<TOptions, TValidator>()` and `Configure<TOptions, TValidator>(...)` extensions, with the validator in the options file.
- **Single-backend features:** avoid a separate provider package, `Headless{Feature}SetupBuilder`, or `Use{Provider}` layer when only one real implementation exists or the abstraction already depends on that backend's technology. Keep single-backend features in `Headless.<Feature>` (keeping `Headless.<Feature>.Abstractions` only when callers benefit from a lighter contract package) and register directly on `IServiceCollection` with `AddHeadless{Feature}` using the same overload trio (plus a parameterless overload when all options are optional).
- **Internal indirection:** inside a package, add an interface, wrapper, or extension point only when a second implementation, test seam, or consumer customization point earns it.

Before adding a registration entry point, provider package, or options class, match the closest existing package of the same shape.

## Relational schema contributions

Relational storage features create their tables through one `SchemaRunner`, which trusts `headless_schema_history`.

- A table dropped by hand, or by a test reset that keeps the database, is not recreated until its feature's rows in `headless_schema_history` are removed too.
- Never edit a released step: add a new one. Before a release, no database runs the step, so change it in place.
- Put every configurable object name in `SchemaContribution.FeatureId`.
- Before adding or changing a storage feature's DDL, match an existing feature's `SchemaContribution`.

## Public API and namespaces

Public and protected API follows the .NET Framework Design Guidelines (member naming and standard suffixes are enforced by the SDK's `.editorconfig` and analyzers).

- **Root namespace:** the project's `<RootNamespace>` is the anchor. Sibling packages may share one family root when type names stay unique across them. Put types in their owning namespace and the registration API in the family root.
- **Sub-namespaces:** place new public types in their family root namespace. Add a sub-namespace only for a distinct audience or opt-in area, such as a provider, `Internal`, extension points for implementers, `Testing`, or `Dashboard`.
- **No kind or bucket segments:** never add a public namespace segment named after a kind of type (`Base`, `Constants`, `Dtos`, `Entities`, `Enums`, `Exceptions`, `Extensions`, `Helpers`, `Interfaces`, `Models`, `Utilities`, `Utils`) or a bucket (`Abstractions`, `Common`, `Contracts`, `Core`, `Misc`), because each adds a consumer `using` without naming a scenario. `make check-layering` checks every segment after `Headless`.
- **Foreign-type helpers:** put extension helpers for a foreign type in that type's namespace inside a `Headless`-prefixed holder class.
- **Deliberate FDG deviations:** registration lives in the family root instead of `Microsoft.Extensions.DependencyInjection`, and helpers for a foreign type live in that type's namespace.
- **Naming and lifecycle:** never add an `Enum` or `Flags` suffix. Mark preview API `[Experimental("<ID>")]` and deprecated API `[Obsolete]` with a `DiagnosticId`.
- **Attributes vs. methods:** keep only fixed facts that never vary by environment (such as a name) in an attribute or static field. Put anything that depends on configuration or a service in a method (`Define`, `Tune`), where a consumer can branch with `if`. Keep attribute defaults overridable, as in `[Job]`.
- **`Headless` prefix on extension methods:** prefix only extensions that wire a Headless-owned concept (`AddHeadless{Feature}`, `UseHeadless`, `UseHeadlessTenancy`) so the name signals framework ownership. Leave generic HTTP or hosting utilities unprefixed and descriptive (`UseRedirectToCanonicalUrl`, `MapHostRedirects`). Keep the prefix only when a widely used package declares the same signature in an imported namespace (such as `Microsoft.AspNetCore.Builder`), and state the CS0121 ambiguity reason in XML docs.

Before placing a type, an extension holder, or a new package's namespace, match the closest existing package.

## Package folder layout

Folders do not shape namespaces; they exist only to help a reader navigate source files.

- Keep a package's front door at its root: `Setup.cs`, the setup builder, options and their validators, and the main public contracts.
- Keep packages with fewer than about 20 source files flat.
- Group larger packages by feature or area (`Scheduling/`, `Outbox/`, `Storage/`), never by kind of type or bucket.
- Put internal-only types in `Internal/`.
- Put `*.res.json` resource catalogs in `Resources/` (or `DiagnosticMessages.resx` in Roslyn analyzer projects). `src/Directory.Build.targets` compiles catalogs with `Headless.Resources.Generator` automatically, so the `.csproj` needs no explicit reference to it.
- Nest at most two levels below the package root. `make check-layering` rejects kind-named, bucket-named, or deeper folders.
