# Repository Guidelines

## What this repository is

**headless-framework** is a modular, unopinionated .NET 11 framework for APIs and backend services shipping domain-grouped NuGet packages (API, Blobs, Caching, Messaging, ORM, and more) with no lock-in.

Two facts decide most judgment calls:

- **Framework, not an application.** Downstream consumers and future providers call abstractions, extension points, and helpers with no caller in this repository. Keep public members that have no local caller.
- **Greenfield.** Prefer the simpler, cleaner API even when it breaks consumers; a breaking change that improves correctness or performance beats a compatibility shim unless the request says otherwise. No deployed schema or data exists, so change schemas in place and reset or rewrite migrations instead of adding migrations, backfills, or compatibility shims.

A change is done when every affected surface is addressed, consumer-facing docs match the code, and `make verify-affected` is clean.

## Architecture

- **Package split and registration.** Multi-provider features split into `Headless.<Feature>.Abstractions`, a root `Headless.<Feature>` (`AddHeadless{Feature}` with `ConfigureOptions`), and `Headless.<Feature>.<Provider>` (`Use{Provider}` in `Setup.cs`), validating options with FluentValidation. Before adding or reshaping a package, registration, options class, or public API, read [docs/contributing/conventions.md](docs/contributing/conventions.md).
- **Avoid unnecessary indirection.** Do not add a provider package, setup builder, or `Use{Provider}` layer for a single-backend feature or a backend-coupled abstraction; register directly on `IServiceCollection` with `AddHeadless{Feature}`. Inside a package, add an interface, wrapper, or extension point only when a second implementation, test seam, or customization point earns it.
- **Explicit transactions.** `IUnitOfWorkFactory` is a singleton with no `Current` property; the `IUnitOfWork` handle is the unit's only identity, and the receiver decides whether to enlist. Before changing how Messaging, Jobs, or a storage provider joins a unit, read [docs/llms/unit-of-work.md](docs/llms/unit-of-work.md).
- **Relational schema.** Relational storage creates tables through one `SchemaRunner` backed by `headless_schema_history`; never edit a released step. Before adding or changing storage DDL or `SchemaContribution`, read [Relational schema contributions](docs/contributing/conventions.md#relational-schema-contributions).
- **Minimal startup.** Creating tables, broker topology, or seed data is a deploy step (`resources provision`, `seed`, or `deploy`; see [docs/llms/utilities.md](docs/llms/utilities.md#resource-provisioning)). At startup, the host only verifies each resource with one cheap read via `IResourceProvisioner.StartupCheck`, discovery happens at build time via source generators, and cache warm-up runs in the background behind readiness. A hosted service, initializer, or `IHeadlessStartupValidator` must never create or write external state or repeat a round trip per feature, queue, or consumer.

## Conventions

### Reuse and existing patterns

- **Follow the existing pattern.** Consistency across packages beats a local improvement. Match the closest sibling provider, root package, or test project in layout, naming, registration, options, and tests. Do not invent a new convention in one place; ask if none covers the case. When you find a better convention, keep the current change consistent and propose the repo-wide refactor separately (convention, reason, affected projects).
- **Write each capability once.** Search all of `src/` before writing new code. Check `Headless.Extensions` first by grepping [docs/llms/extensions.md](docs/llms/extensions.md) by capability (not package name) and reading only the matching section and its Design constraints. If a general-purpose helper is missing, add it to `Headless.Extensions` (or the matching foundational package) and update `docs/llms/extensions.md`. Move shared feature logic down to the lowest package both callers already reference.
- **Public API and layout.** Public namespaces and source folders group by scenario, never by kind of type or bucket (`make check-layering` rejects kind/bucket segments and folders nested more than two levels). Attributes and static fields hold fixed facts; methods (`Define`, `Tune`) hold decisions. Read [docs/contributing/conventions.md](docs/contributing/conventions.md) for namespace, `Headless`-prefix, and folder rules.

### Code rules

- **File header.** Start every `.cs` file with `// Copyright (c) Mahmoud Shaheen. All rights reserved.`
- **Analyzer suppressions.** Put the reason inline on the pragma (`#pragma warning disable CA2000 // <why>`), never in a comment block above, and extend an existing pragma instead of adding a second one. Suppress only a false positive or a case where the fix makes the code worse, stating which in the pragma (including non-blocking synchronous calls flagged by CA1849). Do not change rule severities in `.editorconfig` as part of a feature or fix.
- **JSON extension data.** Declare `[JsonExtensionData]` properties as `{ get; set; }`, never `init`, and add `[JsonSerializable(typeof(object))]` and `[JsonSerializable(typeof(JsonElement))]` to every source-generated `JsonSerializerContext` whose models carry one; otherwise deserialization throws only at runtime.
- **Record equality.** Never cache a computed member of a `record` in a `field` backing store; it joins generated `Equals`/`GetHashCode` and breaks value equality. Compute it on each read.
- **Timestamp names.** Name public or persisted instants with an `At` suffix (`CreatedAt`, `PublishedAt`) as `DateTimeOffset`, and use `On` only for `DateOnly` (`EffectiveOn`). Never use `DateCreated`-style prefixes.
- **Persisted enum values.** Keep explicit backing values on persisted or serialized enums (such as `NullValueHandling`); never reorder or renumber them.
- **Clocks.** Use the registered `TimeProvider` for app-recorded times and test-driven schedules. Use real time for retry back-off, reconnects, and I/O timeouts: leave Polly on its default clock (setting `ResiliencePipelineBuilderBase.TimeProvider` fails RS0030; suppress with a reason only when a pipeline must follow the app clock), and pass no app clock to `ReconnectBackoff`. [docs/llms/index.md](docs/llms/index.md) lists the standing exceptions.
- **Error codes.** `ProblemDetails` error codes use `g:lower_snake_case`. Add each code under its kind (`errors.<kind>.<name>`) in `*.en.res.json` and without the kind in `*.ar.res.json` (and `*.ar-EG.res.json` when wording differs). `Headless.Resources.Generator` emits `<Module>Errors` and `Codes` automatically via `src/Directory.Build.targets`; never hand-write `*MessageDescriber` or `*ErrorCodes`. Put typed parameter wrappers in a `partial class` beside the catalog (see `IdentityErrors`), and keep codes in their owning package (`CommonErrorCodes`).
- **Deliberate non-goals.** Do not add key-length enforcement to `ICache` implementations or payload-size enforcement to `CacheInvalidationMessage` and similar DTOs; consuming apps own those limits.

## Hit every surface

The most common defect here is a change that works on the tested path and misses siblings. Before calling a change done, check every entry below and report which ones applied:

- **Providers.** Abstraction or provider-shaped changes need a decision per provider (even "not supported here"), recorded in `*.Tests.Harness` or docs.
- **Database engines.** Relational schema, query, or lock changes land in PostgreSQL and SQL Server (and any EF Core variant) through `SchemaContribution`.
- **Sibling modules.** Settings, Permissions, and Features share one shape; Jobs and Messaging share storage, retry, and dashboard machinery. Check every sibling and apply the change or state why it does not apply.
- **Minimal API only.** Endpoint features target Minimal APIs; no package adds features to MVC controllers. `Headless.Api` middleware and metadata still run behind a plain ASP.NET Core controller, so test a change to them through both a controller action and a Minimal API endpoint.
- **Registration.** Update `AddHeadless{Feature}`, every provider's `Use{Provider}` overload trio, and the options validator together.
- **Generators and analyzers.** `Headless.Modules.Generator`, `Headless.Primitives.Generator`, and `*.Analyzers` target `netstandard2.0` and match APIs by name, so renaming an attribute or type breaks them without a compile error.
- **Dashboards.** New Jobs or Messaging states or operations need dashboard views and endpoints, or a stated reason they do not.
- **Reverse states.** Every way in needs a way out and visibility: pause/resume, quarantine/release, provision/startup check.
- **Docs and locales.** Update the files routed by [Keep `docs/llms` current](#keep-docsllms-current). Mirror user-facing `*.en.res.json` additions in `.ar.res.json` (and `.ar-EG.res.json` when Egyptian Arabic differs).
- **Demo and sandboxes.** Update the `demo/` host or `sandboxes/` entry that exercises the changed public API or scenario.

## Tests

| Suffix | Contents |
| --- | --- |
| `*.Tests.Unit` | Isolated and mocked; no external dependencies. |
| `*.Tests.Integration` | Real dependencies through Testcontainers. |
| `*.Tests.Harness` | Shared fixtures, builders, and cross-provider conformance suites. |
| `*.Tests.Chaos` | Multi-host chaos and soak suites. Affected runs build them but never run them; their own `make` target and a scheduled workflow do. |

- Stack: xUnit v3 on Microsoft Testing Platform, AwesomeAssertions, NSubstitute, and Bogus.
- Derive test classes from `TestBase` (`Headless.Testing.Tests`), pass its `AbortToken` to async calls, and never reference `TestContext.Current.CancellationToken` directly. [docs/llms/testing.md](docs/llms/testing.md) covers `Headless.Testing` and Testcontainers fixtures.
- Before adding a second provider-integration project for a feature, extract a shared `*.Tests.Harness` project instead of duplicating fixtures.
- Before changing any Messaging package or test, read the tier map, guarantee, and quarantine rules in [tests/Headless.Messaging.Tests.Harness/README.md](tests/Headless.Messaging.Tests.Harness/README.md).

## Build and test

Use `make` targets instead of raw `dotnet` so configuration, results paths, and parallelism stay consistent (`make help` lists targets, `make doctor` checks prerequisites, `make check` runs CI gates over the affected scope, fresh clones/worktrees need `make bootstrap`).

Build and test only what your change affects. The solution has hundreds of projects, so run solution-wide targets (`build`, `rebuild`, `test`, `test-unit`, `test-integration`, `coverage`, `quality-analyzers`) only when asked or when changing shared build files (`Directory.Build.props`, `Directory.Packages.props`, `eng/`).

| When | Run |
| --- | --- |
| In the loop | `make test-class CLASS='*CultureHelperTests'`; build only: `make build-project PROJECT=<name>` |
| After a package or project-reference change | `make restore` (commit every changed `packages.lock.json`), then `make quality-references` |
| Before each commit | `make lint-affected` |
| To prove a bug fix | `make prove TEST='*YourTests'` (fails on base, passes here) |
| When all work is done | `make verify-affected`; after a narrow fix run `make test-failed`, then one full `make verify-affected` |
| Before you push | `make test-class` for integration classes you changed or expect to break |

- **PR checks run the integration suites.** Do not run `make test-affected-integration` locally by default. A PR is ready only when `CI status`, `Integration status`, and `Messaging integration status` pass on its head commit.
- **A green test run is not a clean build.** Test runs skip test-project analyzers. Fix every finding of `make verify-affected` (info level included), or suppress invalid ones inline per [Code rules](#code-rules).
- **Never retry a flaky test into green.** Find the race, or open an issue and quarantine the test against it.
- **Test discipline.** Add no real wait, wall-clock read, per-test timeout or retry, or unexplained skip; `make test-discipline` fails on any new violation and names the fix.
- **Coverage floors.** Changed lines target 80% line and 70% branch coverage (60% unit line coverage for packages without an integration project); mutation target is 70% (reported, never gated). A miss warns: meet it or explain it in the PR as glue code, integration-only behavior, an unreachable branch, or cost above risk ("Not done yet" is not valid).

Before acting on any task below, read its reference. Quoted section names live in [docs/contributing/build-and-test.md](docs/contributing/build-and-test.md):

| Before you | Read |
| --- | --- |
| Add a package, registration, options class, `SchemaContribution`, or public API | [Conventions](docs/contributing/conventions.md) |
| Question what `make affected` selected, or make a test read/scan repo files | "The affected scope", "Files a test reads" |
| Act on `make prove`, chase a flake, or run/read integration suites | "Prove a bug fix", "Fix a flaky test", "Integration suites" |
| Read or cite a proof summary, resolve analyzer findings, or run `quality-fix` | "The proof", "Proof reuse", "Analyzer findings" |
| Take a test-discipline opt-out, explain coverage, or fix lock files | "Test discipline", "Coverage floors", "Restore and lock files" |
| Add a `.csproj` project | "New projects" |
| Answer an escaped consumer mistake | [The order](docs/authoring/AUTHORING.md#when-a-mistake-escapes) |
| Change a dashboard front end or drive dashboards in a browser | [src/Headless.Dashboard/wwwroot/AGENTS.md](src/Headless.Dashboard/wwwroot/AGENTS.md), "Dashboards", [sandboxes/README.md](sandboxes/README.md) |
| Change a CI workflow, read CI results, or change packaging | [CI](docs/contributing/ci.md), [Releasing](docs/contributing/releasing.md) |
| Cut, publish, or recover a release | [The release skill](.agents/skills/release/SKILL.md) |
| Open or rewrite a pull request description | [Pull requests](docs/contributing/pull-requests.md) |

## Documentation

Each fact lives on one surface; others link to it. Before writing or restructuring a guide, topic file, package README, or `README.ar.md`, read [docs/authoring/AUTHORING.md](docs/authoring/AUTHORING.md). Two rules apply to every `docs/llms` edit: write for an agent in a consumer app (installed packages, no repo source), and never rename a `## Headless.<Package>` heading (package READMEs link to it).

Keep this file under 25,600 bytes (Codex loads at most 32 KB across the root and nested `AGENTS.md` chain). `make check-docs` fails past that limit or on any broken link, anchor, or task-table section name. Put task-only contributor detail in `docs/contributing/` and link it from the table above.

### Keep `docs/llms` current

A `src/Headless.*` change that alters public API, adds/renames/removes a package, changes consumer-visible behavior (defaults, ordering, retry, cancellation, threading), or adds/removes an option is not done until its owning guide reflects it. Internal refactors and perf-only, test-only, or formatting changes need no docs update.

| Change | Also update |
| --- | --- |
| Package added or removed | Package README, owning guide (frontmatter and `## Headless.*` section), catalog row and package count in `README.md` and `README.ar.md`, `eng/expected-packages.txt`, index when routing changes |
| Package purpose or name | Package README, owning guide, catalog in `README.md` and `README.ar.md`, index when routing changes |
| Setup entry point or provider member | Owning guide, setup table in `README.md` and `README.ar.md` when the family is listed there |
| Registration, API, option, default, failure, ordering, or runtime effect | Owning guide |
| Framework-wide invariant | The index and each affected guide |

- **The installed source wins.** When a guide disagrees with code, fix the owning guide only; never patch a package README copy.
- Before committing any docs change, run the [commit checks](docs/authoring/AUTHORING.md#before-you-commit-a-docs-change).

## Pull requests

- **Public repository.** Never name a private repository, a client or consumer app, or a local path (such as an agent scratch folder) in a title, description, commit message, or comment. Write "a consumer app" and state the call, input, and wrong result.
- **Title sets release labels.** Use a Conventional Commit type and mark every breaking change with `!` before the colon; without `!`, the release drafts as a patch.
- **One PR per logical change against `main`.** Land large mechanical changes (package deletions, renames, lockfiles, generated code) in their own PR first. Stack PRs only when asked.
- **Summarize proof in one sentence** (never paste a gate table, output, or path). Before opening or updating a PR description, read [docs/contributing/pull-requests.md](docs/contributing/pull-requests.md).
