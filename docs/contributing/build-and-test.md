# Build and test reference

[AGENTS.md](../../AGENTS.md#build-and-test) says which command to run and when. This file explains how each target selects, runs, reuses, and reports. Read the section your task needs:

- **Select:** [The affected scope](#the-affected-scope), [Files a test reads](#files-a-test-reads)
- **Run:** [Test one class or project](#test-one-class-or-project), [Prove a bug fix](#prove-a-bug-fix), [Fix a flaky test](#fix-a-flaky-test), [Integration suites](#integration-suites)
- **Gate:** [The proof](#the-proof), [Proof reuse](#proof-reuse), [Analyzer findings](#analyzer-findings), [Test discipline](#test-discipline), [Coverage floors](#coverage-floors), [Unused references](#unused-references), [Git hooks](#git-hooks)
- **Build:** [Restore and lock files](#restore-and-lock-files), [Build modes](#build-modes), [Dashboards](#dashboards), [New projects](#new-projects), [Pinned tools](#pinned-tools)

[CI](ci.md) covers the workflows, and [Releasing](releasing.md) covers publication.

## The affected scope

The solution has ~430 projects. A full build takes a long time, and the integration suites take minutes per module. Build and test only the projects your change affects:

1. The projects you changed.
2. The projects whose behavior depends on the code you changed. For example, a change to `Headless.Caching.Abstractions` affects every `Headless.Caching.*` provider.
3. The unit and integration test projects of the projects in 1 and 2.

`make affected` prints that set. `scripts/project-graph.py` computes it from the `ProjectReference` graph, uncommitted and untracked files included. The base is the branch's upstream when that is another branch (a stacked branch), else `origin/main`.

The affected and project-scoped targets are `test-class`, `test-project`, `build-project`, `build-affected`, `test-affected`, `test-failed`, `lint-affected`, `verify-affected`, `test-affected-integration`, and `quality-analyzers-affected`.

**What a changed file selects:**

| Changed file | Projects selected |
| --- | --- |
| A file in a project's directory | That project |
| A build file a project `<Import>`s (`eng/DashboardSpa.targets`), or a file that build file links by its own directory (the source under `src/Headless.Generators.Shared`) | The importing projects |
| A file outside the directory that the project file names as an item | That project; see [Files a test reads](#files-a-test-reads) |
| A project nested in another project's directory (a probe its host builds or reads at test time), or a package the probe references | The host |
| A rule in an analyzer project that `Headless.Checks` carries (`src/Headless.Analyzers`), or its module generator (`src/Headless.Modules.Generator`) | Every project that reaches `Headless.Checks`, because the root `Directory.Build.targets` runs them in each one |
| The app map tool (`src/Headless.AppMap.Generator`), which `Headless.Checks` packs | `Headless.Checks`, and every project that has an `AppMap.txt` |
| A build-wide file (`global.json`, `Directory.*.props`, `.editorconfig`), or a file a `Directory.Build` file links into every project (`eng/BannedSymbols.*.txt`, `tests/xunit.runner.json`) | Every project below it |
| `Directory.Packages.props`, when the change only adds, removes, or moves `<PackageVersion>` versions | The projects whose `packages.lock.json` resolves those packages, and any project without a lock file |

**Local and CI scopes differ.** A local run adds only the direct dependents of a changed project. A pull request's CI run adds every transitive dependent (`scripts/project-graph.py affected --transitive`), so CI can fail on a dependent of a dependent that the local run skipped; `AFFECTED_TRANSITIVE=true` widens a local run to match. CI also runs everything for a `Directory.Packages.props` change.

## Files a test reads

A test that reads a file outside its project declares it, or an edit to that file neither runs the test nor retires its reused pass:

- **One file:** name it in the project file as a `None`, `Content`, `Compile`, `EmbeddedResource`, or `AdditionalFiles` item, without a property in the path. `Headless.Messaging.PackageReference.Tests.Unit` declares `eng/expected-packages.txt` this way.
- **A repository scan:** list each pattern, relative to the repository root, in the project's `<RepositoryScans>` property, as `Headless.WireContract.Tests.Unit` does. A matching file then runs the project's tests.

Read either kind through `tests/RepositoryFiles.cs`, linked into the test project. It refuses a file or a scan the project file does not declare.

## Test one class or project

`make test-class` finds the one test project that declares the class, and builds and runs only that project, in seconds. `test-method`, `test-namespace`, and `test-query` work the same way:

```sh
make test-class CLASS='*CultureHelperTests'
```

- When several projects match, it stops and lists them: add `TEST_PROJECT=<name>`. `test-trait` always needs `TEST_PROJECT`.
- `PROJECT` and `TEST_PROJECT` take a project name (`Headless.Slugs`, or `Slugs`) or a `.csproj` path on every target.
- `REPEAT=5` repeats the run and reports which runs failed.
- `ATTACH=true` makes the test process print its id and wait for a debugger.

`make test-affected` is for the end of the work, not the loop. It builds the affected set in one solution-filter build, then runs every affected `*.Tests.Unit` project to completion, so one failing project does not hide the rest. If the build fails, it skips the tests rather than run them against stale binaries. The affected test stages pass `--timeout $(TEST_TIMEOUT)` (15 minutes per module), so a hung suite fails its stage instead of running on.

**After a narrow fix, run `make test-failed`, not the whole gate.** It reads the latest `verify-affected`, `test-affected`, or `test-affected-integration` proof bundle and re-runs only the test projects whose modules failed, integration modules included, in one build and one parallel run. It names any other failed stage with the target that repeats it. Finish with one full run of the gate that failed.

## Prove a bug fix

A bug fix's proof is a test that fails on the base and passes on the fix:

```sh
make prove TEST='*CultureHelperTests'
```

It copies this branch's changed test files onto the merge base with `BASE` (default `origin/main`) in a detached worktree, runs the `--filter-class` match there and here, and prints both results. Add `TEST_PROJECT=<name>` when several projects match; `PROVE_FILTER=--filter-method` selects by method.

make itself exits 2 for any nonzero recipe exit, so read the code from the `Error <code>` at the end of make's `prove` failure line:

| Code | Meaning | Next |
| --- | --- | --- |
| 0 | The tests fail on the base and pass here | The fix is proven |
| 1 | The tests fail here | Fix the code or the test |
| 3 | The tests also pass on the base | The test does not catch the bug, or a race is hidden; see below |
| 5 | The copied test files do not build on the base; the compiler errors are printed | Narrow `PROVE_PATHS` to the files that build there |

A test of async ordering or of a blocked caller can exit 3 while the base still has the bug, because runtime async hides the race in a normal .NET 11 build. Before you decide that the base does not have it, repeat the run with coverage, which brings the race back: add `TEST_ARGS='--no-progress --coverage'`.

A purely visual fix (spacing, color, alignment) proves itself with before and after screenshots instead.

## Fix a flaky test

No gate retries a failure, because a test that fails one run in twenty can be a real race in the code it checks.

1. Search the open issues, pull requests, and remote branches for the test's name. If nobody has it, open the issue first, so that two people do not fix it at once.
2. Reproduce it with `make test-class CLASS='*YourTests' REPEAT=20`.
3. Find the cause. Tests usually flake on a wall-clock wait, a fixed delay standing in for an ordering, or a process-wide listener or counter that hears tests running in parallel.
4. If the fix cannot land in your change, quarantine the test against the issue, so it skips visibly until the issue closes. The [messaging harness](../../tests/Headless.Messaging.Tests.Harness/README.md#guarantees-and-quarantine) shows how.

## Integration suites

**The pull request runs them.** `integration.yml` and `messaging-integration.yml` run every suite the change reaches, and the pull request is ready only when `Integration status` and `Messaging integration status` pass on its head commit. Before you push, run only the integration classes you changed or expect to break, with `make test-class`. Run `make test-affected-integration` locally only to reproduce a red run or when GitHub's runners are unavailable, and say so in the PR.

What `make test-affected-integration` does:

- It needs Docker, and checks the daemon before it builds anything.
- It analyzes the changed projects right after the build and skips the suites on a finding, because the fix re-runs them anyway.
- It runs the affected integration suites, plus every unit suite that references an edited package that owns an integration project, whatever the suite's name.
- It is the coverage check for those packages: it merges the reports and warns when their changed lines fall below the [coverage floors](#coverage-floors). With no such package edited, or only `Headless.Testing` packages, which coverage never measures, it skips coverage.

**Read coverage from the pull request.** The `Integration · changed-line coverage` job runs the same target with `AFFECTED_DIRECT_SUITES=true` and publishes its `summary.md` in the run summary: read it, and explain each miss as [Coverage floors](#coverage-floors) says. That setting keeps only the integration suites that reference an edited package directly, plus the package's own suite, and skips the analyzer stage, because other CI jobs already run both. A line only a more distant suite reaches shows there as uncovered, which is the "Integration-only behavior" reason. The job is a report, so it never fails the status.

## The proof

`make verify-affected` is the final local check. It runs these stages:

1. **Format:** checks the changed C# and MSBuild files, which the pre-commit hook would otherwise format after the proof.
2. **Test discipline:** checks the changed test files against [Test discipline](#test-discipline).
3. **Lock files:** checked when a project or package file changed.
4. **Build and analyzers:** builds the affected set and analyzes the changed projects. A finding skips the unit tests, since the fix re-runs them anyway.
5. **Unit tests with coverage:** runs the affected unit tests. Coverage is collected only when the change edits `src/` code the coverage settings measure. A change to test projects or the `Headless.Testing` packages alone has no floor to hold it to, so the `coverage-merge` row says so and the summary lists no assembly coverage.
6. **Coverage gate:** warns below the unit floor, or below the changed-line floors for packages without an integration project, and lists every uncovered changed line. It names packages with an integration project as deferred to `make test-affected-integration`.
7. **Dashboards:** checks each SPA whose `wwwroot/` changed.

`make lint-affected` runs the static stages alone (1 to 4, building only the changed projects), so a finding the build does not report surfaces before the gate's suites run. `make check` adds the layering check and test discipline over every test file.

**Read the result** in `artifacts/proof/<run>/summary.md`, or `summary.json` for tools: stage results, the slowest modules, failed tests with their first message line, compiler and analyzer findings grouped by rule, line and branch coverage of the changed assemblies, and the coverage gate. Summarize it in a sentence of the PR description; never paste its table, output, or path.

A bundle that selected no project while `HEAD` changes `src/` against `origin/main` fails its `affected-selection` stage: the base was wrong, not the tests.

## Proof reuse

`verify-affected` and `test-affected-integration` reuse an earlier passing bundle of their kind when the inputs match. A message-only amend, or a rebase onto a `main` that touched nothing the selection builds or scans, prints `Reused: commit <sha> proved the same inputs` and costs seconds.

- **Cite the right commit.** The reused `summary.md` names the commit that ran the stages; cite that commit in the PR's sentence.
- **What retires a bundle:** any change to the selection's files, the build-wide files, the branch's patch, or the gate's settings. `PROOF_REUSE=false` always runs.
- **What the key leaves out:** the gate's own code (`Makefile`, `scripts/`). It counts the solution, the test-discipline baseline, and the central package versions only for the projects the selection compiles. When you make a tooling change that can turn a verdict, bump `PROOF_GATE_VERSION` in the `Makefile`, which reruns every gate once.
- **Modules are reused one by one too.** A test module does not run again when its own `ProjectReference` closure, the repository-wide inputs, and the gate's settings match a module that passed in an earlier bundle of the same gate. The summary lists it with the commit that ran it; cite that commit too. So a review fix in one package, or a rebase onto a `main` that changed one package, reruns only the modules that compile that package or declare a scan that matches one of its files. The build and analyzer stages still run.
- **Scanning tests reuse less.** A selection that holds a scanning test counts everything it scans.

## Analyzer findings

**A green test run is not a clean build.** The test SDK's `DisableAnalyzersWhenRunningTests` target turns analyzers off for the test project itself during `dotnet test`, so findings in test code pass a test run. Referenced `src` projects still build with analyzers. `make verify-affected` and `make quality-analyzers-affected` check both.

The analyzer stage fails on info-level suggestions as well as warnings and errors. Resolve every finding, then run `make verify-affected` again:

- Fix each valid finding.
- Suppress each invalid finding with an inline reason, as [Code rules](../../AGENTS.md#code-rules) describes.

| To check | Run |
| --- | --- |
| Only the projects you changed, analyzers alone | `make quality-analyzers-affected` |
| One dependent project | `make quality-analyzers-project PROJECT=<name>` |
| The whole solution | `make quality-analyzers` |
| A noisy run, narrowed | add `QUALITY_SEVERITY=warn` or `QUALITY_DIAGNOSTICS=MA0154` |

The local stage is stricter than CI: CI's `Lint · .NET analyzers` job runs only `make rebuild`, so it fails on warnings and errors but not on info-level suggestions.

**`Release` and CI builds treat warnings as errors by default.** `Headless.NET.Sdk` `0.16.0+` gates compiler and analyzer warnings with `HeadlessTreatWarningsAsErrors`, which defaults to `true` on CI and in `Release` builds (the default `CONFIGURATION` for `make` targets) and `false` in local `Debug` builds. Pass `-p:HeadlessTreatWarningsAsErrors=false` to keep warnings as warnings in `Release` or CI builds, or `-p:HeadlessTreatWarningsAsErrors=true` to fail local `Debug` builds on warnings.

**`make quality-fix` refuses to run without a filter.** Pass one rule at a time in `QUALITY_DIAGNOSTICS`, and run `make rebuild` between rules, because four fixers emit code that does not compile.

**How findings are collected.** The build passes `HeadlessWriteAnalyzerErrorLog=true` (and `HeadlessAnalyzeProjectsFile` on non-global changes, from `Headless.NET.Sdk 0.11.0+`) to write each changed project's diagnostics to `obj/<configuration>/<tfm>/analyzers.sarif`, and the analyzer stage reads those logs. A changed project whose log is older than its assembly, because something built it since without the log, is re-analyzed with `dotnet format analyzers`.

## Test discipline

Test code adds none of these: a real wait, a wall-clock read, a per-test timeout or retry, a skip without an issue or capability, its own clock that overrides `CreateTimer`, or its own search for the repository root. `make test-discipline` enforces it for every test file, C# under `tests/` and the dashboard SPAs' tests alike. `verify-affected` checks the changed test files, and CI checks all of them. `scripts/test-discipline.py` lists what each rule matches.

**Use instead:**

- To know when the code under test armed a timer, use `TimerSignalingFakeTimeProvider` from `Headless.Testing`, not a local `TimeProvider` or `FakeTimeProvider` subclass that overrides `CreateTimer`.
- To read repository files, use `RepositoryFiles` ([Files a test reads](#files-a-test-reads)).

**Opt out for a legitimate case**, such as a test of real timeout behavior, a subprocess or network fixture, or a clock that needs timer semantics the shared one lacks. Put a reason comment on the line or the line above: `// real-wait: <why>`, `// wall-clock:`, `// test-timeout:`, `// skip: <capability>`, `// create-timer:` on the class line, `// repository-root:`, or `// quarantine: #123 <why>`. The messaging fast tier ignores the `real-wait` opt-out, because it runs on simulated time.

**The baseline only falls.** `eng/test-discipline-baseline.txt` froze the existing count per file and rule. A count that rises fails, naming the file, rule, and fix. A count that falls also fails, until `make test-discipline-baseline` writes it back. That target never raises a line, except that it records a rule the merge base does not have yet at its current counts.

## Coverage floors

Coverage follows the testing diamond: integration tests carry most of the weight, so no floor asks unit tests alone to cover code whose real behavior sits behind a broker, a database, or an HTTP host. A package has such an external dependency when it owns a `tests/<Package>.Tests.Integration` project.

| Measure | Floor | Tests counted | Measured by |
| --- | --- | --- | --- |
| Changed lines | 80% line, 70% branch | unit tests; unit + integration for a package with an integration project | `make verify-affected` for packages without an integration project; `make test-affected-integration` for packages with one, run by the pull request's `Integration · changed-line coverage` job |
| Unit coverage of a package without an integration project | 60% line, whole assembly | unit tests | `make verify-affected` |
| Mutation score | target 70%, goal 85% | unit tests | `make mutation` and the weekly `mutation.yml`; reported, never gated |

Changed lines are the executable `src/` lines the branch adds or changes against the merge base, uncommitted work included, so a PR answers for its own code and not for older code in the same assembly. A package with an integration project is never held to a unit-only figure.

The floors are comply-or-explain, not a hard gate. The proof marks a miss as a warning and lists every uncovered changed line; the proof still passes. Meet the floor, or explain each miss in a sentence of the PR description with one of these reasons:

- **Glue code**: registration, options wiring, or a one-line delegation whose failure every other test would expose.
- **Integration-only behavior**: code whose real behavior only a broker, database, or host shows, covered by an integration test that `make test-affected-integration` did not run here (name it).
- **Unreachable branch**: a defensive branch no test can reach without faking the runtime.
- **Cost above risk**: a test that would need more fake machinery than the code it checks; say what would break and why that is acceptable.

"Not done yet" is not a reason: add the tests. `COVERAGE_GATE=fail` turns a miss into a failed proof for anyone who wants the strict gate.

## Unused references

Run `make quality-references` after you add or change a reference; CI does not run it. It builds with ReferenceTrimmer, under `artifacts/reftrim` and with its own lock files, lists every `PackageReference` or `ProjectReference` the compiled code does not use, and exits 3 on findings. `PROJECT=<name>` checks one project.

Remove each finding, or mark a deliberate reference `TreatAsUsed="true"` with the reason in a comment. Turn the tool off for a project that compiles code at run time (`<EnableReferenceTrimmer>false</EnableReferenceTrimmer>`).

## Git hooks

The hooks gate formatting, not code: neither compiles, runs analyzers, or runs tests. Pre-commit formats staged C# and MSBuild files (`.csproj`, `.props`, `.targets`, `.slnx`) and lists only the files it changed; silence means nothing changed. Pre-push runs a CSharpier check on changed files.

To format your change before that, run `make format-changed` (C# and MSBuild files) or `make dashboards-format` (dashboard SPAs), not `dotnet csharpier` or `prettier` directly. To compile the solution by hand, run `make hook-build`.

## Restore and lock files

Run `make restore` after a package or project-reference change and commit every `packages.lock.json` it changes, because CI restores in locked mode and fails on a stale one. One new reference changes the lock file of every project above it. `make check-locks` finds a stale lock file, and `lint-affected` and `verify-affected` run it.

`make build` and `make test-project` both run with `--no-restore`. A restore is stale when `obj/project.assets.json` is missing, or older than `Directory.Packages.props`, the project file, or the project lock file. Then:

- `make build` fails and prints the exact `make restore` command to run.
- `make test-project` restores that one project with `--locked-mode` first, so a fresh worktree or rebase does not stall the inner loop. `AUTO_RESTORE=false` keeps the strict check.
- `make rebuild` always restores.

## Build modes

- **`build-fast` and `build-project-fast` only type-check.** They drop analyzers and mark their assemblies with their own version. Alternating them with a normal build therefore recompiles the graph, so use one kind of build for the whole session.
- **An incremental `make build` skips the analyzers of up-to-date projects.** Only `rebuild` and `quality-analyzers` build with `--no-incremental`.
- **`make test-project-fast`** (`--no-build --no-restore`) costs less with warm outputs and no source change.

## Dashboards

Before you change a dashboard front end, read [src/Headless.Dashboard/wwwroot/AGENTS.md](../../src/Headless.Dashboard/wwwroot/AGENTS.md).

- **Check one SPA with `make dashboard-<name>-test`**, such as `dashboard-jobs-test`, or every SPA with `make dashboards-test`. Each checks formatting with Prettier, lints, type-checks, runs Vitest, and builds. CI's dashboard jobs run the same targets, and `make verify-affected` runs them for a SPA your change touches. `make dashboards-format` fixes the formatting.
- **Run scripts through `make` or `pnpm run`.** Do not call `npx`, because a wrapper on `PATH` can hide the tool's output, and do not call `pnpm dlx`, because it runs a package the lockfile does not pin.
- **A .NET build also builds the SPA**, so it needs Node 22+ and pnpm on `PATH`. A build of `Headless.Dashboard` or any `Headless.<Feature>.Dashboard` module runs `pnpm install --frozen-lockfile` at the repository root when `pnpm-lock.yaml` is newer than `node_modules/.modules.yaml`, then `pnpm run build` in the SPA's `wwwroot` (`eng/DashboardSpa.targets`), and embeds the generated `wwwroot/dist`, which is not committed. If `wwwroot/dist` already exists, `/p:BuildDashboardSpa=false` skips the pnpm build. `make dashboards` rebuilds the SPAs.
- **A type-check that fails with unrelated errors can be a bad `node_modules`.** One that npm wrote shadows pnpm's packages, and the errors never name it. `make doctor` reports it with its fix.
- **Drive the dashboards in a browser** with `make up`, `make ready`, and `make down`. [sandboxes/README.md](../../sandboxes/README.md) lists the URLs, sign-in, and seed scenarios.

## New projects

Give every new `.csproj` a Headless MSBuild SDK, not the stock `Microsoft.NET.Sdk`. [global.json](../../global.json) pins the SDK versions in its `msbuild-sdks` block, so omit the version from the declaration: `<Project Sdk="Headless.NET.Sdk.Web">`.

| Project type | SDK |
| --- | --- |
| Library, console app | `Headless.NET.Sdk` |
| ASP.NET Core / Web API | `Headless.NET.Sdk.Web` |
| Test project (xUnit v3, MTP) | `Headless.NET.Sdk.Test` |
| Razor class library | `Headless.NET.Sdk.Razor` |
| Blazor WebAssembly | `Headless.NET.Sdk.BlazorWebAssembly` |
| WPF / Windows Forms | `Headless.NET.Sdk.WindowsDesktop` |

Then add the project to [headless-framework.slnx](../../headless-framework.slnx). These SDKs apply a strict baseline: nullable references, current analyzers, a ban on `Newtonsoft.Json`, deterministic builds, and `Release`/CI warning handling (`HeadlessTreatWarningsAsErrors`). To disable a default, document why. The [Headless SDK agent guide](https://raw.githubusercontent.com/xshaheen/headless-sdk/main/docs/llms/index.md) routes to the configuration switches and `Disable*` properties.

## Pinned tools

[dotnet-tools.json](../../dotnet-tools.json) pins the CLI tools. Run `dotnet tool restore`, then `dotnet <tool>`.
