# Headless.SourceGenerators.Shared

Internal infrastructure shared by the Headless incremental source generators (`Headless.Modules.SourceGenerator` and `Headless.Generator.Primitives`). It is not a package and has no project file: each generator imports `Headless.SourceGenerators.Shared.props`, which

- sets the Roslyn-component and packaging properties every generator package needs, references the Roslyn packages, and packs the generator under `analyzers/dotnet/cs` with the `lib/netstandard2.0/_._` marker;
- compiles these files into the generator as `internal` types in the `Headless.SourceGenerators` namespace, plus the netstandard2.0 language polyfills in `Polyfills.cs`.

A generator's `.csproj` keeps only its target framework, package metadata, and anything specific to it, such as extra DLLs to pack or `CompilerVisibleProperty` items.

## Why source inclusion

The compiler does not resolve an analyzer's NuGet dependencies. A shared assembly would have to ship inside every generator package, and two generators carrying different builds of it could conflict when loaded into the same compilation. Compiling the source into each generator avoids both problems.

## What it provides

| Type | Purpose |
| --- | --- |
| `EquatableArray<T>` | Value-equal array for pipeline models; `ImmutableArray<T>` compares by reference and defeats caching. |
| `IncrementalPipelineExtensions.Join` | Pairs two values as a class, in place of `Combine`. |
| `LocationInfo` | Value-equal location that does not hold a `SyntaxTree`. |
| `DiagnosticInfo` | Value-equal diagnostic computed in a cached step and materialized only when reported. |
| `DiagnosticReporting.RegisterDiagnosticsOutput` | Reports `DiagnosticInfo` values against the live compilation's trees so `#pragma` suppression works. |
| `HandlerIdentity` | The shared `owner.name` identity rule for handler declarations: at most 200 UTF-16 code units, non-empty `.`-separated segments, no surrounding whitespace or control characters. |
| `NamespaceName` | Maps an assembly name to a valid C# namespace, one segment at a time: invalid characters become `_`, a leading digit gets a `_` prefix, and a keyword is escaped with `@`. Every generator that emits into an assembly-named namespace uses it. |
| `SourceCodeBuilder` | Fluent writer that emits final-layout source with automatic brace indentation and a fixed `\n` line terminator, so output is identical on every build machine. Generator-specific helpers belong in that generator as extension methods. |

## Pipeline rules for a generator built on this

- Discover declarations with `ForAttributeWithMetadataName`, never `CreateSyntaxProvider` over all attributed syntax.
- A declaration that carries no attribute, such as a type found by the interface it implements, uses `CreateSyntaxProvider`. Its predicate must reject every node it can by syntax first, so the semantic model is read only for real candidates. A name in the syntax misses a type that inherits the interface or names it through an alias, so a generator that must find those, as `Headless.Modules.SourceGenerator` does, keeps every type with a base list and runs one such scan for all the interfaces it looks for.
- Transforms return records of strings, primitives, `EquatableArray<T>`, `LocationInfo`, and `DiagnosticInfo` only. No `ISymbol`, `SyntaxNode`, `SemanticModel`, `Compilation`, or `Location` may cross a step boundary.
- Join two values with `Join` and collect with `CollectEquatable`, and make every value that crosses a step a class. The runtime compiles the pipeline's generic code again for each struct, about a hundred methods for every new pair of `Combine`, and that time goes into the first build of each project. `Headless.Modules.SourceGenerator` bans `Combine` and `Collect` in its `BannedSymbols.Pipeline.txt`, so the build names the replacement.
- Keep locations and diagnostics out of the model that feeds source output, so an edit that only moves code does not re-emit source.
- Name every step with `WithTrackingName` and cover it with a test that asserts the step is cached or unchanged after an unrelated edit.
- Give each generator its own diagnostic ID range, resx-backed messages, and a per-rule help link to that rule's section in [the diagnostics guide](../../docs/llms/diagnostics.md). Declare descriptors with a literal ID so the release-tracking analyzer can check `AnalyzerReleases.*.md`.
