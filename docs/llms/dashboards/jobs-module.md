---
domain: Dashboards
packages:
---

# Jobs module

> Part of [Dashboards](../dashboards.md). The Jobs module from `Headless.Jobs.Dashboard`: registration, options, object kinds, commands, API routes, views, and the migration from `MapHeadlessJobsDashboard`.

## Register the module

```bash
dotnet add package Headless.Jobs.Dashboard
```

`AddJobs()` adds the Jobs module (`Headless.Jobs.Dashboard`) under the id `jobs`. It needs `AddHeadlessJobs(...)` in the same host and takes no entity type arguments.

```csharp
using Headless.Hosting;
using Headless.Jobs;

builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddHeadlessJobs();
builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => { host.ViewPolicy = "ops.view"; host.OperatePolicy = "ops.operate"; })
    .AddJobs(jobs => jobs.OperatePolicy = "jobs.operate"));

app.MapHeadlessDashboard();
```

**Verify:** a signed-in viewer's `GET {base}/api/jobs/functions` (by default `/headless/api/jobs/functions`) answers `200` and lists the functions this host registers, and the shell's sidebar shows a Jobs tab.

| `JobsDashboardOptions` member | Default | Description |
| --- | --- | --- |
| `ViewPolicy`, `OperatePolicy` | the shell's | As for every module. |
| `PayloadPolicy` | the module's view policy | The host policy a user must also pass to read a run's arguments. White space is refused. See [Payload permission](#payload-permission). |
| `ChangeOverlapWindow` | 5 s | How far back each change read reads again. Make it longer than the Jobs store's slowest single write. |
| `ChangePageSize` | 200 | The most changed rows one change read returns, 1 to 1000. |
| `TraceLimit` | 500 | The most runs the trace page lists for one correlation id, oldest first, 1 to 10,000. When more runs carry the id, the page shows the count as `N+` (`500+` by default) and links the runs list filtered by it. |

`AddJobs()` binds `Headless:Jobs:Dashboard` (`JobsDashboardOptions.SectionPath`) when `IConfiguration` is registered, or uses defaults; `AddJobs(Action<JobsDashboardOptions>)`, `AddJobs(Action<JobsDashboardOptions, IServiceProvider>)`, and `AddJobs(IConfiguration)` configure them explicitly. `Headless.Jobs.Dashboard` ships a generated `ConfigurationSchema.json`; see [Configuration schemas and IDE completion](../utilities.md#configuration-schemas-and-ide-completion).

## Object kinds and topics

`run` (a time job or a cron occurrence, by its id), `workflow` (a durable workflow instance, by its id), `cron-job`, `function` (by name), and `node`. Stream topics are `jobs.run`, `jobs.workflow`, `jobs.cron-job`, and `jobs.cron-occurrences`; a change's projection is the run or cron job as its list row shows it, a cron job without its `lastRun`, and its version is the row's change marker in ticks. A deleted row goes out with no projection, so open views refetch it and show `This run no longer exists`; a view whose first fetch lands older than such a change refetches once more instead of showing the older row. Deleting a cron job from the dashboard sends one change on `jobs.cron-occurrences` whose id is the cron job's, however many occurrences it stored, and every open run list drops that cron job's rows in place without reading the list again; a list's exact count drops by the rows it held, and a list with pages still to load is read again for its count. Deleting a time job from the dashboard or through `ITimeJobManager` announces both the run's removal on `jobs.run` and a removal on `jobs.workflow` with the same id (since a workflow shares its root job's id), so open workflow views drop the deleted workflow and open run lists that hold chain or workflow rows read again once the burst settles; a view that holds no such workflow ignores the workflow removal. Like every change a node publishes itself, it reaches the streams on the node that ran the delete; a deleted row never appears in the change read, so views on other nodes drop the rows when they next read the list. A cron job deleted through `IJobsManager` announces only the cron job, because whether its stored occurrences go with it depends on the store.

## Commands

Requeue, Cancel, and Delete need a reason and a confirmation (typed past 100 rows) and run over a filter as Operations. Edit, Duplicate, Force delete, and the cron job's Delete need a reason and a confirmation and run on one object at a time. A call on one object the rules refuse changes nothing and answers `409` with the reason, such as `Paused — resume first`. One row's failure, such as a store that timed out on it, is reported as `Failed` on that row with its reason while the other rows of the call, or the Operation, run on; a call on one object then answers `200` with that failed row, because the store may have written part of the change.

| Command | On | Allowed when |
| --- | --- | --- |
| `jobs.requeue` | `run` | failed, cancelled, or skipped, and the requeue rules accept it |
| `jobs.cancel` | `run` | a queued or running time job with no cancel requested yet |
| `jobs.delete` | `run` | not running, not a keyed time job, and not a fan-out branch or join (delete the job that fans out instead) |
| `jobs.run-now` | `cron-job` | not paused, and not running when the cron job forbids overlap; the done row's `reason` is the new run's id |
| `jobs.pause` / `jobs.resume` | `cron-job` | active / paused and not removed from code; each is the other's inverse |
| `jobs.edit-cron` | `cron-job` | not defined in code; arguments `expression` (required), `timeZoneId`, and `schedulePolicyName` (absent keeps the stored policy, empty removes it) |
| `jobs.edit` | `run` | an idle unclaimed or queued time job that is not keyed and not a chain step; optional `scheduledAt` (ISO 8601 with offset), `request` (JSON, bound to the function's request type, refused when the stored contract version differs), `retries` (0–100), `retryDelaySeconds` (JSON array of seconds, such as `[0.5, 30]`); an argument left out keeps its stored value |
| `jobs.duplicate` | `run` | a finished standalone time job whose function this host registers under the stored contract version; the server copies the stored request, retries, and retry delays into a new run with no business key; optional `scheduledAt`, not in the past, absent means now; the done row's `created` is the new run |
| `jobs.force-delete` | `run` | a running time job with cancel requested, not keyed and not in a chain; it removes the stored rows only, and the running code is not stopped; a job that finished after the read is refused |
| `jobs.delete-cron` | `cron-job` | not defined in code (a definition removed from code may be deleted) and no occurrence running; it removes the cron job with every stored occurrence, and the done row's `reason` is `N stored occurrences removed`; open run lists drop those occurrences at once; an occurrence started after the read refuses it |
| `jobs.delete-schedule-policy` | `schedule-policy` (the policy name) | not declared in code and referenced by no cron job or policy; needs confirmation and a reason |
| `jobs.stop-scheduler` / `jobs.start-scheduler` | `node` | a live node whose scheduler is running / stopped; each is the other's inverse, needs confirmation and a reason, and is recorded in the operator log. Commands for the local node run directly even with forwarding off; commands for a peer are forwarded through the shell's forwarding mechanism using the node's Coordination node id (the module registers the host's Coordination node id as a local forwarding name so key-mode peers accept calls addressed to it). A peer refuses a forwarded stop or start unless its `ForwardedAccess` is `DashboardForwardedAccess.Operate`; the default `View` lets other nodes read its state only. When a peer does not answer, answers `5xx`, or its answer cannot be read, the row is `failed` instead of refused and the operator log records it, because the peer may already have carried the command out; read the node's state before you send it again. Both are refused on a host registered without background services, because it runs no scheduler. A stop lasts until that node's process restarts, when it returns to its configured start mode |

An Operation's filter is `{ kind, functions, statuses, cronJobId, correlationId, fingerprint, from, before, actionableOnly, search }`. A filter with any other field answers `400` on `filter` and names the field, and a repeated property name anywhere in the request body answers `400` on `body` (rule `json`), because ignoring or overwriting a field would widen the scope: the runs list's query spells `function` and `status`, an Operation `functions` and `statuses`. Requeue and Delete freeze on the store's latest change marker at confirm and write each row only while its marker is unchanged, so a run requeued by one chunk that fails again is not touched again; Cancel freezes on creation at confirm and needs no marker, because a running job advances its marker as it reports progress. The operator log records a filter's `correlationId` as `(redacted)`, and the module writes it in no log line.

## Attention and Overview

One item per function and failure fingerprint (`3 failed runs of billing.charge`), recommending `jobs.requeue` over the group's actionable failures; one Critical item when any workflow is halted in `CompensationFailed` (`N workflows failed compensation and need repair`), linking to the Workflows view filtered to `CompensationFailed`; one item per registered function that no live node's run filter claims (`No live node runs billing.charge`), pointing at its `function` object. The Overview shows the share of runs that succeeded, failed runs, and runs that started later than the scheduler's fallback interval after they were due, each over the last 24 hours against the 24 before. The succeeded share is left out while no run finished in the last 24 hours, so an idle system does not read as 0 % succeeded, and shows `Nothing to compare in the previous 24 hr` instead of a change while no run finished in the 24 hours before. Each change shows as a `TrendChip`: a point change for the succeeded share (`-1.1 pt`), and a ratio for failed and late runs (`+15%`), or the change in runs when the 24 hours before had none (`+4`). The Overview's schedule strip gets one track per function that has cron jobs: its occurrences due in the last hour in their status's state role (`sched`, `enq`, `proc`, `ok`, `fail`, or `off`), and the next fires of its active cron jobs in the next hour; a past tick opens its run and a fire opens its cron job.

## Related and payload

A run relates to the other runs with its correlation id (`jobs.same-correlation`), its chain (`jobs.chain`), and its cron job (`jobs.cron-job`); a run with a stored W3C trace parent carries its trace id, so the run offers `Open in tracing tool` when the host set `SetTraceLinkTemplate`. Its payload is its stored request as JSON, or `Unsupported contract version N` when this host registers another version. A run and an attempt carry their exception as `exceptionType`, `exceptionMessage`, and `exceptionStack`: the module reads the JSON the executor stores (the outer exception's type and message, then its frames and every inner exception as a `Type: message` line with its own frames, up to five inner exceptions) into the three, and a reason the store wrote itself, such as `Lease lapsed while running!`, arrives as the message with no type or stack.

## Payload permission

A run stores the arguments it was scheduled with, which often carry personal data. Set `PayloadPolicy` when some users may watch and operate the module but may not read those arguments:

```csharp
using Headless.Dashboard;
using Headless.Jobs;

builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => { host.ViewPolicy = "JobsViewers"; host.OperatePolicy = "JobsOperators"; })
    .AddJobs(jobs => jobs.PayloadPolicy = "JobsPayloadReaders"));
```

A user must pass the view policy and `PayloadPolicy` to read arguments. For a user who passes only the view policy:

- **Payload reads.** `GET {base}/api/payload?module=jobs&kind=run&id={runId}` answers `403`. No other Jobs route, command answer, or stream change carries a stored request, for any user.
- **Run panel.** The **Arguments** tab reads `Needs payload permission`. It shows on every run, because the panel does not ask whether the run stored arguments.
- **Commands.** An operator without the payload permission can still duplicate a run, which copies its arguments on the server, and can replace an idle run's arguments without seeing the stored ones.
- **Session.** `GET {base}/api/auth/info` reports `canReadPayload: false` for the module.

An empty `PayloadPolicy` uses the module's view policy, so every viewer reads arguments. Basic, API key, and no-auth modes grant every permission, payloads included.

`PayloadPolicy` does not mask the other text a job writes. Every viewer reads a run's failure text, progress message, description, and business key, so keep personal data out of them.

**Verify:** sign in as a user who passes the view policy but not `PayloadPolicy`, open a run that stored arguments, and confirm its Arguments tab reads `Needs payload permission`; `GET {base}/api/payload?module=jobs&kind=run&id={runId}` answers `403`.

## Trace

The shell's trace page (`POST {base}/api/trace`) lists the module's runs that carry one correlation id, time jobs and cron occurrences, oldest first, at most `TraceLimit` of them, and sets `limited` when more existed.

- **Placement.** A run is keyed by its run id. A run's causation names its parent run when that run is on the trace, and otherwise the received message whose consumer scheduled it, so a job a consumer scheduled sits under that subscriber's generation.
- **Times.** A run that has started shows when it ran. Any other run shows when it is due. A chain step still waiting on its parent has no time yet: its `at` is `null`, it sorts last, and the page shows `Waiting on its parent`.
- **List link.** The answer links the `runs` list with `{ "correlationId": "<id>" }` as history state, so the id never sits in a URL.

**Verify:** `POST {base}/api/trace` with `{ "correlationId": "<run id>" }` for a root time job answers a `jobs` section with `stale: false` and that run's row.

## API

The module's routes live at `{base}/api/jobs`, JSON with camelCase names, enums as strings, and times as ISO 8601 text with an offset (`2027-01-10T07:00:00+00:00`). A route refuses bad input with the same `400` validation problem a command answers: `errors` names each refused field as the query or body spells it, with its messages (a chain step's field by its path, such as `children[0].function`), `rules` names the rule each field broke (`required`, `enum`, `minimum`, `maximum`, `maxLength`, `format`, `json`, or `invalid`), and `detail` repeats the first message. A malformed body is refused as the field `body` with the rule `json`, as a command's is. `POST time-jobs` and `POST cron-jobs` also refuse every field they do not know, with the rule `invalid`; `errors` names it in camel case and the message quotes it as sent, so a misspelled `scheduledAt` cannot start a job at once. A query value that does not parse as its type (a GUID, date, number, or boolean) is refused by ASP.NET Core before the module runs, with its own `400`.

| Route | Answer |
| --- | --- |
| `GET runs?kind=&function=&status=&cronJobId=&fingerprint=&from=&before=&actionable=&search=&sort=&direction=&limit=&after=` | `{ items, count, countCapped, nextCursor }`: one keyset page of runs. `count` and `countCapped` come with the first page only, the one read without `after`; a later page leaves both out, so keep the first page's count. `sort` is `scheduledAt` (the default), `function`, or `status`, each followed by id. `direction` is `ascending` or `descending`; it defaults to `descending` for `scheduledAt` and to `ascending` for the other keys. `search` is a literal, case-insensitive substring of the function, id, business key, or description, so `%` and `_` match themselves; payloads are never searched. `from` is inclusive and `before` exclusive; a value without an offset is read as UTC. `limit` goes up to 200 and the count is capped at 10,000. `after` takes `nextCursor`; a cursor sent with another sort, direction, filter, or search is refused as `after`, so read the first page again. Each run also carries `progressUpdatedAt` (absent until it reports progress), `retries`, and `retryDelaySeconds` |
| `POST runs/search` | The `GET runs` answer for the runs of one correlation id. The body is `{ correlationId, … }` with the list's query fields as body fields (`kind`, `function` and `status` as arrays, `cronJobId`, `fingerprint`, `from`, `before`, `actionable`, `search`, `sort`, `direction`, `limit`, `after`). `correlationId` matches exactly and by ordinal comparison. It travels only in the body, never in a URL, so `GET runs` takes no `correlationId`. A body with no `correlationId` answers `400` with rule `required`, one over 200 characters with rule `invalid`, and a body that is not a JSON search with `body` rule `json` |
| `GET runs/{id}` | `{ run, children }`, or `404` |
| `GET runs/{id}/attempts` | `{ items: [{ number, node, startedAt, endedAt, outcome, exceptionType, exceptionMessage, exceptionStack, failureFingerprint }] }`, or `404` |
| `GET cron-jobs?function=&fires=` | `{ items }`: every cron job with its plain reading and its `lastRun: { id, status, executedAt }`, the latest occurrence that started or ended, by due time (see [Dashboard reads](../jobs/custom-persistence.md#dashboard-reads)). `id` is the occurrence, which opens as a run; `executedAt` is left out while it is in progress; `lastRun` is left out for a cron job that never ran, and a paused one keeps its own. The list reads every last run in one store read. With `fires`, each active one also carries that many next fires (at most 50), as a Function page draws them on its strip |
| `GET cron-jobs/{id}?fires=` | one cron job with its `lastRun` and its next fires (default 5, at most 50; none while paused), or `404` |
| `GET cron-preview?expression=&timeZoneId=&count=&schedulePolicy=` | `{ timeZoneId, reading, nextFires, validationMessage, skipped }` for a draft schedule; with `schedulePolicy`, the fires it admits, the excluded ones under `skipped: [{ at, reason }]`, and `404` for an unknown policy |
| `GET schedule-policies`, `GET schedule-policies/{name}` | the policy list under `items`, or one policy (`404` when unknown): its calendar, `definedInCode`, the `cronJobs` naming it, and `referencingPolicyNames` |
| `GET functions` | `{ items: [{ name, contractVersion, priority, maxConcurrency, requestType, requestSchema, requestExample, cronExpression, claimedBy, succeeded, failed, running, waiting, lastExecutedAt, cronJobs }] }`, counts over 24 hours. `requestSchema` (JSON Schema 2020-12) and `requestExample` are left out for a function with no [request schema](../jobs/declaring.md#request-schema) |
| `GET nodes` | `{ items: [{ identity, state, role, claimedFunctions, isLocal, maxConcurrency, running, runningCapped, lastHeartbeatAt, lastHostException, lastHostExceptionAt, schedulerState, schedulerStateReason }] }`: live nodes; without node membership, this host. `isLocal` marks the node serving the request. `maxConcurrency` is the node's host limit, absent for a peer that publishes none. `running` counts its in-progress runs, capped at 10,000 with `runningCapped`. `lastHeartbeatAt` is the store-clock time of its latest accepted heartbeat, absent without membership (on Redis a node that left reports a backdated time). `lastHostException` and `lastHostExceptionAt` appear only on the serving node's row, in memory and lost on restart; a peer's exception is known only on that node. `schedulerState` is `Running`, `Stopped` (including a `JobsStartMode.Manual` host before start), or `Unknown` with `schedulerStateReason` when the node runs no scheduler (registered without background services), forwarding is off, the peer cannot be reached, or its answer cannot be read; the local node is read directly and each peer is asked over the signed `/peer/scheduler` endpoint |
| `GET signals/unmatched?limit=&after=` | `{ items: [{ id, signalName, occurrence, version, tenantId, receivedAt, expiresAt }], nextCursor, snapshotAt }`: active unmatched early signal replies keyset-paged newest first by `(ReceivedAt DESC, ScopeKey ASC, SignalName ASC, Occurrence ASC)` (default 50, max 200). `id` is a deterministic opaque hex digest so raw tenant, signal, and occurrence identifiers stay out of selection URLs. Payloads stay hidden. |
| `GET workflows?status=&limit=&after=` | `{ items, count, countCapped, nextCursor, snapshotAt }`: workflows keyset-paged newest first by `(CreatedAt DESC, Id DESC)` (default 50, max 200), optionally filtered by `JobWorkflowStatus` (for example `CompensationFailed`). Payloads stay hidden. |
| `GET workflows/{id}` | Workflow detail: status, `endReason` (`Failure`, `Cancellation`, `Deadline`, `MaxLateness`, or `SchedulePolicy`), `deadlineAt`, `revision`, forward/compensation step counts, `availableActions`, bounded `failedCompensationJobIds` (with `totalFailedCompensationCount` and `hasMoreFailedCompensations`), and `waivedCompensations`. Payloads stay hidden. |
| `GET workflows/{id}/compensations?failedOnly=&limit=&after=` | Keyset-paged compensation descriptors and linked undo job status for one workflow (default 50, max 200). Payloads stay hidden; undo run arguments remain gated by `PayloadPolicy` on `/api/payload`. |
| `GET workflows/{id}/events?afterRevision=&limit=` | Append-only workflow lifecycle events in ascending `revision` order (`{ items, nextAfterRevision, hasMore, snapshotAt }`, default 100, max 200). |
| `POST commands/jobs.resume-compensation`, `POST commands/jobs.skip-compensation`, `POST commands/jobs.resolve-workflow`, `POST commands/jobs.retry-workflow` | Shell commands behind `OperatePolicy`, host command enablement, and the dashboard operator log: body `{ ids: [workflowId], arguments: { expectedRevision, compensationJobId? }, reason, confirmed: true }`; binds the signed-in principal as `Actor`, refuses stale revisions or invalid states with `409` (no operator log entry), and preserves committed outcomes even if readback fails. `jobs.retry-workflow` resets only the failed frontier and its downstream subgraph on an eligible `Failed` workflow (`EndReason = Failure`, no rollback jobs, deadline absent or ahead) without extending the deadline. |
| `GET series/daily?from=&to=&zone=&kind=&cronJobId=` | `{ zone, from, to, asOf, exact, days: [{ date, start, end, counts }] }`: one bucket per local day from `from` to `to`, both required and inclusive (`yyyy-MM-dd`), at most 92 days, in the IANA `zone` (default: the scheduler zone). `start` and `end` are the day's UTC bounds, so a daylight-saving day is 23 or 25 hours long. Runs are placed by scheduled time, not by when they ended as the Overview figures count them, so a future day counts the time jobs and occurrences scheduled on it. `counts` names every status with its count, `0` included, and is `null` (written, never left out) for a day the store could not read; `exact` is `false` when any day is `null`, so show a share only when it is `true`. `kind` (`TimeJob` or `CronJobOccurrence`) and `cronJobId` narrow the runs. A missing date, `to` before `from`, more than 92 days, an unknown zone, or an unknown kind answers `400` |
| `POST time-jobs` | an operator action: `{ function, scheduledAt, timeZoneId, schedulePolicyName, violationAction, request, description, retries, retryDelaySeconds, children: [{ ..., runCondition }] }` answers `201 { id }`; a body without `scheduledAt` runs the job at once, a time without an offset is read in its own step's `timeZoneId`, else in the zone of the step above it, and at the root in the scheduler's zone; one a daylight-saving gap skips there, such as 02:30 on the night the clocks jump from 02:00 to 03:00, is refused at that step's `scheduledAt` with rule `invalid`. `function` is required and registered on this host in every step, `retries` is 0 to 100, each of `retryDelaySeconds` is zero or more and may have a fraction, and `request` is at most 65,536 characters and binds to the function's request type; an unknown `timeZoneId` is refused in the step that names it |
| `POST cron-jobs` | an operator action: `{ function, expression, timeZoneId, schedulePolicyName, request, description, retries, retryDelaySeconds }` answers `201 { id }`; each occurrence retries as a time job with the same fields does. It checks the fields a time job body checks, and refuses an `expression` that does not parse or never fires again as `expression` and a zone this host does not know as `timeZoneId` |

## Views

The package embeds the module's front end, so the Jobs tab's sidebar reaches these views:

| View | Shows | Acts |
| --- | --- | --- |
| Dashboard (`{base}/jobs`) | The stat strip (the Idle, Queued, and In progress counts the sidebar shows, then the Overview's succeeded share, failed runs, and late starts over 24 hours with their comparisons), the runs in progress with their reported progress and, in the card's caption, how many workers the live nodes have (`2 running · 14 workers`, said only while every live node published its max concurrency), the next fires of the active cron jobs, and the Jobs attention items, or that Jobs did not answer, with Retry, when its store failed or timed out; a count or figure it could not read shows `–` | `Cancel` per running run; `Add time job`; `Add recurring job` when no cron job exists |
| Runs (`runs`, each state at `runs?status=<JobStatus>`) | The stat strip, then one live list of time jobs and occurrences, titled by its state with its served count and one sentence on what the state holds, filtered in the URL by kind, function, status, failure fingerprint, and cron job, and by correlation id through history state (`{ "correlationId": "<id>" }`), which a link such as the trace page's `N+` hands it so the id never sits in the URL. The correlation filter shows as a chip to clear, survives Back, Forward, and every other change to the URL, and a link that puts `correlationId` in the URL opens the list unfiltered. One `Due` range with presets filters every list by when each run is due (its scheduled time), kept as `?range=24h` for a preset, which works out its window when the page opens so a shared link stays relative, or as `?from=2026-11-01&to=2026-11-04` days; a state list offers no range control and shows a range a link set as a chip to clear. The search (`?q=`, over function, id, business key, and description, never a payload) and the sort (`?sort=function&direction=descending`, the server's own names) are in the URL too, so a link or a reload shows the same list; a value the view cannot read falls back to no range or the newest-first order, and Clear filters keeps the status and the sort. The Failed list adds a chip per failure group, labelled by function with its count, and by the exception type of a loaded run of the group once there is one (`export.ledger · TimeoutException`), that filters by that function and its fingerprint, and reads each run by its reason: the exception's type without its namespace, then its message. Every list counts a run's attempts out of the ones it may take (`2 of 4`), blank for a run no node has picked up and for one that never ran: a skipped run, or one cancelled before a node picked it up. The `status` reads case-insensitively, and a value that names no status lists every run. The open run (`?open=<id>`) docks under the list: Overview (its fields in groups, and history from its attempts), Exception for a run that stored one (a failed run opens on it, with the whole stack), Arguments for a run that stored a payload, or the error with Retry when the read failed (`Needs payload permission` on every run for a user without the [payload permission](#payload-permission)), and Chain for a step or a run with steps after it, where a join adds its join policy and each branch of its group with its state (`2 of 3 ended`), and a branch names the join it feeds. Requeue keeps its label; the other actions are icons with tooltips. | `Requeue`, `Cancel`, and `Delete` on the open run and on the checked runs the server allows, each refused row tagged with its reason; over every matching run as an Operation; `Add time job` and `Add chain` open one form in the docked panel (`?create=time-job` or `?create=chain`), switched by `Single job | Chain` without losing what was typed, a chain's later steps beside the first with the step each runs after and its run condition. Each step's arguments are the [arguments form](#arguments-form) |
| Run page (`runs/{id}`) | The run panel as its own page | The same run actions |
| Recurring jobs and cron job page (`cron-jobs`, `cron-jobs/{id}`) | The stat strip, then each cron job's function, description, expression with its plain reading, last run, next run, or a `Paused` tag, and how its function's runs went in the last 24 hours (`6 succeeded · 2 failed`, the failed part opening the function's failed runs). Those counts cover every run of the function, not only this schedule's occurrences. The last run is the latest occurrence's status as a dot and a word, opening that run, then when it ended (`Succeeded · 12 min. ago`); one in progress shows its status alone, and a cron job that never ran shows a dash. A live change of a cron job carries no last run, so the list is read again when the view opens and once the occurrence changes that can move one settle. The open one (`?open=<id>`) docks under the list: Schedule (its fields beside the next five fires in its zone) and Occurrences (the last 24 hours as outcome bars per hour, then each occurrence newest first). The page is the same panel on its own. | `Run now`, `Pause` / `Resume`; `Add recurring job` opens its form in the docked panel (`?create=cron-job`), with the same [arguments form](#arguments-form); the expression and zone edit in place, showing the server's reading and next fires before they commit, and stay read-only for a cron job defined in code |
| Schedule policies and policy page (`schedule-policies`, `schedule-policies/{name}`) | Each policy's time zone, the number of cron jobs and policies that use it, and whether code declares it; its panel shows the calendar and what references it | Delete, disabled with the reason when code declares it or something references it |
| Functions and function page (`functions`, `functions/{name}`) | The stat strip, then each function's kind (`cron` with its declared expression, or `time`), request type, priority, running count over its concurrency limit, the live nodes whose run filter claims it (or a `no node runs it` tag), and its 24-hour counts, read again when the view opens and once run changes settle. The open one (`?open=<name>`) docks under the list: Overview (its contract version and facts, its request schema and example when the server offers them, where it runs, and the recurring jobs that fire it) and Runs (its latest runs). The page is the same panel on its own. | `Add time job`, `Add recurring job` |
| Unmatched signals (`signals/unmatched`) | Active early signal replies waiting for a workflow wait to claim them: signal name, occurrence, version, scope (tenant or System), received time, and expiry time. Payloads stay hidden; wait run panels on the Runs view likewise display signal name, occurrence, armed time, due time, and wait outcome without exposing payloads. | Read-only |
| Workflows (`workflows`, `workflows?status=CompensationFailed`, and `workflows/{id}`) | Workflows filtered by status (defaulting to `Needs repair` from the sidebar badge and Needs-you alert) with keyset `Load more` pagination, `Deadline` and `Cause` columns, in-place SSE row updates (`jobs.workflow`), and new-workflow arrival notices. The workflow panel shows Overview (status, cause, deadline, revision, step & undo counts), Compensations (with failed-only filter, undo job links, and pagination), Timeline (append-only events including `Deadline exceeded` and `Workflow retried`, with pagination), and Waivers (actor, reason, timestamp). Payloads stay hidden; undo jobs refuse individual cancel, edit, requeue, and delete. | `Resume compensation`, `Skip compensation`, `Resolve workflow`, and `Retry workflow` shell commands (with confirmation, target undo ID where required, required reason, optimistic revision check, and operator log audit; shown disabled with `Needs operate permission` for viewers) |
| Servers (`nodes`) | The stat strip, then each live node's role, liveness, scheduler state (`Running`, `Stopped`, or `Unknown` with its reason when the node runs no scheduler, a peer cannot be reached, or forwarding is off), busy workers against its max concurrency as a meter (`2 of 14 busy`; a node that published no max concurrency shows its running count alone), and the functions its run filter claims, read again when the view opens and every 15 seconds while live updates are not paused; the open one (`?open=<identity>`) docks under the list with the same facts, a note that stopping a scheduler lasts until the node's process restarts, and links to its functions | `Stop scheduler` / `Start scheduler` (with confirmation and reason, recorded in the operator log; disabled with the reason when the state is unknown or the user lacks operate permission) |

A run with a pending cancel reads `Cancelling…` until the job stops, and a run an action finished on reads `Requeuing…`, `Cancelling…`, or `Deleting…` until its change arrives. `T` on an open run, and `Open trace` beside its correlation id, open the shell's trace page at `{base}/trace#<id>`. A run with no correlation id shows `Not recorded`, and both are disabled with `No correlation id`. `G R` opens the runs list. The palette adds `Go to runs`, `Requeue failed runs`, `Add time job`, `Add chain`, and `Add cron job`, which opens `Add recurring job`. A viewer sees every action disabled with `Needs operate permission`.

### Arguments form

The add forms draw the chosen function's `requestSchema` as typed fields, each labelled by its path (`lines[0].sku`): a checkbox for a boolean, a list of values for an enum, add and remove buttons for an array, and a JSON text area for a dictionary. `Form | Raw JSON` switches between the fields and the JSON text they write, and `Fill example` loads `requestExample`. A function with no request type shows no arguments. A function with a request type and no schema, or a schema the form cannot draw (a recursive type, which uses `$ref`), takes raw JSON. The form stays in raw JSON while the text holds something it has no field for, such as an unknown member. Changing the function drops what the fields held and keeps typed raw JSON.

An optional boolean is `Not set`, `True`, or `False`, so a default declared in code still applies when it is not set. A number the browser cannot send exactly is refused, and a default of that size is left for the code to apply.

The form checks required fields and value types before it sends. The server still binds the arguments to the request type, and a refusal shows on the step its path names, such as `children[0].request`.

## Migrate from `MapHeadlessJobsDashboard`

The Jobs Vue dashboard, its SignalR live-update hub, and its endpoints under `/jobs/dashboard` are removed. The Jobs module replaces them inside the shell, with live changes over the shell's stream. To migrate a host:

1. Delete `AddDashboard(...)` from the `AddHeadlessJobs(...)` delegate, and delete `app.MapHeadlessJobsDashboard()`.
2. Add `AddJobs()` to `AddHeadlessDashboard(...)`, and map the shell with `app.MapHeadlessDashboard()` if the host does not already.
3. Move authentication to the shell: its `WithHostAuthentication`, `WithBasicAuth`, `WithApiKey`, or `WithNoAuth` call covers every module. For separate Jobs rights in host mode, set `ViewPolicy` and `OperatePolicy` on `JobsDashboardOptions`, and `PayloadPolicy` to limit who reads run arguments.
4. Point bookmarks and links at `{shell base}/jobs` (by default `/headless/jobs`), the Jobs Dashboard; the runs list is at `{shell base}/jobs/runs`. Nothing serves `/jobs/dashboard` any more.
5. Remove the `SetBasePath`, `SetBackendDomain`, `SetCorsOrigins`, `SetCorsPolicy`, and `ConfigureDashboardJsonOptions` settings: the shell is same-origin, serves every module under its own base path, and owns its JSON. Replace `SignOutHeadlessDashboardAsync("Headless.Jobs.Dashboard")` in the host's sign-out with `SignOutHeadlessDashboardAsync()`, which ends the shell's session.

```csharp
using Headless.Hosting;
using Headless.Jobs;

builder.Services.AddModule<MyApp.AppModule>();
builder.Services.AddHeadlessJobs();
builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => { host.ViewPolicy = "ops.view"; host.OperatePolicy = "ops.operate"; })
    .AddJobs());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapHeadlessDashboard();
```
