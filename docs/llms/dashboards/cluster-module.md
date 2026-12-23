---
domain: Dashboards
packages:
---

# Cluster module

> Part of [Dashboards](../dashboards.md). The Cluster module from `Headless.Cluster.Dashboard`: registration and host shapes, object kinds, commands, Needs you and counts, live changes, API routes, and views.

## Register the module

```bash
dotnet add package Headless.Cluster.Dashboard
```

`AddCluster()` adds the Cluster module under the id `cluster`, in the `Cluster` product tab. It shows two halves, and serves whichever the host registers: Coordination membership (`AddHeadlessCoordination(...)` with a provider) and the host's health checks (`AddHealthChecks()`). Both may be registered before or after `AddCluster()`: when health checks are registered anywhere in the host, `AddCluster()` resolves the health check monitor (`IHealthCheckMonitor`) automatically. Call `AddHeadlessHealthCheckMonitor(aliveTag)` explicitly only when you need a custom liveness tag.

```csharp
using Headless.Cluster;
using Headless.Coordination;

builder.Services.AddHeadlessCoordination(coordination => coordination.UsePostgreSql(connectionString));
builder.Services.AddHealthChecks();
builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => { host.ViewPolicy = "ops.view"; host.OperatePolicy = "ops.operate"; })
    .AddCluster());

app.MapHeadlessDashboard();
```

**Verify:** a signed-in viewer's `GET {base}/api/cluster/summary` answers `200`, with `coordination` set when Coordination is registered and `health.monitor: true` when the monitor is; a host with neither Coordination nor health checks fails to start with a message naming `AddHeadlessCoordination` and `AddHealthChecks`.

| Host shape | Cluster view | Health view | Commands |
| --- | --- | --- | --- |
| Coordination and health checks (in any order) | Live | Live | Allowed for operators |
| Coordination only | Live | `Health checks are not registered`, naming `AddHealthChecks()` | Disabled |
| Health checks only | `Coordination is not registered`, naming `AddHeadlessCoordination(...)` | Live | Allowed for operators |
| Neither | Startup fails | | |

A feature that registers its own health checks, such as Jobs or Messaging, adds them when its `AddHeadless…` call runs. Their checks still appear in the monitor regardless of registration order. Call `AddHeadlessHealthCheckMonitor(aliveTag)` explicitly when you use a liveness tag other than `live`.

| `ClusterDashboardOptions` member | Default | Description |
| --- | --- | --- |
| `ViewPolicy`, `OperatePolicy` | the shell's | As for every module. |
| `ChangePageSize` | 200 | The most node changes one live read returns, 1 to 1000. |

`AddCluster()` binds `Headless:Cluster:Dashboard` (`ClusterDashboardOptions.SectionPath`) when `IConfiguration` is registered, or uses defaults. `Headless.Cluster.Dashboard` ships a generated `ConfigurationSchema.json`; see [Configuration schemas and IDE completion](../utilities.md#configuration-schemas-and-ide-completion).

`AddCluster(Action<ClusterDashboardOptions>)`, `AddCluster(Action<ClusterDashboardOptions, IServiceProvider>)`, and `AddCluster(IConfiguration)` configure them.

## Object kinds and topics

`node` (an incarnation, by its `node@incarnation` identity), `check` (a health check, by its registration name), and `health` (the serving host, by its label, which only `cluster.probe-all` acts on). Stream topics are `cluster.node` and `cluster.check`. Changes carry no projection, so open views read the object again. The palette's id lookup resolves an exact identity, a bare node id (every incarnation of it in the snapshot), and a check name, case-insensitively.

## Commands

| Command | On | Does |
| --- | --- | --- |
| `cluster.probe` | `check` | Runs each named check. A row is `Done` with the check's status as its reason whatever that status is, or `Skipped` with `No check named '<id>'` |
| `cluster.probe-all` | `health` | Runs every check once. Its one row's reason is `<overall status> · <n> checks`. Send exactly one id, the serving host's label, `summary.host`. Any other id, or more than one, answers `409` naming the host that served the request, runs nothing, and writes no operator-log entry; `allowed` reports the command disabled for that id with the same reason. Behind a load balancer without session affinity, read `summary` again and retry |

Both need operate permission, ask for no confirmation or reason, and are written to the operator log. Without the monitor both are refused with `409` and the remedy, and the log gets no entry. Cancelling the request cancels the probe, which then records nothing.

## Attention and counts

A check whose latest result is `Degraded` (Warning) or `Unhealthy` (Critical) is one item in the shell's `Health checks` section, dated from the first result of its current run of that status. A `Suspected` (Warning) or `Dead` (Critical) node is one work item, dated from its last heartbeat. A relational store prunes a dead incarnation shortly after `DeadRetentionWindow`, but Redis keeps it for its known-node retention, so dead nodes stay in Needs you longer on Redis.

The sidebar counts are `nodes`, `Alive`, `Suspected`, and `Dead` from one snapshot read, and `checks`, `Degraded`, and `Unhealthy` from the checks' latest results. A half the host does not serve answers no key, so its entries read `–`. When the membership store does not answer, Needs you and the counts keep the health answers and name `coordination` as unavailable, and the node entries read `0+`, a lower bound, in the sidebar and the Nodes stat strip. A host that serves only Coordination has no health answer to keep, so its module reads as stale instead.

## Live changes

Each node reads the membership snapshot on the shell's change interval and compares it with the cursor, so a node's state, role, or metadata change, a new incarnation, and an incarnation that left the snapshot reach every node's open views within the interval plus a second. A heartbeat alone is not a change, and neither is the duty progress it carries; the Cluster view reads the nodes and the duties again every heartbeat interval (at least 5 seconds) while it is open, so both stay current. Health results live in each process: a probe's result goes out to the views on the node that ran it as soon as the probe completes.

Serve the dashboard from one replica, or with sticky sessions: the Health view, its counts, and its Needs you items describe whichever replica answered, and a read from another replica can show `Not probed yet` after a probe. `summary.host` and `health.host` name the replica, and the Health view shows it beside its count.

## API

The module's routes live at `{base}/api/cluster`, JSON with camelCase names and enums as strings. A field documented as possibly `null` is written as `null`. Durations are whole milliseconds in `…Milliseconds` fields. A bad `state` or `status` value answers `400` with rule `enum`.

| Route | Answer |
| --- | --- |
| `GET summary` | `{ host, coordination, health }`. `coordination` is `{ clusterName, providerName, role, localNode, heartbeatIntervalMilliseconds, suspicionThresholdMilliseconds, deadThresholdMilliseconds, deadRetentionWindowMilliseconds, selfFenceMarginMilliseconds, membershipHeartbeatEnabled }`, or `null` without Coordination. `health` is `{ registered: true, monitor }`, or `null` without health checks |
| `GET nodes?state=` | `{ items: [{ id, nodeId, incarnation, state, role, lastHeartbeatAt, isLocal, ownerTag, metadata }] }`, ordered by node id, then incarnation. `state` is `Alive`, `Suspected`, or `Dead`. Without Coordination every node route answers `404` naming `AddHeadlessCoordination` |
| `GET nodes/{id}` | `{ node, agreement: [{ key, isUnanimous, value, matches, compared, groups }], events }` for one incarnation: how many compared live nodes hold its value, how many were compared, and the groups that hold another value or lack the key. `404` when the identity is not in the snapshot |
| `GET duties` | `{ items: [{ name, holder, lastProgressNode, lastProgressAt, nodes: [{ id, state, isHolder, lastProgressAt }] }] }` for every [cluster duty](../coordination.md#cluster-duties) a node in the snapshot declares, ordered by name. `holder` is the node the election picks, or `null` while no `Alive` node declares the duty. `lastProgressNode` made the latest progress. Instants are on the membership store's clock. `nodes` holds every declaring node, dead ones included |
| `GET events` | `{ observer, clock: "local", items: [{ sequence, kind, node, observedAt, state, lastHeartbeatAt, isFirstObservation }] }`: this node's membership event log, newest first, stamped with this node's clock |
| `GET metadata-agreement` | `{ keys: [{ key, isUnanimous, groups: [{ value, nodes }] }] }` for every key an alive or suspected node carries, sorted. A `null` group value is the nodes that lack the key |
| `GET health` | `{ host, status, probedAt, totals: { healthy, degraded, unhealthy, notProbed }, liveness: { healthy, total }, slowest: { name, durationMilliseconds } }`. `status`, `probedAt`, and `slowest` are `null` before the first probe; `liveness` is `null` with no liveness check. Without health checks the health routes answer `404`; without the monitor, `409` naming `AddHeadlessHealthCheckMonitor()` |
| `GET health/checks?status=` | `{ items: [{ name, tags, failureStatus, timeoutMilliseconds, isLiveness, latest }] }`, ordered by name. `latest` is `{ status, durationMilliseconds, description, completedAt }`, or `null` before the check's first probe. `status` is `Healthy`, `Degraded`, `Unhealthy`, or `NotProbed` |
| `GET health/checks/{name}` | `{ check, results }` with up to 30 results, newest first; the name matches case-insensitively. `404` for an unknown name |

The health routes read recorded results only. No read runs a check: checks run only through the probe commands.

## Views

| View | Shows | Acts |
| --- | --- | --- |
| Cluster (`{base}/cluster`, each state at `?state=<state>`) | Alive, Suspected, and Dead counts and the heartbeat, suspicion, and dead thresholds; every incarnation with its role, state, and last heartbeat, the serving node tagged `This node`; every cluster duty with its state (`On the holder`, `Not the holder`, or `No alive node`), its holder, the node that last made progress on it, and when, whose row opens its holder; and the metadata keys whose values differ across live nodes. The open node (`?open=<id>`) docks under the list: Overview, Duties (each duty the node declares, as `Holder`, as `Standby`, or as its state when it is not alive, with the node's own last progress; left out for a node that declares none), Metadata (each key with how many live nodes match; a key that differs on every one of three or more nodes, such as a pod name, reads `Differs on every node`), and Events (this node's log for it, captioned with the observer and `local clock`; a death reads `Marked dead`, and only an incarnation that left the snapshot reads `Left the snapshot`). A node that left the store reads `This node is no longer in the membership store.` | None |
| Health (`health`, each status at `?status=<status>`) | Overall status, totals, liveness, and the slowest probe, with liveness and the slowest probe only once a result exists; every check with its tags, latest status (`Not probed` before its first probe), duration, last probe, and failure status. The header reads `N checks · probed <time>`, or `N checks · Not probed yet`, beside a `Host <host>` tag. The open check (`?open=<name>`) docks under the list: Overview and History (its recent results with a summary such as `Healthy for 22 probes, then Degraded for the last 8`) | `Probe all` in the header; `Probe now` on the open check. A viewer sees both disabled with `Needs operate permission` |

Read the duties this way:

- `Not the holder` marks a duty whose latest progress came from another node. A healthy cluster shows it after a start or a change of holder, until the holder runs once, which takes at most about one interval of the duty. If the mark stays past the duty's [takeover bound](../coordination.md#cluster-duties), the holder is stalled: look at its logs.
- The mark goes away when the other node leaves the membership store, so read the time too. A last progress older than the takeover bound means no node runs the duty, whatever its state says.
- A standby's progress is old by design, because it runs only when the holder does not. Judge a duty by its row in the Duties section, not by one standby's time.
- A node that never ran a duty publishes a starting age of at least one takeover window, so its first time is not a real run. The dashboard cannot tell the two apart.
- `No alive node` means every node that declared the duty is suspected or dead. Recover one, or start a host that runs the feature behind the duty.
- A host with `DisableMembershipHeartbeat()` runs every duty and publishes none, so it never appears here.

An open row that leaves the active filter stays in the panel, and its row stays with `No longer matches the filter` until the panel closes.
