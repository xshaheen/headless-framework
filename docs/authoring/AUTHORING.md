# Documentation Authoring

[AGENTS.md](../../AGENTS.md#documentation) says which change updates which file. This file holds what each surface owns, how to write a guide, the checks before commit, the root README mirror, the compiled-examples harness, and the templates.

## Surfaces

Each fact lives on one surface; the others link to it.

| Surface | Reader | Owns |
| --- | --- | --- |
| `docs/llms/index.md` | A coding agent in a consumer app | Routing for the whole Headless family, and framework-wide invariants |
| `docs/llms/card.md` | The same agent, building its first feature | One feature across the usual parts, with code copied from the demo, and the rules every feature needs |
| `docs/llms/<domain>.md` and `docs/llms/<domain>/<topic>.md` | The same agent, using one domain | Package choice, setup, behavior, constraints, operations: the canonical consumer contract |
| `docs/llms/diagnostics.md` | The same agent, holding a build error | Every Headless build diagnostic: meaning, wrong code, right code, suppression |
| `compound-packs/headless-apps/` | An agent planning or reviewing a consumer app's change | Short rules for calls that compile and are still wrong, each linked to the guide that owns the behavior |
| `src/Headless.<Package>/README.md` | A NuGet visitor | Why the package exists, how to install it, links to the root README and the domain guide |
| `README.md`, `README.ar.md` | Evaluators | Why Headless, first setup, the package catalog |

## Write `docs/llms` for an agent in a consumer app

`docs/llms` ships whole in the `Headless.Docs` package, so it is read offline beside an application. Link another file in it by relative path, and anything outside it by absolute URL.

The reader has the guide, the installed packages, and its own application's code. It has none of this repository's source, tests, scripts, or history, and it never changes the framework. So every sentence answers one of its questions:

- **Choose:** which package, provider, or API fits the task, and what each choice costs.
- **Wire:** what to install, register, configure, and deploy, in order.
- **Call:** how application code uses the API, with the tempting wrong call named beside the right one.
- **Observe:** what the application sees at run time: defaults, ordering, retries, exceptions, status codes, health checks, metrics, and deploy verbs.
- **Verify:** how the agent proves the wiring works.
- **Test:** how the application's own tests exercise the feature.

A sentence that answers none of them goes, or moves to [AGENTS.md](../../AGENTS.md) or its linked references. That covers rules for code under `src/`, analyzer policy, test-harness internals, internal type names, PR and issue numbers, and the history of a change.

- **Name the behavior, not the mechanism.** Keep one clause of why only when it changes a decision: "use `UseRedis`, because `UseInMemory` counts per process and N replicas admit N times the limit". Cut which internal tier a call takes or why the framework was built that way.
- **Document the provider contract for the families a consumer may implement:** messaging transports and storage, jobs persistence, cache and distributed-lock storage, blob storage, SQL and schema dialects, the Coordination dead-owner reclaimer, and `IProblemDetailsCreator`. Give the interface, the rules each member keeps, and the public helpers it may call. A contract that still needs an internal type is a framework defect: report it in an issue, and leave the internal type out of the guide.
- **End every setup recipe with a `**Verify:**` line** naming the observable proof: `check` or `describe` output, a readiness health check, a `resources provision` result, a log line, or a test assertion. A recipe without one says so: "**Verify:** no startup signal; the first call fails with `X` when the store is unreachable."
- **Write each section in one Diátaxis mode**: recipes are how-to, option tables and behavior lists are reference, a short concept is explanation. Address the agent as "you", condition first, one instruction per sentence, the public symbol name instead of a paraphrase, periods over semicolons and em dashes.
- **Prune for its context.** Cut what a capable model does by default and what it reads cheaply in the installed package: full member lists, dependency lists, XML doc text.
- **Keep examples free of secrets and payloads.** Metrics and dashboard examples use bounded dimensions and state the authorization boundary. Name a provider SDK type an option passes through; never invent a lossy wrapper to hide it. Never call direct transport or external side effects exactly once.

## Shape and split a guide

- **Frontmatter.** A guide starts with `domain:` and `packages:`. `packages` lists only the packages with a `## Headless.*` section in that file, and every first-party package has exactly one such section across all guides.
- **Order by the agent's decision path:** `# <Domain>` and a one-line summary, `## Orientation`, `## Agent Rules` (one exact rule per bullet, naming the right API and the tempting wrong one), concepts and decision tables, then one `## Headless.<Package>` section per package with setup, its Verify step, configuration, and runtime behavior.
- **Keep anchors stable.** Never rename a `## Headless.<Package>` heading, because package READMEs link to it. When you rename or move another heading, update every link to it in `docs/llms/`, `src/*/README.md`, `README.md`, and `README.ar.md`.
- **Split a guide past about 140 KB** into an entry file and topic files under `docs/llms/<domain>/`, each named by the task it serves. The entry keeps Orientation, Agent Rules, decision tables, the default setup with its Verify step, and a `## Topics` table whose **Read when** column names the task that triggers each file. A rule every task in the domain needs stays in the entry. Link into a topic from outside the domain by path and anchor; the index links to the entry only.
- **Keep the index a router.** One row per domain guide, routed by task, framework-wide invariants only. Domain rules stay in their guide, however important.
- **Keep one agent guide for the family.** The index also routes to the build SDK, web, and template docs, each owned by its own repository: link to them and never copy their rules here. The block that applications paste has three byte-identical copies, in `README.md`, `README.ar.md`, and `site/index.html`; change them together. An application keeps the block it pasted, so a moved `docs/llms/index.md` breaks it silently.

## The feature card

[`docs/llms/card.md`](../llms/card.md) is what an agent reads first and whole, so it holds only the common path. `make check-docs` checks two things:

- **Every code block is a copy.** A block after `<!-- snippet: <path>#<region> -->` equals that `#region` of the file, without its indentation. Change the demo (`demo/Headless.Feature.Demo*`, `tests/Headless.Feature.Demo.Tests.Integration`), then copy the region into the card. A block that differs fails and names both places. A block after `<!-- packages: <project file> -->` lists what that project references, one name on each line.
- **It stays under 45,000 bytes.** That is 15,000 tokens at 3 bytes for each token, a bound that English and C# stay under with any current tokenizer. To add a rule, cut another, or put it in the guide of its domain.

## When a mistake escapes

When an application makes a mistake that no check caught, answer it in this order:

1. **Add a check.** Write a diagnostic, or a start error when the build cannot see the mistake, whose message names the fix. Add a test that reads the message, and a section in the diagnostics guide. When the message comes from the start or the first use, add a row under [Wiring mistakes](../llms/diagnostics.md#wiring-mistakes) instead of the section.
2. **Write prose only when no check can catch it.** Give it a row under Wiring mistakes that says why nothing catches it, and put a rule in the card or the guide only when most features meet it.

A check that reports correct code is worse than none, because the reader learns to suppress it. Count its wrong reports over the demos, sandboxes, and tools of this repository before you ship it.

## Diagnostic sections

A new analyzer or generator rule gets one section in [`docs/llms/diagnostics.md`](../llms/diagnostics.md), and its `helpLinkUri` is that section on GitHub: `https://github.com/xshaheen/headless-framework/blob/main/docs/llms/diagnostics.md#<id in lower case>`. Sections are ordered by ID and take this shape:

````markdown
## HF001

**Error.** <What the build found, and what it means for the application, in plain words.>

**Wrong**

```csharp
// The smallest code that reports this rule and no other.
```

**Right**

```csharp
// The same code, fixed, so that nothing is reported.
```

**Suppress:** never. <What a suppressed build loses.>
````

- The first bold word is the rule's default severity: `Error`, `Warning`, or `Info`.
- The last line starts `**Suppress:** never.` or `**Suppress:** fair when`, followed by the one case that justifies it.
- The snippets compile as written, after the usings in the guide's opening table. A `json` block is a resource catalog and starts with a `// <file name>` line. An `xml` block sets `AdditionalFiles` metadata with `Include`, because the build adds catalog files too late for `Update` to match, or, with a `PropertyGroup`, the build properties of the project. With two `csharp` blocks on one side, the first is a referenced project.
- Add a new ID range to the opening table, with its package and the usings its snippets assume.

`tests/Headless.Docs.Tests.Unit` fails on a rule with no section or another help link, and builds every snippet. A new analyzer project joins its project references and `DiagnosticRules`, and a new ID range joins `SnippetCompiler`.

## Before you commit a docs change

1. Search every removed or renamed public name across `docs/llms/`, package READMEs, and both root READMEs.
2. Run `make check-docs`. It fails on a link or anchor that does not resolve, in any Markdown file.
3. Confirm each frontmatter package has one matching `## Headless.*` section, and each `src/Headless.*/README.md` links to exactly one guide.
4. Compile changed C# samples. `tests/Headless.Docs.Examples.Tests.Unit` compiles every ```` ```csharp ```` block of the guides that [Compiled examples](#compiled-examples) lists: run `make test-project TEST_PROJECT=Headless.Docs.Examples.Tests.Unit`. Mark a block ```` ```csharp no-compile ```` only for pseudo-code, a deliberately wrong example, or one that needs another assembly; never to silence a wrong block. That section also covers how blocks compile and how to add a guide to the harness. Check samples in other guides against the current public API by hand.
5. Confirm `README.md` and `README.ar.md` still list the same setup rows, catalog sections, and package links in the same order.

When a docs rewrite conflicts with `main`, keep the branch's structure and port each change `main` made to the old text into the file that now owns that fact. A conflict resolved by taking either side whole drops a fact.

## Root READMEs

`README.ar.md` is the one deliberate mirror. It carries every section of `README.md` in the same order: the introduction, the setup table, "What is in the box", and every package catalog section with the same packages, order, and links. Write its prose in Egyptian Arabic, keep technical terms and public names in English, and separate setup-table members with `،`. Code blocks, identifiers, links, and package names stay byte-identical to `README.md`.

The catalog summary states the package count. Keep it equal to the catalog rows and to the IDs in [`eng/expected-packages.txt`](../../eng/expected-packages.txt).

## Compiled examples

`tests/Headless.Docs.Examples.Tests.Unit` compiles every ```` ```csharp ```` block of `docs/llms/messaging.md`, `docs/llms/jobs.md`, `docs/llms/dashboards.md`, `docs/llms/encryption.md`, `docs/llms/unit-of-work.md`, `docs/llms/mediator.md`, `docs/llms/caching.md`, `docs/llms/distributed-locks.md`, and `docs/llms/api/errors-and-localization.md`, and of every topic file under `docs/llms/messaging/`, `docs/llms/jobs/`, `docs/llms/dashboards/`, and `docs/llms/caching/`, as part of the unit suite, one test case per block, with the module source generator running. A failure names the guide and line, such as `docs/llms/jobs.md:556: CS1026: ) expected`.

- **Each block compiles alone.** Blocks never share declarations, so two blocks may declare the same type. Write using directives, assembly attributes, types, class members, and statements in the order a reader needs them; the harness moves statements and loose members into a method and class of their own.
- **Ambient names need no declaration.** A block may use the host objects and placeholder types its guide's prelude declares: `builder`, `services`, `app`, `configuration`, `provider`, `cancellationToken`/`ct`, plus per-guide names such as `setup` (inside `AddHeadlessMessaging`), `options` (inside `AddHeadlessJobs`), `scheduler`, `factory`, `sender`, and application types such as `OrderPlaced` or `AppDbContext`. The preludes live in the test project's `Preludes/` folder; add a name there rather than declaring setup the reader does not need. A block that declares a name itself uses its own.
- **Usings.** The prelude imports what an ASP.NET Core project imports implicitly and the namespaces of the guide's Headless packages. Write every other namespace in the block (`Microsoft.EntityFrameworkCore`, `Polly`, `OpenTelemetry.Trace`, a broker client), because a reader copying the block needs it.
- **`AddModule<X.OrdersModule>()`.** A block names a module by a type name that ends in `Module`, qualified by its namespace. The first one sets the compilation's assembly name. When the block declares handlers, consumers, jobs, or endpoint groups, the harness declares that module and the generator fills it from them, so the block needs no declaration of its own. Every other module the block names, and the first one when the block declares none of those, comes from a project it does not show and compiles against a stub.
- **Opting out.** ```` ```csharp no-compile ```` is the only recognized marker, and the test reports each marked block as skipped. [Before you commit a docs change](#before-you-commit-a-docs-change) says when a block may use it.

To compile another guide, add it to the test project's `None` items and to the guide table in `DocExamplesCompileTests`, with a prelude for its ambient names.

## Domain guide template

Copy this block into `docs/llms/<domain>.md`, then remove sections the domain does not need.

````markdown
---
domain: <Domain Name>
packages: <Package.Suffix.One, Package.Suffix.Two>
---

# <Domain Name>

> <One-line factual summary.>

## Orientation

<Name the default path, entry-point abstractions, composition-root packages, and provider choices.>

## Agent Rules

- <One exact rule per bullet.>
- <Name the preferred API and the tempting incorrect alternative.>
- <State failure, ordering, cancellation, tenancy, or durability constraints that alter implementation.>

## Core Concepts

### <Concept>

<Define only vocabulary needed to choose or use the API correctly.>

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| `Headless.<Provider>` | <Condition> | <Anti-condition> | <Accepted cost> |

---

## Headless.<Package>

<One sentence describing the package and its consumer.>

### Setup

```bash
dotnet add package Headless.<Package>
```

```csharp
// Minimal compiling registration and representative use.
```

**Verify:** <The observable proof the wiring works: `check` or `describe` output, a readiness health check, a `resources provision` result, or a test assertion.>

### Configuration

<Only options and defaults that affect consumer decisions.>

### Design and runtime behavior

<What the application observes: guarantees, side effects, exceptions, status codes, ordering, and operational constraints. A reason only when it changes a decision.>
````

A topic file of a split guide uses the same shape without Orientation and Agent Rules, and starts with `> Part of [<Domain>](../<domain>.md). <One-line summary.>`.

## Package READMEs

A package README is a landing page, not a second manual. Keep it under 35 lines unless a NuGet-specific warning must be visible before installation.

### Template

````markdown
# Headless.<Package>

<One sentence describing the package.>

## Why use this package

<The problem it removes and when this package is the right choice.>

## Install

```bash
dotnet add package Headless.<Package>
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [<Domain> guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/<domain>.md#headlesspackage)
````

Put setup, options, API lists, runtime effects, and provider limits in the domain guide. Use absolute GitHub links because nuget.org cannot reliably resolve repository-relative paths.
