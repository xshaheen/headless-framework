# Pull requests

Read this before opening or rewriting a pull request description. [AGENTS.md](../../AGENTS.md#pull-requests) holds the always-loaded scoping, public-repository visibility, and Conventional Commit title rules.

## Write for the reviewer

There is no fixed template; shape the description to fit the change.

- Open with one or two sentences stating what behaves differently now and what was wrong before. A small change can be that summary and one line of proof.
- Add only what the diff cannot show:
  - the problem as whoever hit it saw it, what now behaves differently, and why the fix works;
  - consumer-visible contract changes and who they break (show a public-API change as one `diff` block per owning type);
  - anything a revert cannot undo;
  - open questions you want answered, each linked to its hunk.
- Keep prose outside tables and code blocks under about 300 words (450 for a large PR).
- Name headings for their content, and place screenshots (or a short clip for motion or timing) beside the claim they prove.

## Proof and verification

- State what works on the head commit, by behavior, and what was not verified.
- For a bug fix, name the test that fails without it.
- Summarize a gate or test report in a single sentence; never paste its table, raw output, or artifact path. When a proof bundle was reused, cite the commit SHA recorded in `summary.md` ([Proof reuse](build-and-test.md#proof-reuse)).
- Name a command only when it is a focused test a reviewer can rerun, never a gate or wrapper.
- When changed lines fall below the [coverage floors](build-and-test.md#coverage-floors), explain each miss with one of the accepted reasons (`Glue code`, `Integration-only behavior`, `Unreachable branch`, or `Cost above risk`).
