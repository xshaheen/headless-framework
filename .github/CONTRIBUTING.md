# Contributing

Thanks for contributing to `headless-framework`.

This repository is a modular .NET 11 framework, not a single application. Changes can affect multiple NuGet packages, package READMEs, XML docs, and provider-specific tests. Keep PRs focused and explicit.

## Before You Start

- Small fixes can go straight to a pull request.
- For larger changes, open an issue first so package boundaries and API shape can be agreed before implementation.
- Search existing issues and the relevant `docs/llms/` domain guide before proposing new abstractions or providers. Package READMEs only route to those guides.
- Treat public APIs as NuGet contracts. Prefer clean breaking changes only when the issue or PR explains the trade-off.

## Local Setup

You need the .NET SDK that `global.json` pins, Python 3, and, for the dashboards, Node 22+ and pnpm. The integration tests also need Docker.

```bash
make bootstrap   # restore the tools and packages, wire the Git hooks
make doctor      # check the prerequisites; each problem names its fix
```

You do not need to build the whole solution (~430 projects). Every command below builds only what it uses. `make help` lists all of them.

## The Development Loop

1. **Run the tests of the class you are changing.** The command finds the test project itself:

   ```bash
   make test-class CLASS='*CultureHelperTests'
   make test-class CLASS='*CultureHelperTests' ATTACH=true   # wait for a debugger
   make test-class CLASS='*CultureHelperTests' REPEAT=20     # chase a flaky test
   ```

   When several projects match, it lists them; add `TEST_PROJECT=<name>`. Every `PROJECT` and `TEST_PROJECT` takes a project name or a `.csproj` path.

2. **After you change a package or project reference**, run `make restore` and commit the `packages.lock.json` files it changes. CI fails on a stale one.

3. **Before each commit**, run `make lint-affected`. It checks formatting, test rules, lock files, and analyzers on the changed projects, and runs no test. `make format-changed` fixes the formatting.

4. **Before the pull request**, run `make verify-affected`. It builds, analyzes, and unit-tests everything the change affects, and writes a summary. When a test fails, fix it and run `make test-failed`, which runs only the failed modules, then run the gate once more. The pull request runs the integration suites your change affects and reports their changed-line coverage, so you do not need to run them all first. To reproduce a failure, run `make test-class CLASS='*YourTests'`.

5. **For a bug fix**, run `make prove TEST='*YourTests'`. It shows that the tests fail on `main` and pass on your branch.

To try the dashboards in a browser, run `make up && make ready`, and `make down` when you finish. [sandboxes/README.md](../sandboxes/README.md) describes the sandbox. [AGENTS.md](../AGENTS.md) holds the conventions and the commands to run, and [docs/contributing/build-and-test.md](../docs/contributing/build-and-test.md) is the full reference for the build and the gates; both apply to people as well as coding agents.

## Repository Layout

- `src/` - NuGet packages
- `tests/` - unit, integration, and harness projects
- `docs/llms/` - domain guides for consumers and their coding agents
- `docs/contributing/` - build, test, CI, and release references
- `docs/authoring/` - how to write the guides and package READMEs
- `demo/`, `sandboxes/`, `benchmarks/` - hosts that show, drive, and measure the packages
- `eng/`, `scripts/` - build files, baselines, and the tooling behind the `make` targets
- `Directory.Packages.props` - central package versions
- `headless-framework.slnx` - solution entry point

Most domains follow an abstraction + provider split:

- `Headless.*.Abstractions` exposes contracts
- `Headless.*.<Provider>` contains concrete implementations

When multiple providers share a behavior contract, prefer a shared `*.Tests.Harness` project for conformance tests instead of duplicating provider fixtures.

## Coding Rules

- Use file-scoped namespaces.
- Prefer primary constructors for DI when they fit the type.
- Use `required` and `init` where appropriate.
- Default to `sealed` unless inheritance is intentional.
- Prefer collection expressions and pattern matching over older syntax.
- Keep package versions in `Directory.Packages.props`. Do not add `Version=` to `.csproj` files.
- Match existing naming, option validation, setup extension, and dependency registration patterns.

## Tests And Docs

- Add or update tests with every behavior change.
- Summarize the `make verify-affected` result in one sentence of the PR description.
- Update XML docs for public API changes.
- Update the owning `docs/llms/` domain guide when package behavior, options, or setup changes.
- Update a package `README.md` only when its purpose, name, installation command, or canonical links change.
- Update `README.md` or `docs/llms/index.md` only when framework-level guidance or routing changes.

## Pull Requests

- Rebase your branch onto the latest `main` before opening a pull request. Stale branches create avoidable conflicts and waste a review round.
- Open the description with a minimal, clear explanation of the problem, followed by how the change solves it.
- Link the related issue when one exists.
- Call out consumer impact and migration steps when the change is breaking.
- When the change adds, changes, or removes public API, show it as its consumer sees it: one `diff` block per owning type, and who it breaks. A reviewer should understand the API from the PR without reading the diff.
- Ask for the decisions you want the reviewer to make, each linked to its hunk, and say what is safe to skim. Reviewers read the guide and the hunks it points to, not every line.
- Keep PRs reviewable: one PR per logical change, against `main`. When a large mechanical part (package deletions, renames, lockfiles, generated code) would bury the behavior change, open it as its own PR against `main` and merge it first.
- Say what shows the change works, by behavior, and what you did not verify. For a fix, name the test that fails without it.

## Releasing

Packages publish only from a published GitHub Release. [docs/contributing/releasing.md](../docs/contributing/releasing.md) covers the labels, the rehearsal, the integrity gates, and recovery from a partial release.
