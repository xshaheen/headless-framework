# Repository Guidelines

## What this repository is

**headless-framework** is a modular .NET 11 framework for APIs and backend services. It ships 150+ NuGet packages grouped by domain (API, Blobs, Caching, Messaging, ORM, and more). It is unopinionated and has no lock-in.

Two facts decide most judgment calls:

- **It is a framework, not an application.** Downstream consumers and future providers call abstractions, extension points, and helpers that nothing in this repository calls. Keep a public member that has no local caller.
- **It is greenfield.** Prefer the simpler, cleaner API, even when it breaks consumers. A breaking change that improves correctness or performance beats a compatibility shim, unless the request says otherwise. The same applies to the database: no deployed schema or data exists. Change a schema in place and reset or rewrite its migrations. Write no migration, backfill, or compatibility shim for a schema nobody runs.

## Architecture

Multi-provider features ship as one abstraction package plus one package per provider. `Headless.<Feature>.Abstractions` holds the interfaces, and `Headless.<Feature>.<Provider>` implements them. For example, `Headless.Caching.Redis` implements `Headless.Caching.Abstractions`.

Registration for multi-provider features follows the same split:

- **The root package** (`Headless.<Feature>`) owns `AddHeadless{Feature}(Action<Headless{Feature}SetupBuilder>)` and the provider gates. Its builder sets the feature's own options through `ConfigureOptions`: a parameterless overload that binds the feature's canonical section, plus the overload trio below.
- **Each provider package** adds `Use{Provider}` members to the builder, in a single static `Setup{Provider}` class in `Setup.cs` at the package root, with the same overload trio (`IConfiguration`, `Action<TOptions>`, `Action<TOptions, IServiceProvider>`).
- **Options** validate through FluentValidation via the `Headless.Hosting` `AddOptions<TOptions, TValidator>()` and `Configure<TOptions, TValidator>(...)` extensions, with the validator in the options file.

Before you add a registration entry point, a provider package, or an options class, match the closest existing package of the same shape.

**Avoid unnecessary indirection.** Do not split a feature into a separate provider package, a `Headless{Feature}SetupBuilder`, or a `Use{Provider}` layer when there is only one real implementation or the abstraction already depends on that backend's technology. Single-backend features live in `Headless.<Feature>` (keeping `Headless.<Feature>.Abstractions` only when callers benefit from a lighter contract package) and register directly on `IServiceCollection` with `AddHeadless{Feature}` using the same options overload trio (plus a parameterless overload when all options are optional). Apply the same bar inside a package: add an interface, wrapper, or extension point only when a second implementation, test seam, or consumer customization point earns it.

Transactions are explicit. `IUnitOfWorkFactory` is a singleton with no `Current` property. The `IUnitOfWork` handle is the unit's only identity, and the receiver always decides whether to enlist. Before you change how Messaging, Jobs, or a storage provider joins a unit, read the contract in [docs/llms/unit-of-work.md](docs/llms/unit-of-work.md).

Relational storage features create their tables through one `SchemaRunner`, which trusts `headless_schema_history`. A table dropped by hand, or by a test reset that keeps the database, is not recreated until its feature's history rows go too. Never edit a released step: add a new one. Before a release no database runs the step, so change it in place. Put every configurable object name in `SchemaContribution.FeatureId`. Before you add or change a storage feature's DDL, match an existing feature's `SchemaContribution`.

Startup does only what a host needs to serve requests correctly:

- **Creating tables, broker topology, or seed data is a deploy step** (`resources provision`, `seed`, or `deploy` for both). [docs/llms/utilities.md](docs/llms/utilities.md#resource-provisioning) describes the verbs.
- **The host only verifies a resource.** It fails the start or holds readiness, as the resource's `IResourceProvisioner.StartupCheck` says, and every startup check is one cheap read.
- **Discovery happens at build time** through the source generators, and cache warm-up runs in the background behind the readiness check.

A hosted service, initializer, or `IHeadlessStartupValidator` that creates or writes external state, or repeats a round trip per feature, queue, or consumer, breaks this rule.

## Hit every surface

The defect this repository ships most is a change that works on the provider or path you tested and is missing on the others. Before you call a change done, walk this list and say which entries applied:

- **Providers.** A feature is one abstraction and several providers: Messaging transports and storages, Blobs, Caching, DistributedLocks, Jobs, Sms, Emails, and the rest. A change to the abstraction or to provider-shaped behavior needs a decision per provider, even "not supported here", recorded in the feature's `*.Tests.Harness` conformance suite or its docs.
- **Database engines.** Relational storage ships for PostgreSQL and SQL Server, often with an EF Core variant beside it. A schema, query, or lock change lands in each, through its `SchemaContribution`.
- **Sibling modules.** Settings, Permissions, and Features share one shape: definitions, a value store on each database engine, a cache, and value or grant providers. Jobs and Messaging share storage, retry, and dashboard machinery. A fix in one sibling (a cache invalidation, a store query, a provider order, a definition check, a test helper) needs the same check in the others, and either the same fix or a stated reason it does not apply.
- **MVC and Minimal API.** `Headless.Api.Mvc` and `Headless.Api.MinimalApi` offer each request behavior twice: as an attribute or MVC filter, and as an endpoint convention or endpoint filter. A behavior added or fixed on one side needs its counterpart on the other, tested on both, or a stated reason it has none. Code in `Headless.Api` that both share (problem details, the exception handler, endpoint conventions) gets a test through an MVC action and through a Minimal API endpoint.
- **Registration.** `AddHeadless{Feature}`, every provider's `Use{Provider}` overload trio, and the options validator change together.
- **Generators and analyzers.** The Jobs and Messaging source generators, `Headless.Generator.Primitives`, `Headless.Analyzers`, and `Headless.UnitOfWork.Analyzers` target `netstandard2.0` and match the API by name, so a renamed attribute or type breaks discovery with no compile error.
- **Dashboards.** A new Jobs or Messaging state or operation needs its dashboard view and endpoint, or a stated reason it has none.
- **Reverse states.** A way in needs a way out and a way to see it: pause and resume, quarantine and release, provision and its startup check.
- **Docs and locales.** The owning `docs/llms/<domain>.md`, the package README, and the files [Keep `docs/llms` current](#keep-docsllms-current) routes the change to. A user-facing `*.en.res.json` string also goes in its `.ar.res.json` file (and `.ar-EG.res.json` when Egyptian Arabic wording differs from formal Arabic).
- **Demo and sandboxes.** The `demo/` hosts and `sandboxes/` compile against the public API; update the one that shows the changed scenario.

## Conventions

### Follow the existing pattern

Consistency across 150+ packages matters more than a local improvement. Before you add code, find the closest existing example and match it: a sibling provider, another feature's root package, or a test project of the same kind. Match its file layout, naming, registration shape, options class, and test structure.

- **Invent no new convention in a single place.** If no existing pattern covers the case, ask before you choose one.
- **If you find a better convention, propose it for the whole repository.** Keep the current change consistent with the existing pattern. Then describe the proposed refactor to the user, or in the PR description: the convention, the reason it is better, and the projects it would change.

### Write each capability once

Copied logic drifts apart. Before you write code, search all of `src/`, not only the package you are changing, for an implementation to reuse.

- **Check `Headless.Extensions` first for general-purpose code.** It most likely already ships the helper: string, collection, date, IO, and reflection helpers, result and error types, guards, domain primitives and value objects, pagination, constants, and validators.
- **Grep [docs/llms/extensions.md](docs/llms/extensions.md) by capability, not by package name**, then read only the section you hit. The types span several namespaces (`Headless.Primitives`, `Headless.Collections`, `Headless.Threading`, `Headless.IO`), and many are extension methods on BCL types in `System.*`.
- **Read the type's Design constraints before you use it.** They state the non-obvious behavior. For example, `Currency` `*` and `/` take a `decimal` scalar, the `KeyedAsyncLock` timeout overload returns `null` instead of throwing, and `ParallelForEachAsync` does not preserve order.
- **If a general-purpose helper does not exist, add it** to `Headless.Extensions` or the matching foundational package instead of a local copy, and update `docs/llms/extensions.md`.
- **Move shared feature logic down.** If two packages need the same code, put it in the lowest package that both already reference: the feature's Abstractions or root package, or `Headless.Extensions`.

### Public API and package layout

- **Namespaces.** The project's `<RootNamespace>` is the anchor. Sibling packages may share one family root if type names stay unique across them. Put types in the owning namespace and the registration API in the family root. Put helpers for a foreign type in that type's namespace, inside a `Headless`-prefixed holder class. Before you place a type, an extension holder, or a new package's namespace, match the closest existing package.
- **Public API design.** Public and protected API follows the .NET Framework Design Guidelines (member naming and standard suffixes are enforced by the SDK's `.editorconfig` and analyzers). Put a new public type in its family root namespace. Add a sub-namespace only for a distinct audience or opt-in area, such as a provider, `Internal`, extension points for implementers, `Testing`, or `Dashboard`. Never add one for a kind of type (`Models`, `Enums`, `Interfaces`, `Exceptions`, `Helpers`, `Extensions`, `Constants`) or a bucket (`Abstractions`, `Core`, `Common`, `Contracts`), because each one costs consumers another `using` and says nothing about the scenario. `make check-layering` checks every segment after `Headless`. Never add an `Enum` or `Flags` suffix. Mark preview API `[Experimental("<ID>")]` and deprecated API `[Obsolete]` with a `DiagnosticId`. Two deviations are deliberate: registration lives in the family root instead of `Microsoft.Extensions.DependencyInjection`, and helpers for a foreign type live in that type's namespace.
- **Attributes and static fields hold fixed facts; methods hold decisions.** Keep in an attribute or static field only what never varies by environment, such as a name. What depends on configuration or a service goes in a method (`Define`, `Tune`), where a consumer can use an `if`. An attribute default stays overridable, as in `[Job]`.
- **The `Headless` prefix on extension methods.** Prefix only an extension that wires a Headless-owned concept (`AddHeadless{Feature}`, `UseHeadless`, `UseHeadlessTenancy`), so the name says the framework owns the behavior. Leave a generic HTTP or hosting utility unprefixed and descriptive (`UseRedirectToCanonicalUrl`, `MapHostRedirects`). The exception is a generic name that a widely used package already declares in a namespace consumers import, such as `Microsoft.AspNetCore.Builder`. Keep the prefix there and say why in the XML docs, because the duplicate signature makes every call ambiguous (CS0121) in an app that references both.
- **Folders.** Folders do not shape namespaces, so they exist only to help a reader find code. Keep a package's front door at its root: `Setup.cs`, the setup builder, options and their validators, and the main public contracts. A package under about 20 source files stays flat. A larger one groups the rest by feature or area (`Scheduling/`, `Outbox/`, `Storage/`), never by kind of type, so no `Models`, `Contracts`, `Extensions`, `Exceptions`, `Helpers`, `Constants`, `Abstractions`, `Entities`, `Enums`, `Interfaces`, `Base`, `Utilities`, `Common`, `Core`, or `Misc` folder. `Internal/` holds internal-only types, and `Resources/` holds `*.res.json` resource catalogs (or `DiagnosticMessages.resx` in Roslyn analyzer projects). `src/Directory.Build.targets` compiles the catalogs with `Headless.Generator.Resources`, so the project file needs no reference to it. Nest at most two levels below the package root. `make check-layering` rejects a kind-named or deeper folder.

### Code rules

- **File header.** Start every `.cs` file with `// Copyright (c) Mahmoud Shaheen. All rights reserved.`
- **Analyzer suppressions.** Write the reason inline on the pragma: `#pragma warning disable CA2000 // <why>`. Never put it in a comment block above. Extend an existing pragma instead of adding a second one. Suppress only a false positive, or a case where the fix makes the code worse, and say which one in the pragma. Blocking calls in async code report through CA1849, which has no exclusion list, so a non-blocking synchronous call it flags takes a pragma too. A rule's severity in `.editorconfig` is a repository decision, not part of a code change.
- **JSON extension data.** Declare a `[JsonExtensionData]` property as `{ get; set; }`, never `init`. Every source-generated `JsonSerializerContext` whose models carry one must declare `[JsonSerializable(typeof(object))]` and `[JsonSerializable(typeof(JsonElement))]`. Either mistake throws only at runtime, on deserialization, while the build stays green.
- **Record equality.** Never cache a computed member of a `record` in a `field` backing store: the cache joins the generated `Equals` and `GetHashCode` and breaks value equality. `Error.Code` and `Metadata` compute on each read for this reason.
- **Timestamp names.** Name a public or persisted instant with an `At` suffix (`CreatedAt`, `PublishedAt`) as a `DateTimeOffset`, and use an `On` suffix only for a `DateOnly` (`EffectiveOn`). Never use a `DateCreated`-style prefix.
- **Persisted enum values.** An enum with explicit backing values, such as `NullValueHandling`, keeps them: reordering or renumbering changes the meaning of stored and serialized values.
- **Clocks.** The registered `TimeProvider` is for times the app records and for schedules tests drive by advancing it. A retry back-off, reconnect, or I/O timeout waits real time: leave Polly on its default clock (setting `ResiliencePipelineBuilderBase.TimeProvider` fails RS0030), and use `ReconnectBackoff` for a reconnect loop, passing it no app clock. A pipeline that must follow the app clock suppresses RS0030 with the reason. [docs/llms/index.md](docs/llms/index.md) states the rule and its one standing exception.
- **Error codes.** `ProblemDetails` error codes use the `g:lower_snake_case` shape. Add one under its kind (`errors.conflict.<name>`) in the module's `*.en.res.json` catalog, and without the kind in its `*.ar.res.json` (and `*.ar-EG.res.json` when wording differs). The generator emits the `<Module>Errors` method and its `Codes` constant; never hand-write a `*MessageDescriber` or `*ErrorCodes` pair. A typed wrapper that adds params goes in a `partial class` beside the catalog (see `IdentityErrors`). A code stays with the package that owns it (`CommonErrorCodes`).
- **Deliberate non-goals.** `ICache` implementations do not enforce key length. `CacheInvalidationMessage` and similar DTOs do not enforce payload size. Consuming applications own those limits, at their own boundaries and in their broker configuration. Add no enforcement here.

## Tests

| Suffix | Contents |
| --- | --- |
| `*.Tests.Unit` | Isolated and mocked. No external dependencies. |
| `*.Tests.Integration` | Real dependencies through Testcontainers. |
| `*.Tests.Harness` | Shared fixtures, builders, and cross-provider conformance suites. |
| `*.Tests.Chaos` | Multi-host chaos and soak suites. Affected runs build them but never run them; their own `make` target and a scheduled workflow do. |

The stack is xUnit v3 on Microsoft Testing Platform, AwesomeAssertions (a FluentAssertions fork), NSubstitute, and Bogus.

Derive test classes from `TestBase` (`Headless.Testing.Tests`). Pass its `protected static CancellationToken AbortToken` to async calls, and never reference `TestContext.Current.CancellationToken` directly. [docs/llms/testing.md](docs/llms/testing.md) documents the rest of the `Headless.Testing` API, including the Testcontainers fixtures.

To add a second provider-integration project for one feature, extract a shared `*.Tests.Harness` project first instead of copying the fixture; match an existing harness project.

Messaging has a tiered suite, from an in-process simulator to real brokers and chaos runs. Before you change a messaging package or its tests, read the tier map and the guarantee and quarantine rules in [tests/Headless.Messaging.Tests.Harness/README.md](tests/Headless.Messaging.Tests.Harness/README.md).

## Build and test

Use the `make` targets instead of raw `dotnet`: they pin configuration, results directories, and parallelism. `make help` lists them, `make doctor` checks the prerequisites, and `make check` runs the CI gates over the affected scope. A fresh clone or worktree needs `make bootstrap`.

Build and test only what your change affects. The solution has ~430 projects, so run a solution-wide target (`build`, `rebuild`, `test`, `test-unit`, `test-integration`, `coverage`, `quality-analyzers`) only when the user asks, or when the change touches shared build files such as `Directory.Build.props`, `Directory.Packages.props`, or `eng/`.

| When | Run |
| --- | --- |
| In the loop | `make test-class CLASS='*CultureHelperTests'`; to build only, `make build-project PROJECT=<name>` |
| After a package or project-reference change | `make restore`, and commit every `packages.lock.json` it changes; then `make quality-references` |
| Before each commit | `make lint-affected` |
| To prove a bug fix | `make prove TEST='*YourTests'`: the test fails on the base and passes here |
| When all work is done | `make verify-affected`, then `make test-failed` after a narrow fix, and one full run at the end |
| Before you push | `make test-class` for the integration classes you changed or expect to break |

- **The pull request runs the integration suites.** Do not run `make test-affected-integration` locally by default. A pull request is ready only when `CI status`, `Integration status`, and `Messaging integration status` pass on its head commit.
- **A green test run is not a clean build.** Test runs skip the analyzers of the test project. Fix every finding of `make verify-affected`, info level included, and suppress an invalid one as [Code rules](#code-rules) describes.
- **Never retry a flaky test into green.** Find the race, or open an issue and quarantine the test against it.
- **Test code adds no real wait, wall-clock read, per-test timeout or retry, or unexplained skip.** `make test-discipline` fails on a new one and names the fix.
- **Meet the coverage floors or explain the miss.** Changed lines need 80% line and 70% branch coverage, and a package without an integration project needs 60% line coverage from unit tests. A miss is a warning. Explain each one in the PR description as glue code, integration-only behavior, an unreachable branch, or cost above risk. "Not done yet" is not a reason. The mutation target is 70%, reported and never gated.

Read the section that matches the task before you act. A section named without a link is in [docs/contributing/build-and-test.md](docs/contributing/build-and-test.md):

| Before you | Read |
| --- | --- |
| Question what `make affected` selected | "The affected scope" |
| Make a test read or scan repository files | "Files a test reads" |
| Act on a `make prove` exit code | "Prove a bug fix" |
| Chase or quarantine a flaky test | "Fix a flaky test" |
| Run the integration target, or read its coverage job | "Integration suites" |
| Read a proof summary, or cite a reused one | "The proof" and "Proof reuse" |
| Resolve an analyzer finding, or run `quality-fix` | "Analyzer findings" |
| Take a test-discipline opt-out, or change its baseline | "Test discipline" |
| Explain a coverage miss | "Coverage floors" |
| Fix a restore or lock-file failure | "Restore and lock files" |
| Add a project | "New projects" |
| Change a dashboard front end | [src/Headless.Dashboard/wwwroot/AGENTS.md](src/Headless.Dashboard/wwwroot/AGENTS.md), then "Dashboards" |
| Drive the dashboards in a browser | [sandboxes/README.md](sandboxes/README.md) |
| Change a workflow, or read a CI result | [CI](docs/contributing/ci.md) |
| Change packaging, or prepare or recover a release | [Releasing](docs/contributing/releasing.md) |

## Documentation

Each fact lives on one surface; the others link to it. Before you write or restructure a guide, a topic file, or a package README, or edit `README.ar.md`, read [docs/authoring/AUTHORING.md](docs/authoring/AUTHORING.md). Two rules apply to every `docs/llms` edit: write for an agent in a consumer app, which has the installed packages but none of this repository's source, and never rename a `## Headless.<Package>` heading, because package READMEs link to it.

Keep this file under 25 KB (25,600 bytes): Codex loads at most 32 KB of the root and nested `AGENTS.md` files together and drops the rest. `make check-docs` fails past that size, and on any broken link or anchor. Put detail that only some tasks need in `docs/contributing/`, and link it from the table of the task that needs it.

### Keep `docs/llms` current

Consumers and their agents read `docs/llms/`, so a package change is not done until the owning guide describes it. Update the docs in the same change when a change under `src/Headless.*` changes the public API, adds, renames, or removes a package, changes consumer-visible behavior (defaults, ordering, retry, cancellation, threading), or adds or removes an option. Internal refactors and perf-only, test-only, or formatting changes need no docs update.

| Change | Also update |
| --- | --- |
| Package added or removed | Package README, owning guide (frontmatter and `## Headless.*` section), catalog row and package count in `README.md` and `README.ar.md`, `eng/expected-packages.txt`, the index when routing changes |
| Package purpose or name | Package README, owning guide, catalog in `README.md` and `README.ar.md`, the index when routing changes |
| Setup entry point or provider member | Owning guide, the setup table in `README.md` and `README.ar.md` when the family is listed there |
| Registration, API, option, default, failure, ordering, or runtime effect | Owning guide |
| Framework-wide invariant | The index and each affected guide |

- **The installed source wins.** When a guide disagrees with the code, fix the guide in the owning file only; never patch the copy in a package README.

Before you commit a docs change, run the [commit checks](docs/authoring/AUTHORING.md#before-you-commit-a-docs-change).

## Pull requests

- **Write the description for the reviewer, in the shape the change needs.** There is no template. Open with one or two sentences on what is different now and what was wrong before. A small change can be that summary and one line of proof.
- **Then add only what the diff cannot show:**
  - the problem as whoever hit it saw it, what now behaves differently, and why it works;
  - a contract change as its consumer sees it, with who it breaks (a public-API change as one `diff` block per owning type);
  - what a revert cannot undo;
  - the questions you want answered, each linked to its hunk.
- **Show what works on the head commit, by behavior, and what was not verified.** For a fix, name the test that fails without it. Summarize a gate or test report in a sentence, never its table, output, or path. Name a command only when it is a focused test a reviewer can rerun, never a gate or wrapper.
- **Keep it short and scannable.** Keep prose outside tables and code under about 300 words (450 for a large PR). Name headings for their content, and put screenshots, or a short clip for motion or timing, beside the claim they prove.
- **One PR per logical change, against `main`.** When a large mechanical part (package deletions, renames, lockfiles, generated code) would bury the behavior change, open it as its own PR against `main` and merge it first, so the behavior change reads on its own. Stack PRs only when the maintainer asks.
- **This repository is public.** A title, description, commit message, or comment never names a private repository, a client or consumer app, or a local path such as an agent's scratch folder. Write "a consumer app" and state the fact: the call, the input, and the wrong result.
- **The title sets the release labels.** Use a Conventional Commit type, and mark every breaking change with `!` before the colon: without it, the release drafts as a patch.
