# CI reference

What each workflow builds, tests, and reports. Read it before you change a workflow or act on a CI result. [Releasing](releasing.md) covers publication.

| Workflow | Runs on | Result | Gates a merge |
| --- | --- | --- | --- |
| `ci.yml` | Pull requests, `main`, releases, dispatch | `CI status` | Yes, the only required check |
| `integration.yml` | Pull requests, weekly, dispatch | `Integration status` | Not required by GitHub, but do not merge while red or pending |
| `messaging-integration.yml` | Pull requests, `main`, weekly, dispatch | `Messaging integration status` | Same |
| `coverage.yml` | Weekly, dispatch | `coverage-results` artifact | No |
| `mutation.yml` | Weekly, dispatch | Scores in the run summary | No |
| `jobs-chaos.yml` | Weekly, dispatch | Verdicts in the run summary | No |

## Pull request checks

- **CI compiles twice, then runs the unit suite.** The `build` job uses `-p:RunAnalyzers=false`, and the `analyzers` job runs the full analyzer set. Both use `--no-incremental` and treat warnings as errors.
- **A pull request builds and tests only what it can affect.** `make ci-scope` selects the changed projects, every transitive dependent, and their test projects, and writes solution filters that both .NET jobs build. [The affected scope](build-and-test.md#the-affected-scope) compares it with a local run.
- **Some changes run everything.** Pushes to `main`, releases, and dispatches build and test the whole solution. So does a pull request that changes anything outside a project, such as a workflow, a script, the `Makefile`, a build-wide props file, or package versions. `eng/test-discipline-baseline.txt` and `eng/namespace-baseline.txt` are the exceptions: only the static checks read them, and the `Lint · Scripts & invariants` job runs those on every change.
- **A documentation-only pull request skips the .NET jobs.**
- **Some breaks surface only after merge.** The project graph cannot see a reflection-only or runtime-discovered dependency, so only the full run on `main` catches it.
- **Every CI run checks layering.** The `Lint · Scripts & invariants` job runs `make check-layering`: an Abstractions package references only Abstractions or foundation packages, a family's root package never references that family's providers, and no public namespace or source folder is named after a kind of type.
- **Every CI run checks the documentation.** The `Lint · Scripts & invariants` job runs `make check-docs`: `AGENTS.md` fits what Codex loads, and every Markdown link, anchor, and section named in its task table resolves. The code in the feature card equals the demo it is copied from. A documentation-only pull request runs it too.
- **CodeQL does not compile.** It uses build-mode none, so it does not analyze code that source generators emit.

## Integration workflows

Both workflows report on every pull request, also when no suite was selected. Do not merge while either is red or pending, and fix a flaky test it shows instead of rerunning into green. [Integration suites](build-and-test.md#integration-suites) covers the local target.

- **`integration.yml`** runs every integration suite a pull request reaches, except the messaging ones, and all of them weekly.
- **`messaging-integration.yml`** runs every messaging integration suite on each pull request and push to `main` that reaches one through the project graph, and a full run with chaos weekly. Its result on a pull request is the real-broker proof. A push skips the suites when its pull request was up to date with `main` and its last commit passed every leg, because the code is identical; the scope job's summary links that run.

## Scheduled reports

- **Coverage.** `coverage.yml` builds and runs the unit suite with coverage every Sunday and on dispatch. Nothing gates on it; the [coverage floors](build-and-test.md#coverage-floors) are enforced by the local proof targets. The `Integration · changed-line coverage` job reports the changed lines of a pull request. No other CI job collects coverage: the `Makefile` turns off the test SDK's default, which adds it to every CI test run.
- **Mutation testing.** `mutation.yml` runs Stryker.NET (`make mutation`) on the foundation packages every Monday. Stryker.NET's Microsoft Testing Platform runner is in preview, so check the report before you act on a score.
- **Jobs chaos.** `jobs-chaos.yml` runs `make test-jobs-chaos` (the `Headless.Jobs.Tests.Chaos` and `Headless.DistributedLocks.Tests.Chaos` projects) at full sizes every Sunday and on dispatch, and publishes each scenario's verdict and the side-effect log of any failure. Replay a failure locally with the seed it printed: `HEADLESS_CHAOS_SEED=<n> make test-jobs-chaos`.

## Change a workflow

- **Add every new CI job to the `needs` list of `CI status`.** `main` requires only that job, and a skipped job passes, so a job left out never blocks a merge.
- **Change branch protection in the same change** when you change a trigger on a required workflow.
