---
name: release
description: "Release headless-framework: pick the version, finish the drafted notes, publish the GitHub Release, approve its gates, and verify the packages. Use to cut, publish, or recover a framework release."
---

# Release headless-framework

Publish one version of every `Headless.*` package from a commit on `main`. Publishing a GitHub Release starts the release jobs in `ci.yml`, which test, pack, and push. This skill adds what they cannot judge: the version, the notes, and whether the packages work. **Done** when the new version restores from GitHub Packages, or the run stops at a named blocker.

Read [Releasing](../../../docs/contributing/releasing.md) first. It owns the workflow, the integrity gates, and recovery from a partial publish.

## Boundaries

- **Publishing needs a live request.** Start only when the owner asks for this release, or when a standing grant in the active instructions covers it. A published version is permanent.
- **Release the commit, not the checkout.** Read every claim about what ships from the release commit (`git show <sha>:<path>`), because a checkout can hold unmerged work.
- **Stop instead of forcing.** Never delete or overwrite a published version, change a secret, variable, or environment, bypass a required check, or choose `1.0.0` yourself.
- **The notes are public.** Never name a private repository, a consumer app, or a local path in them.

## Step 1: Choose the commit and version

1. Run `git fetch --tags origin`. `SHA` is `git rev-parse origin/main` unless the owner names another commit, and `PREV` is the newest tag. Tags have no `v` prefix.
2. Read every check on `SHA`: `gh api repos/xshaheen/headless-framework/commits/$SHA/check-runs --paginate --jq '.check_runs[] | [.name, .status, .conclusion] | @tsv'`. `CI status` must be there with `success`, and every other check must be `success` or `skipped`. Just after a merge the list can be empty or incomplete, so wait for it in the background.
3. Start from `git diff --stat $PREV..$SHA`, then read the public changes in `src/`. Files outside it ship too: `docs/llms/` is packed into `Headless.Docs`, `Directory.Packages.props` sets the dependency versions, and `Directory.Build.*` and `eng/` shape the packages. Before 1.0, a break or a new feature raises the minor version, and anything else raises the patch. A break is anything that can fail a consumer's build or change its behavior without an edit on its side, a storage schema step included. When unsure, treat it as a break. The diff decides, because Release Drafter reads only pull request titles.
4. When packaging or time handling changed, run the rehearsal that Releasing describes and wait for it to pass.

**Stop if** a check failed or nothing that ships changed.

## Step 2: Finish the notes

Release Drafter keeps an unpublished draft. `gh` finds a draft by the tag it will create, not by its title: `gh release list --json tagName,isDraft --jq '.[] | select(.isDraft) | .tagName'`. When there is none, Step 3 creates the release. Copy the body (`gh release view <draft tag> --json body --jq .body`) to a local file and rewrite it for a consumer deciding whether to upgrade, in the shape of the previous release (`gh release view $PREV --json body --jq .body`):

- Open with what the release lets a consumer do.
- List every break first, with who it affects and a **Migration** step. Always list a schema change here, because an app applies it at deploy time and its own migrations never show it.
- Describe features and fixes by outcome, each with its pull request number. Drop maintenance entries a consumer cannot notice.
- Compare the entries with the diff from Step 1, since the draft can miss or misfile a change.

Keep the file local until Step 3. Every push to `main` makes Release Drafter rewrite the draft's body and reset its target, so notes saved into the draft can be lost.

## Step 3: Publish

1. Run `gh api repos/xshaheen/headless-framework/actions/variables/PUBLISH_NUGET_ORG --jq .value`. While it is `false`, the release stops at GitHub Packages. Any other result also publishes to nuget.org, so stop unless the owner asked for that.
2. State the commit, version, and registry, then publish with the notes and the commit in the same call: `gh release edit "<draft tag>" --draft=false --tag $VERSION --title $VERSION --target $SHA --notes-file <file> --latest`. Without a draft, use `gh release create $VERSION --target $SHA --title $VERSION --notes-file <file> --latest`.
3. Find the run whose `headBranch` is `$VERSION`: `gh run list --workflow ci.yml --event release --commit $SHA --json databaseId,headBranch,status`.
4. Two gates wait for a reviewer: `R2 Conformance`, then `GitHub Packages`. Run this wait in the background, never in the foreground. It ends when a gate opens, the run completes, or an hour passes:

   ```bash
   PENDING="repos/xshaheen/headless-framework/actions/runs/$RUN/pending_deployments"
   for _ in $(seq 120); do
     [ "$(gh run view "$RUN" --json status --jq .status)" = completed ] && break
     [ "$(gh api "$PENDING" --jq length)" -gt 0 ] && break
     sleep 30
   done
   gh run view "$RUN" --json status,conclusion
   gh api "$PENDING" --jq '.[] | [.environment.id, .environment.name, .current_user_can_approve] | @tsv'
   ```

   Approve only those two, by id, then wait again until the run completes: `gh api -X POST "$PENDING" -F 'environment_ids[]=<id>' -f state=approved -f comment="Release $VERSION"`.

**Stop if** a gate has another name or this account cannot approve it. Report it and leave the run waiting.

## Step 4: Verify

1. Confirm that the `Release · Publish to GitHub Packages` job succeeded.
2. In a new scratch project outside this repository, reference a package this release changed at exactly `$VERSION` and run `dotnet restore --no-http-cache` against GitHub Packages. NuGet otherwise reuses a version list it cached before the release. A 401 or 403 means the credential is missing, so report the restore as not verified.

## When it fails

Read the failed job's log first.

- **A runner, network, or registry fault before any push**, such as "No space left on device" in a test leg: run `gh run rerun $RUN --failed` once. A second failure is a real one.
- **A code fault, with nothing pushed:** first turn the release back into a draft (`gh release edit $VERSION --draft=true`) and delete its tag on the remote and locally (`git push origin :refs/tags/$VERSION`, `git tag -d $VERSION`). Only then merge the fix through a normal pull request and repeat from Step 1. While the failed tag exists, Release Drafter starts a second draft and Step 1 compares against the failed version, so both miss its changes.
- **Any package was pushed, or you cannot tell:** the version is spent. Follow [Immutable publication](../../../docs/contributing/releasing.md#immutable-publication) to reconcile it or release the next version.

## Report

Give the version and the API change that set it, the commit, the release link, and what Step 4 proved. List each break with its migration step. Upgrading an application is separate work, so change none here.
