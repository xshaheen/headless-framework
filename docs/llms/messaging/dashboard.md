---
domain: Messaging
packages: Messaging.Dashboard, Dashboard.Consul, Dashboard.K8s
---

# Messaging dashboard

> Part of [Messaging](../messaging.md). The Messaging module of the unified dashboard, and its Consul and Kubernetes node discovery.

## Headless.Messaging.Dashboard

The Messaging module of the unified dashboard. It shows published and received messages of the primary store and every additional outbox, with sidebar counts, Needs you items, Overview figures, id lookup, payloads, live changes, commands, and Operations.

Read [dashboards.md](../dashboards.md) for the shell, its authentication modes, and the production security boundary. [Messaging module](../dashboards/messaging-module.md) lists the module's options, object ids, count keys, commands, Operations, forwarding, and API.

### Setup

```bash
dotnet add package Headless.Messaging.Dashboard
```

Add the module to the shell beside `AddHeadlessMessaging(...)`. The order of the two calls does not matter. A host that calls `AddMessaging()` without `AddHeadlessMessaging(...)` fails to start with a message naming that call.

```csharp
using Headless.Dashboard;
using Headless.Messaging.Dashboard;

builder.Services.AddHeadlessMessaging(setup => setup.UsePostgreSql(builder.Configuration.GetConnectionString("Orders")!));
builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => { host.ViewPolicy = "MessagingViewers"; host.OperatePolicy = "MessagingOperators"; })
    .AddMessaging());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapHeadlessDashboard();
```

**Verify:** sign in as a user the view policy admits, open `{shell base}/messaging` (by default `/headless/messaging`), and confirm the module lists the `primary` store.

### Configuration

`AddMessaging()` and `AddMessagingStandalone()` bind `MessagingDashboardOptions` from `Headless:Messaging:Dashboard` (`MessagingDashboardOptions.SectionPath`), alongside the `Action<MessagingDashboardOptions>`, `Action<MessagingDashboardOptions, IServiceProvider>`, and `IConfiguration` overloads. `Headless.Messaging.Dashboard` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion under `Headless:Messaging:Dashboard`; see [Configuration schemas and IDE completion](../utilities.md#configuration-schemas-and-ide-completion). [Messaging module](../dashboards/messaging-module.md) lists every member: `ViewPolicy`, `OperatePolicy`, `PayloadPolicy`, `NodeName` (defaults to `Environment.MachineName` when `null`), `ChangeOverlapWindow`, `ChangePageSize`, `StoreTimeout`, `SearchTimeout`, `TraceLimit`, and `Forwarding`.

### Behavior

- **Embedded front end.** The package embeds the module's views and serves them through the shell at `{shell base}/messaging`. It needs no separate deployment.
- **Authentication comes from the shell.** The module has none of its own. The shell's mode (`WithHostAuthentication`, `WithBasicAuth`, `WithApiKey`, or `WithNoAuth`) covers it. In host mode, `MessagingDashboardOptions.ViewPolicy` and `OperatePolicy` narrow who may read the module and who may run its commands, and `PayloadPolicy` narrows who may read message headers and bodies. Empty view and operate policies inherit the shell's, and an empty `PayloadPolicy` inherits the module's view policy.
- **Every store.** The module reads the primary store, named `primary`, and every [additional outbox](storage.md#additional-outboxes) by its `AddOutbox(name)` name. A read across several stores names a store that does not answer within `StoreTimeout` instead of failing.
- **Other nodes.** With [forwarding](../dashboards/messaging-module.md#forwarding-to-other-nodes) and a discovery provider, each read and command can name another node, which serves its own rows. [Headless.Dashboard.Consul](#headlessdashboardconsul), `Headless.Dashboard.Coordination` (`UseCoordinationDiscovery`), and [Headless.Dashboard.K8s](#headlessdashboardk8s) supply discovery. `AddMessagingStandalone(...)` adds the module to a dashboard-only host with no stores of its own; see [Dashboard-only host](../dashboards/messaging-module.md#dashboard-only-host).
- **Live changes.** Each node reads its stores' changed rows on a poll and publishes them over the shell's live stream, so open views update without reloading.
- **Real-time throughput** reports `null`, not `0`, for every second the node did not measure, such as the seconds before it started.
- **Commands** re-send, re-execute, and delete message records through the [operator APIs](operations.md#operator-apis), so in host mode they need the operate policy. A command records its operator from the shell's signed-in user: the name, then the `NameIdentifier` or `sub` claim.

### Payload permission

A stored message holds its whole envelope, headers and body, which often carry personal data. Set `PayloadPolicy` when some users may watch and operate the module but may not read what messages say:

```csharp
using Headless.Dashboard;
using Headless.Messaging.Dashboard;

builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => { host.ViewPolicy = "MessagingViewers"; host.OperatePolicy = "MessagingOperators"; })
    .AddMessaging(messaging => messaging.PayloadPolicy = "MessagingPayloadReaders"));
```

A user must pass the view policy and `PayloadPolicy` to read payloads. For a user who passes only the view policy:

- **Detail.** `GET messages/{kind}/{id}` answers the row with `headers` empty, `content` empty, and `payloadWithheld: true`. It still serves `correlationId` and `exceptionInfo`, so the user can open the trace and read the failure. The panel's Headers and Body tabs read `Needs payload permission`.
- **Content search.** A search body with `content` answers `403` with `Needs payload permission: a content search reads stored message bodies. Search by correlation id instead.` A correlation id search still works. The list hides the content search box.
- **Operations.** A confirm whose filter has `content` answers `400` on `filter` with `Needs payload permission`, even for an operator, and a chunk of such an Operation answers `400` with the same reason.
- **Payload reads.** `GET {base}/api/payload` for a message answers `403`.
- **Session.** `GET {base}/api/auth/info` reports `canReadPayload: false` for the module.
- **Other nodes.** The serving node decides the permission and enforces it on every read it relays to another node. In key mode, upgrade every node together, because a node on an older build refuses a call that carries the payload permission.

An empty `PayloadPolicy` uses the module's view policy, so every viewer reads payloads, as before. Basic, API key, and no-auth modes grant every permission, payloads included.

`PayloadPolicy` does not mask the failure text. `exceptionInfo` is stored masked only when the host calls `AddHeadlessRedaction()`; without it, every viewer reads the failure text as thrown, and it can quote a value from the body. See [Personal data](storage.md#personal-data) for retention, database encryption, and payload minimization.

**Verify:** sign in as a user who passes the view policy but not `PayloadPolicy`, open a message, and confirm the Headers and Body tabs read `Needs payload permission`; a `POST {base}/api/messaging/published/search` with `{ "content": "x" }` answers `403`.

### Claimed messages

A message whose body the [claim check](claim-check.md#headlessmessagingclaimcheck) stored in blob storage keeps only a reference in its row. The module shows it this way:

- **Overview.** Every user who may open the message sees a **Claim check** group: the body's location, its size, and whether the blob exists. The reference is not the body, so a user without the payload permission sees it too. The blob state reads `Stored`, `Blob no longer exists`, or `Could not check` when the node has no claim check or the store did not answer within 1 second.
- **Body.** The tab never shows the stored placeholder. A user with the payload permission presses **Show body**, which reads the body from the store, verifies its length and SHA-256, and shows it as an inline body. A gone blob reads `Blob no longer exists`. A body the node cannot read now (no claim check on this node, another container, or a store error) reads `This node could not read the body from the claim-check store` with **Retry**, and the Overview's blob state stays as it was read. A body over `Forwarding.MaxResponseBytes` (4 MiB by default) reads `Body too large to show` with its size, and the module does not read it.
- **Search.** A `content` search never matches text inside a claimed body.

**Verify:** open a claimed message and confirm the **Claim check** group reads `Stored`; delete its blob and confirm the group and the Body tab read `Blob no longer exists`.

### Security

- The module shows every stored payload in full to anyone who passes `PayloadPolicy`, which is the view policy unless you set it. This is one reason a payload must never carry a secret; see [Agent Rules](../messaging.md#agent-rules). Give payload access only to users who may read what messages say.
- Treat `WithNoAuth()` as development-only unless trusted network controls isolate the dashboard.

To move from the removed `MapHeadlessMessagingDashboard`, follow [Migrate from MapHeadlessMessagingDashboard](../dashboards/messaging-module.md#migrate-from-mapheadlessmessagingdashboard).

## Headless.Dashboard.Consul

Consul node discovery for the Messaging module. Each node registers itself in Consul, and the module lists every catalog service tagged `messaging` as a node it can [forward](../dashboards/messaging-module.md#forwarding-to-other-nodes) to.

### Setup

```bash
dotnet add package Headless.Dashboard.Consul
```

```csharp
using Headless.Dashboard;

services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication()
    .UseConsulDiscovery(options =>
    {
        options.DiscoveryServerHostName = "consul";
        options.CurrentNodeHostName = "orders-api";
        options.CurrentNodePort = 8080;
        options.NodeName = "orders-api";
    }));
```

`UseConsulDiscovery(...)` is an extension on `HeadlessDashboardSetupBuilder` in the `Headless.Dashboard.Consul` namespace.

**Verify:** the service named by `NodeName` appears in the Consul catalog with a passing TCP check, and the Messaging module lists it as a node. A failed registration is only logged, so check the Consul catalog, not the host start.

### Configuration

`ConsulDiscoveryOptions`:

| Option | Default | Meaning |
| --- | --- | --- |
| `DiscoveryServerHostName`, `DiscoveryServerPort` | `localhost`, `8500` | The Consul agent HTTP API |
| `CurrentNodeHostName`, `CurrentNodePort` | `localhost`, `5000` | The address this node registers |
| `NodeName` | none | The service name this node registers under, and the name forwarding uses to recognize this node. Set it: Consul rejects a registration without a service name, and the failure is only logged |
| `NodeId` | `null` | Optional service ID. Consul uses `NodeName` when it is `null` |
| `Scheme` | `http` | The scheme the module calls discovered nodes over. Dashboard forwarding refuses an `http` node unless `AllowInsecurePeers` is set ([Forwarding to other nodes](../dashboards/messaging-module.md#forwarding-to-other-nodes)) |
| `CustomTags` | none | Extra tags merged with the built-in `Headless`, `Messaging`, `Client`, and `Dashboard` tags |

### Behavior

- At startup, the node registers in Consul with a TCP health check on `CurrentNodeHostName:CurrentNodePort` (bracketing IPv6 hosts) every 10 seconds, and deregistration after 30 seconds critical.
- Consul addresses nodes by service name alone, with no namespace. When a service registers with an empty `ServiceAddress`, discovery falls back to the Consul node's `Address`, and IPv6 hosts are bracketed automatically. Forwarding resolves a node by name through Consul and never forwards to this node's own `NodeName`.
- A discovery failure is logged and returns no nodes. Caller cancellation propagates.

## Headless.Dashboard.K8s

Kubernetes Service discovery for the Messaging module, restricted to one namespace.

### Setup

```bash
dotnet add package Headless.Dashboard.K8s
```

```csharp
using Headless.Dashboard;

services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication()
    .UseK8sDiscovery());
```

Grant the pod's service account RBAC permission to read Services in the configured namespace.

**Verify:** a Service labeled `headless.messaging.visibility: show` in the namespace appears as a node in the Messaging module. A missing RBAC grant or an unconfigured namespace shows no nodes.

### Configuration

`K8sDiscoveryOptions`, set through `UseK8sDiscovery(...)`:

| Option | Default | Meaning |
| --- | --- | --- |
| `K8sClientConfig` | `KubernetesClientConfiguration.BuildDefaultConfig()` | The client configuration used to query the cluster. Its namespace is the only namespace eligible for discovery and forwarding. Discovery fails closed when no namespace is configured. Set it in code through `UseK8sDiscovery(Action<...>)`: neither `UseK8sDiscovery()` nor `UseK8sDiscovery(IConfiguration)` binds it from configuration |
| `ShowOnlyExplicitVisibleNodes` | `true` | Lists only Services labeled `headless.messaging.visibility:show`. Set `false` to list every Service |
| `Scheme` | `http` | The scheme (`http` or `https`) each discovered Service is called at. Forwarding refuses an `http` node unless `AllowInsecurePeers` is set, so a deployment that forwards serves the dashboard over HTTPS inside the cluster and sets `https` |

A dashboard-only host that shows the Services Kubernetes lists uses `AddHeadlessDashboard(d => d.AddMessagingStandalone(messaging => ..., k8s => ...))`; see [Dashboard-only host](../dashboards/messaging-module.md#dashboard-only-host).

### Behavior

- Each call queries the Kubernetes API for Services in the configured namespace.
- Set every pod's `MessagingDashboardOptions.NodeName` to the Kubernetes Service's name: in key mode, a pod refuses a forwarded call whose `X-Headless-Forwarded-To` name does not match its own (`wrong-node`).
- A forwarded call names the Service, never a client-composed endpoint. Forwarding resolves that name against the Services discovered in the configured namespace (reusing each discovery answer for 3 seconds) and applies the visibility and port-label rules before forwarding, so a hidden, cross-namespace, or missing Service is refused.
