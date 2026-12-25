---
domain: Notifications
packages: Notifications.Abstractions, Notifications, Notifications.InMemory, Notifications.PostgreSql, Notifications.SqlServer, Notifications.AspNetCore, Notifications.Dashboard, Notifications.Testing
---

# Notifications

> At-most-once notification dispatch layer over Email, SMS, and Push: a fenced send ledger (`notification_sends`), atomic outbox fan-out through `unit.Notifications`, channel-choice policy with three-state preference merge, send-time template rendering, recurring abandonment sweep, monotonic delivery-status callbacks, and ledger inspection.

## Orientation

Install `Headless.Notifications.Abstractions` in domain and application libraries. At the composition root, install `Headless.Notifications` plus one send-ledger storage provider (`Headless.Notifications.PostgreSql`, `Headless.Notifications.SqlServer`, or `Headless.Notifications.InMemory` for tests and local development), and optionally `Headless.Notifications.AspNetCore` for HTTP webhook endpoints and `Headless.Notifications.Testing` in test projects.

| Need | Package | Call |
| --- | --- | --- |
| Contracts, `unit.Notifications`, policy, renderer, callback contracts | `Headless.Notifications.Abstractions` | — |
| Runtime, Messaging consumer, Jobs sweep, built-in Email/SMS/Push senders | `Headless.Notifications` | `AddHeadlessNotifications(...)` |
| PostgreSQL send ledger | `Headless.Notifications.PostgreSql` | `setup.UsePostgreSql(...)` |
| SQL Server send ledger | `Headless.Notifications.SqlServer` | `setup.UseSqlServer(...)` |
| In-memory send ledger (dev/tests only) | `Headless.Notifications.InMemory` | `setup.UseInMemory()` |
| ASP.NET Core Minimal API and MVC webhook helpers | `Headless.Notifications.AspNetCore` | `app.MapNotificationCallback(...)` / `this.ProcessNotificationCallbackAsync(...)` |
| Unified dashboard module (read-only ledger inspection UI and API) | `Headless.Notifications.Dashboard` | `dashboard.AddNotifications(...)` |
| Test harness and assertions | `Headless.Notifications.Testing` | `services.AddNotificationTestHarness()` |

```csharp
builder.Services.AddHeadlessNotifications(setup =>
{
    setup.UsePostgreSql(); // uses AddPostgreSqlSql(), or pass a connection string / configuration section
    setup.UseRenderer<AppNotificationRenderer>();
    setup.UsePreferenceProvider<AppNotificationPreferenceProvider>();
    setup.UseRecipientLocaleResolver<AppRecipientLocaleResolver>();
    setup.AddWebhookVerifier<TwilioSmsWebhookVerifier>();
});
```

Dispatch inside your business transaction with `unit.Notifications` so ledger rows (`Pending` and `Denied`) and outbox fan-out messages commit or roll back atomically with your domain writes:

```csharp
await unitOfWorkFactory.RunAsync(db, async (unit, ct) =>
{
    db.Orders.Add(order);
    await db.SaveChangesAsync(ct);

    await unit.Notifications.DispatchAsync(
        new NotificationRequest
        {
            EventId = $"order-shipped:{order.Id}",
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            Recipients =
            [
                new NotificationRecipient
                {
                    Kind = "user",
                    Id = order.CustomerId.ToString(),
                    Email = order.CustomerEmail,
                },
            ],
            Parameters = new { order.Id, order.TrackingNumber },
        },
        ct
    );
}, ct);
```

For standalone dispatch outside a business transaction, inject `INotificationDispatcher` and call `DispatchAsync`.

**Verify:** on PostgreSQL or SQL Server, `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for `<Provider>/headless/Notifications`, and `dotnet MyApp.dll describe` lists the `headless.notifications.dispatch` Messaging consumer and the `headless.notifications.sweep` Jobs recurring job. In tests, register `UseInMemory()` and `AddNotificationTestHarness()`, dispatch a request, and assert with `NotificationTestHarness.WasDispatched(...)` and `GetLedgerRecordAsync(...)`.

## Agent Rules

- **Supply a stable business `EventId` on every `NotificationRequest`.** The ledger deduplicates on `(tenant_id, event_id, channel, recipient_kind, recipient_id)`. A fresh `Guid.NewGuid()` per retry defeats deduplication.
- **Pick the receiver for atomicity.** Call `unit.Notifications.DispatchAsync(...)` inside a unit of work so ledger rows and Messaging outbox rows commit or roll back with your business writes. Injected `INotificationDispatcher` commits autonomously and never joins a caller's unit.
- **Never retry an `Unknown` send automatically.** A timeout, mid-flight cancellation, or worker crash after the provider call started transitions the row to `NotificationSendStatus.Unknown`. Because the request may have reached the provider, neither the consumer nor the sweep ever resends it automatically.
- **Never put secrets in `NotificationRequest.Parameters`.** Parameters serialize into the Messaging outbox message (`headless.notifications.dispatch`). For OTPs or reset links, pass a reference and generate or resolve the secret inside `INotificationRenderer.RenderAsync` at send time.
- **Register one storage provider per host.** Call `AddHeadlessNotifications` once with exactly one of `UseInMemory`, `UsePostgreSql`, or `UseSqlServer`. Calling it twice or with zero or several providers throws `InvalidOperationException`.
- **Keep channel policy, consent rules, and templates in your application.** Implement `INotificationPreferenceProvider` (for the built-in three-state merge + `IsCritical` bypass) or replace `INotificationChannelPolicy` for custom consent/matrix rules, and implement `INotificationRenderer` for send-time rendering.
- **Verify every webhook signature.** Register an `INotificationWebhookVerifier` per `(provider, channel)` that validates the cryptographic signature over `NotificationCallbackRequest.RawBody`, `Headers`, and `RawQueryString` before returning events. Callbacks without a registered verifier return `UnknownProvider` (HTTP 404).
- **Provision schema and seed jobs before serving traffic.** Run `resources provision` to create the ledger table and indexes, and `seed` (or `deploy`) to register the `headless.notifications.sweep` recurring job.

## Core Concepts

### Send ledger and fencing

Each `(tenant_id, event_id, channel, recipient_kind, recipient_id)` maps to at most one row in `notification_sends` (PostgreSQL) or `NotificationSends` (SQL Server), enforced by a unique index. Dispatch inserts `Pending` (for allowed channels) or `Denied` (with `denial_reason`) before any provider call. Duplicates return `NotificationDispatchOutcome.Duplicate` without inserting a second row or enqueuing a second message.

Mutual exclusion across workers uses `FencedRows` (`LeaseTakeover.AfterSweep`) in five lease columns on the ledger row rather than holding a database connection or advisory lock across external provider I/O:

1. The consumer claims the row with a generation and lease expiry, commits, and releases the DB connection before calling the provider.
2. Concurrent redeliveries see `Held` (live lease) or `Expired` (worker died mid-call) and never take over or resend.
3. Outcome writes (`Sent`, `Failed`, `Unknown` via `SettleAsync`; `Retrying` via `ReleaseAsync`) are generation-fenced atomic statements.

### Outcome states and failure classification

| `NotificationSendStatus` | Meaning | Retried automatically? |
| --- | --- | --- |
| `Pending` | Committed before the provider call; awaiting execution | Claimed by consumer; swept if abandoned |
| `Sent` | Provider accepted the message (`ProviderMessageId` recorded when returned) | No |
| `Retrying` | Explicit pre-send transient or rate-limited failure within `MaxAttempts` | Yes (Messaging failure policy) |
| `Failed` | Permanent rejection (`InvalidRecipient`, `InvalidToken`/`Unregistered`, `AuthFailure`, `Configuration`, `MessageRejected`, `InvalidPayload`), exhausted retries, expired before send, or unclaimed row swept past `AbandonmentTimeout` | No |
| `Unknown` | Ambiguous failure after the send started (timeout, mid-flight cancellation, unclassified transport error, or expired active lease swept) | Never |
| `Denied` | Channel policy denied the channel at dispatch time (`DenialReason` recorded) | No |

`NotificationFailureClassifier` maps `EmailFailureKind`, `SmsFailureKind`, and `PushFailureKind` onto these outcomes. Any unknown or future enum value degrades safely to `Unknown`.

### Channel policy, preference merge, and recipient locale

Channel policy runs at dispatch time: denied channels write a `Denied` row with their `DenialReason` and enqueue nothing; allowed channels write a `Pending` row and enqueue one `NotificationDispatchMessage`.

The default policy merges three-state preferences (`NotificationPreferenceState.Unset`, `On`, `Off`) via `NotificationPreferenceMerger.IsChannelEnabled` in precedence order: `UserNotificationType` -> `UserGlobal` -> `SystemDefault` -> `DefaultEnabled`. When `NotificationRequest.IsCritical` is `true`, both user preference layers are skipped. Built-in channels (`email`, `sms`, `push`) also verify that the corresponding recipient destination (`Email`, `Phone`, `PushToken`) is present and otherwise deny with `"missing_destination"`.

Recipient locale resolves in the same dispatch-time seam through the shared `IRecipientLocaleResolver` (`Headless.Context.Abstractions`) with precedence: `NotificationRequest.Locale` -> `NotificationRecipient.Locale` -> `IRecipientLocaleResolver.ResolveAsync` -> ambient consumer culture -> `NotificationsOptions.DefaultLocale`. The resolved BCP-47 tag is persisted on `notification_sends.locale` (filterable via `NotificationLedgerQuery.Locale`), carried on `NotificationDispatchMessage`, and applied around `INotificationRenderer.RenderAsync` through `CultureHelper.Use(...)` so recipient language beats the publisher's ambient culture. Use `PreferredLocale.ToCultureInfo()` (`Headless.Context`) when your store persists `PreferredLocale`.

### Abandonment sweep

`NotificationAbandonmentSweepJob` (`headless.notifications.sweep`, default cron `0 * * * * *`, `OnOverlap = CronOverlapPolicy.Skip`) calls `INotificationAbandonmentSweeper.SweepAsync` in two guarded phases:

1. **Expired active leases:** `FencedRows.AbandonExpiredAsync` transitions expired `Active` leases to `Abandoned` and sets `send_status = Unknown` (the worker died while a provider call may have been in flight).
2. **Abandoned idle rows:** unclaimed `Pending` or `Retrying` rows past `AbandonmentTimeout` or `ExpiresAt` transition to `Failed`.

### Delivery-status callbacks

`INotificationCallbackProcessor.ProcessAsync` looks up the `INotificationWebhookVerifier` for `(provider, channel)`, verifies the signature, correlates each event by `CallbackToken` (preferred, globally unique) or `(tenant_id, channel, provider_message_id)`, binds `provider_message_id` idempotently when absent (never failing on repeated binds), and advances `NotificationDeliveryStatus` strictly forward (`None < Queued < Sent < Delivered < Opened < Clicked < Failed < Bounced < Complained`). Repeated or out-of-order callbacks return `AlreadyAtOrBeyond` (HTTP 200).

`NotificationsOptions.CallbackTokenQueryParameter` names the query parameter for the sender and the receiver: the sender appends the token to `CallbackBaseUrl` under that name, and the default processor reads it back. The processor takes the first non-blank token in this order and sets it as `NotificationCallbackRequest.CallbackToken` before it calls the verifier:

1. The `CallbackToken` already on the request. The HTTP endpoints set it from the `callbackToken` argument (MVC only), then from the route value that `NotificationCallbackEndpointOptions.TokenRouteParameter` names.
2. The `QueryParameters` entry with the configured name, ignoring case. The HTTP endpoints join the values of a repeated parameter with commas, also when the names differ only in case, so a callback URL must carry the parameter once. If you call `ProcessAsync` yourself with both spellings as separate entries, a non-blank exact match wins.

When every source is blank, the verifier receives a `null` `CallbackToken`. The token is untrusted until your verifier decides that the signature covers it. If you register your own `INotificationCallbackProcessor`, it receives no query token in `CallbackToken` and must read `QueryParameters` itself.

Links already sent keep the parameter name they were written with. After you change `CallbackTokenQueryParameter`, a callback to an older link no longer fills `CallbackToken`. A verifier that only copies that value then finds the send only through a `ProviderMessageId` that the send already stores.

### Ledger inspection

Inject `INotificationLedgerInspector` for operator views, admin endpoints, and tests: `GetByIdAsync`, `GetByKeyAsync`, keyset-paged `ListAsync` (newest first, up to 500 per page), and per-status `CountAsync`. Reads run lock-free (`READPAST` on SQL Server) and never block writers. To expose a ready-made operator screen under `Headless.Dashboard`, install `Headless.Notifications.Dashboard` and call `dashboard.AddNotifications()`; see [Headless.Notifications.Dashboard](#headlessnotificationsdashboard).

---

## Headless.Notifications.Abstractions

Contracts for dispatching notifications, channel policies, preference merging, send-time rendering, custom channel senders, webhook verification, and ledger inspection.

### Setup

```bash
dotnet add package Headless.Notifications.Abstractions
```

**Verify:** libraries targeting only `Headless.Notifications.Abstractions` compile without referencing any storage provider, Messaging runtime, or Jobs runtime.

---

## Headless.Notifications

Core runtime, `AddHeadlessNotifications`, Messaging consumer (`headless.notifications.dispatch`), Jobs sweep (`headless.notifications.sweep`), built-in Email/SMS/Push channel senders, and shared relational ledger store.

### Setup

```bash
dotnet add package Headless.Notifications
```

```csharp
builder.Services.AddHeadlessNotifications(setup =>
{
    setup.UseInMemory();
    setup.Configure(options =>
    {
        options.SendLeaseDuration = TimeSpan.FromMinutes(2);
        options.AbandonmentTimeout = TimeSpan.FromHours(1);
        options.MaxAttempts = 5;
        options.SweepBatchSize = 100;
        options.CallbackBaseUrl = "https://api.example.com/webhooks/notifications/sms/twilio";
    });
    setup.UseRenderer<AppNotificationRenderer>();
});
```

Application hooks registered through `UseRenderer<T>()`, `UseChannelPolicy<T>()`, `UsePreferenceProvider<T>()`, `UseRecipientLocaleResolver<T>()`, `AddChannelSender<T>()`, and `AddWebhookVerifier<T>()` default to `Scoped` lifetime and are resolved per dispatch/send/callback scope, so they can inject a scoped `DbContext` safely under `ValidateScopes = true`.

**Verify:** invalid `NotificationsOptions` (non-positive durations, `MaxAttempts` outside 1..20, invalid `CallbackBaseUrl`, blank `CallbackTokenQueryParameter`) fail host start with `OptionsValidationException`.

### Configuration

| `NotificationsOptions` | Default | Range / Rules |
| --- | --- | --- |
| `SendLeaseDuration` | 2 minutes | `(0, 1 hour]` |
| `AbandonmentTimeout` | 1 hour | `(0, 30 days]` |
| `MaxAttempts` | `5` | `1..20` |
| `SweepBatchSize` | `100` | `1..1000` |
| `GenerateCallbackTokens` | `true` | Generates 192-bit URL-safe random token per enqueued send |
| `CallbackBaseUrl` | `null` | Absolute HTTP/HTTPS URI with no userinfo or fragment |
| `CallbackTokenQueryParameter` | `"token"` | Query parameter that carries the callback token, for the link and for the endpoint. Non-blank, max 64 chars, also without `CallbackBaseUrl` |
| `LeaseHolder` | `"{MachineName}/{ProcessId}"` | Optional, non-blank, max 200 chars |
| `DefaultLocale` | `null` | Optional fallback BCP-47 culture code used when neither request, recipient, resolver, nor ambient culture specifies a locale |

---

## Headless.Notifications.InMemory

In-process send-ledger provider backed by `TimeProvider` and `RowLeaseRules`. Development and tests only.

### Setup

```bash
dotnet add package Headless.Notifications.InMemory
```

```csharp
builder.Services.AddHeadlessNotifications(setup => setup.UseInMemory());
```

**Verify:** `INotificationLedgerInspector` resolves and returns rows written by `INotificationDispatcher` or resource-less `unit.Notifications`. Enlisting over a relational unit of work throws `InvalidOperationException`.

---

## Headless.Notifications.PostgreSql

PostgreSQL send-ledger provider (`notification_sends` table and `notification_send_generations` sequence).

### Setup

```bash
dotnet add package Headless.Notifications.PostgreSql
```

```csharp
builder.Services.AddHeadlessNotifications(setup =>
{
    setup.UsePostgreSql(builder.Configuration.GetSection("Notifications:PostgreSql"));
    setup.ConfigureStorage(storage => storage.Schema = "headless");
});
```

`UsePostgreSql` accepts no arguments (uses `AddPostgreSqlSql`), a connection string, `IConfiguration`, `Action<PostgreSqlNotificationsOptions>`, or `Action<PostgreSqlNotificationsOptions, IServiceProvider>`.

**Verify:** `resources provision -k Schema` reports `Ok` for `PostgreSql/headless/Notifications`; a host started before provisioning fails its startup schema check naming that resource.

---

## Headless.Notifications.SqlServer

SQL Server send-ledger provider (`NotificationSends` table and `NotificationSendGenerations` sequence).

### Setup

```bash
dotnet add package Headless.Notifications.SqlServer
```

```csharp
builder.Services.AddHeadlessNotifications(setup =>
{
    setup.UseSqlServer(builder.Configuration.GetSection("Notifications:SqlServer"));
    setup.ConfigureStorage(storage => storage.Schema = "headless");
});
```

`UseSqlServer` accepts no arguments (uses `AddSqlServerSql`), a connection string, `IConfiguration`, `Action<SqlServerNotificationsOptions>`, or `Action<SqlServerNotificationsOptions, IServiceProvider>`.

**Verify:** `resources provision -k Schema` reports `Ok` for `SqlServer/headless/Notifications`; a host started before provisioning fails its startup schema check naming that resource.

---

## Headless.Notifications.AspNetCore

Minimal API and MVC helpers for delivery-status webhooks with bounded raw-body capture (`MaxBodyBytes`, default 256 KiB; returns HTTP 413 when exceeded) and automatic `application/x-www-form-urlencoded` parsing without mutating raw bytes.

### Setup

```bash
dotnet add package Headless.Notifications.AspNetCore
```

Minimal API:

```csharp
app.MapNotificationCallback("/webhooks/notifications/{channel}/{provider}");
// Or bind a fixed channel and provider:
app.MapNotificationCallback("/webhooks/twilio/sms", NotificationChannels.Sms, "twilio");
```

MVC controller:

```csharp
[ApiController]
[Route("webhooks/twilio")]
public sealed class TwilioWebhookController : ControllerBase
{
    [HttpPost("sms")]
    [NotificationCallbackRawBody]
    public Task<IActionResult> ReceiveStatusAsync(CancellationToken ct) =>
        this.ProcessNotificationCallbackAsync(NotificationChannels.Sms, "twilio", cancellationToken: ct);
}
```

Apply `[NotificationCallbackRawBody]` on MVC webhook actions so MVC's form value providers do not consume `Request.Body` ahead of `MaxBodyBytes` enforcement and raw-byte signature verification. The endpoint has no option for the token's query parameter: set `NotificationsOptions.CallbackTokenQueryParameter`, which applies to every callback endpoint of the host. Verifiers must explicitly set `CallbackToken` (and any authenticated `TenantId`) on each returned `NotificationCallbackEvent`; unsigned query tokens or headers are never copied automatically onto body-signed events.

Status mapping: `Applied` / `AlreadyAtOrBeyond` -> `200`, `InvalidSignature` -> `401`, `MalformedPayload` -> `400`, `UnknownProvider` -> `404`, `NotFound` -> `NotFoundStatusCode` (default `404`), oversized body -> `413`.

**Verify:** POST a signed webhook to the mapped route and assert HTTP `200` and the updated `DeliveryStatus` in `INotificationLedgerInspector`; POST with an invalid signature and assert HTTP `401`.

---

## Headless.Notifications.Dashboard

Unified dashboard module (`notifications`, in the Platform product) providing a read-only operator view and HTTP API over `INotificationLedgerInspector`.

### Setup

```bash
dotnet add package Headless.Notifications.Dashboard
```

```csharp
using Headless.Dashboard;
using Headless.Notifications;

builder.Services.AddHeadlessNotifications(setup =>
{
    setup.UsePostgreSql(builder.Configuration.GetConnectionString("App")!);
});
builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => host.ViewPolicy = "ops.view")
    .AddNotifications());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapHeadlessDashboard();
```

`AddNotifications()` requires `INotificationLedgerInspector` (registered by `AddHeadlessNotifications(...)` with a storage provider) and fails startup if missing. It never exposes `CallbackToken` and declares no write or retry commands. See [Notifications module](dashboards/notifications-module.md) for the full endpoint contract, options, and filter parameters.

**Verify:** `GET /headless/api/notifications/counts` returns `200` with per-status counts matching `INotificationLedgerInspector.CountAsync`, and the Platform tab's sidebar shows Notifications with the total sends count.

---

## Headless.Notifications.Testing

Test harness for asserting per-recipient, per-channel dispatches and send-ledger state transitions.

### Setup

```bash
dotnet add package Headless.Notifications.Testing
```

```csharp
services.AddHeadlessNotifications(setup =>
{
    setup.UseInMemory();
    setup.UseRenderer<MyTestRenderer>();
});
services.AddNotificationTestHarness();
```

```csharp
var harness = services.GetRequiredService<NotificationTestHarness>();
harness.WasDispatched("user", "u-1", NotificationChannels.Email, NotificationDispatchOutcome.Enqueued).Should().BeTrue();
var record = await harness.WaitForSendStatusAsync(sendId, NotificationSendStatus.Sent, TimeSpan.FromSeconds(5), ct);
```

**Verify:** `NotificationTestHarness.Dispatched` captures every `Enqueued`, `Denied`, and `Duplicate` outcome per recipient and channel, and `WaitForSendStatusAsync` wakes immediately on ledger transitions without polling delays.
