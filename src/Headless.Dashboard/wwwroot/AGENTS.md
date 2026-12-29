# Dashboard front end

These rules cover every dashboard front end: the shell (`apps/shell`), the SDK (`packages/sdk`, `@headless/dashboard-sdk`), the Vite preset (`packages/vite`, `@headless/dashboard-vite`), and every module under `src/Headless.*.Dashboard/wwwroot`. The repository-root `AGENTS.md` still applies. Before adding a view, module, or SDK component, read [MODULES.md](MODULES.md) for SDK entries, list views, module imports, and size budgets.

## Stack

React 19 and strict TypeScript (`tsconfig.base.json`), built with Vite and tested with Vitest, Testing Library, and jsdom. The SDK wraps shadcn's React Aria components; modules consume React, React Aria, React Router (`/router`), TanStack Query (`/query`), Lucide icons (`/icons`), and Recharts (`/charts`) through the shell import map and SDK entries. Every package belongs to the repository-root pnpm workspace (`pnpm-workspace.yaml`, `pnpm-lock.yaml`).

## Build, format, and check

- Run `make dashboard-<name>-test` (for example `make dashboard-shell-test` or `make dashboard-jobs-test`) for the SPA you changed, or `make dashboards-test` for all of them. Each target checks Prettier formatting, lints, type-checks, runs Vitest, and builds against `packages/vite/budget.json`; CI runs the same targets.
- Prettier owns formatting via the repository-root `.prettierrc.json` (no semicolons, single quotes, 120 columns). Run `make dashboards-format` instead of formatting by hand; the check fails on unformatted files.
- Run scripts through `make` or `pnpm run`. Never call `npx` (a `PATH` wrapper can hide tool output) or `pnpm dlx` (runs unpinned packages).
- Require Node 22.18 or later. Add npm packages only at versions at least 7 days old, pin them exact, and commit `pnpm-lock.yaml` in the same change.

## Code style and state

- Write function components and hooks; no classes. Declare top-level functions with `function` rather than arrow constants.
- Name files and folders in kebab-case (`run-page.tsx`, `date-range/`) and import local files with their extension (`'./runs.ts'`).
- Give each route view one default-exported function component (`export default function RunsView`) for `lazy: () => import(...)`; use named exports everywhere else.
- Use `import type` for type-only imports, `interface` for object shapes, and `type` for unions or derived types.
- Avoid `enum`: declare values as an `as const` array and derive the union from it (see `runStatuses` and `RunStatus` in Jobs). Model multi-state values as discriminated unions and handle every case.
- Treat server data as untrusted at the boundary: type it and narrow `unknown` with checks rather than casts.
- Name booleans as questions (`isPending`, `hasMore`, `canOperate`).
- Keep one concern per file. Place helpers shared by two views in the module's shared file (`parts.tsx` in Jobs) and helpers shared by two modules in the SDK.
- Keep server data in TanStack Query (SDK `/data` hooks); never copy it into another store. Keep component state local; use a Zustand store (never React context or module-level variables) when non-parent-child components must share client state.

## UI

- **Modules ship no CSS:** no stylesheets, no `style` attributes, and no `className` (enforced by ESLint and the Vite preset manifest check). Compose SDK components; when one is missing, add it to the SDK with tests and document it in the dashboards guide.
- **SDK and shell styling:** Tailwind compiles only SDK and shell sources using semantic classes mapped to `tokens.css`. The shell has no stylesheet of its own: reusable rules become SDK tokens, utilities, or components, and the rest use utility classes on shell elements. Dark is the default theme and light is the alternate; use logical properties so RTL pages mirror.
- **Status vs. icons:** render a status as a coloured dot and a word, never an icon. Use icons only on stat cards, card titles, actions, and empty states.
- **Data honesty:** draw charts only from server-provided series. Render unmeasured points as gaps, never zero, and show percentages only when every underlying count is exact.
- **Explicit states:** handle loading, empty, error, and stale data explicitly; a failed request never renders as an empty list.
- **Accessibility:** preserve keyboard navigation, visible focus, and accessible names on every control. Keep disabled actions focusable and explain why via `disabledReason`.
- **Commands:** actions on existing objects (cancel, requeue, edit, delete) go through shell commands (confirmation, reason, operator log, inline server response including refusals). Creating an object through a module endpoint requires operate permission.

## Performance

- Keep each route view in its own lazy chunk. Import heavy SDK entries (`/table`, `/charts`, `/date-range`) only in views that use them.
- Never bundle React, React Aria, React Router, or TanStack Query into a module; the preset fails the build if one appears.
- Memoize only when measurements or referential identity require it.
- Stay under `packages/vite/budget.json`; raising a budget is a separate, explained change.

## Tests

- Put tests in each package's `test/` directory. Mount modules with `renderModule` from `@headless/dashboard-sdk/testing` and serve API responses from `test/fake-server.ts`.
- Assert user-visible behaviour (roles, accessible names, sent requests), not component internals.
- A test must fail when its named behaviour breaks; never use markup snapshots as proof of behaviour.
