---
domain: Dashboards
packages:
---

# Notifications module

> Part of [Dashboards](../dashboards.md). The Notifications module from `Headless.Notifications.Dashboard`: registration, options, the read-only endpoints and their answers, send ids, and why the module has no command.

## Register the module

```bash
dotnet add package Headless.Notifications.Dashboard
```

`AddNotifications()` adds the Notifications module under the id `notifications`, in the Platform product, with a Notifications sidebar entry whose count is the total number of stored sends. It reads through the `INotificationLedgerInspector` that `AddHeadlessNotifications(...)` registers, so a host without that call fails to start with a message naming it. The recurring sweep is a job under either delivery, so the host also calls `AddHeadlessJobs(...)`, or it does not start. When another host runs the jobs, pass `jobs => jobs.DisableBackgroundServices()` here.

```csharp
using Headless.Dashboard;
using Headless.Jobs;
using Headless.Notifications;

builder.Services.AddHeadlessJobs(); // runs the deliveries and the recurring sweep
builder.Services.AddHeadlessNotifications(setup =>
{
    setup.UsePostgreSql(builder.Configuration.GetConnectionString("App")!);
    setup.UseJobsDelivery();
});
builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => host.ViewPolicy = "ops.view")
    .AddNotifications());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapHeadlessDashboard();
```

**Verify:** a signed-in viewer's `GET {base}/api/notifications/counts` (by default `/headless/api/notifications/counts`) answers `200` with `total.count` equal to the number of stored sends, and the Platform tab's sidebar shows Notifications with that count.

| `NotificationsDashboardOptions` member | Default | Description |
| --- | --- | --- |
| `ViewPolicy`, `OperatePolicy` | the shell's | As for every module. The module has no operate action, so only `ViewPolicy` guards a route. A white-space name fails options validation at startup. |

`AddNotifications(Action<NotificationsDashboardOptions>)`, `AddNotifications(Action<NotificationsDashboardOptions, IServiceProvider>)`, and `AddNotifications(IConfiguration)` configure them.

The screen shows every tenant's sends, because the inspector reads across tenants. Give `ViewPolicy` only to operators who may see every tenant's notification ledger.

## Read-only and secret handling

The module offers no command and maps no route that dispatches, retries, or modifies a send. Notifications enforce at-most-once dispatch semantics, and sends in `Unknown` state may already have reached the provider.

`NotificationSendRecord.CallbackToken` is never included in any response. Each send view reports only `hasCallbackToken` (`true` or `false`), and send-time rendered bodies or recipient destinations (email addresses, phone numbers, push tokens) are not stored on the ledger. With `NotificationsOptions.StoreProviderErrorText` on, `failureError` holds the provider's own text, which can repeat such an address, and every viewer of the module sees it.

## Send ids

A send's id is its ledger row GUID in hyphenated `D` format (`01950000-0000-7000-8000-000000000001`).

| Object kind | Id | Opens |
| --- | --- | --- |
| `notification-send` | Send GUID (`D` format) | `{base}/notifications?open=<id>`, the list with the send's detail panel |

The shell's object search resolves an exact non-empty GUID to its send record and answers nothing for any other text.

## API

Every route is a `GET` under the module's view policy.

| Route | Answers |
| --- | --- |
| `{base}/api/notifications/counts` | `{ pending, sent, retrying, failed, unknown, denied, cancelled, total }`, each `{ count, capped }`, for the active filters. Ignores `sendStatus` so the stat cards and status chips retain every status count while one status is filtered. |
| `{base}/api/notifications/sends` | `{ items, nextCursor }`: one keyset page of sends in `(CreatedAt DESC, Id DESC)` order. Pass `nextCursor` back as `after` for the next page; it is `null` on the last page. |
| `{base}/api/notifications/sends/{id}` | One send record, or `404` when absent. |

Query parameters:

| Parameter | Routes | Values |
| --- | --- | --- |
| `scope` | `counts`, `sends` | `host` for host-scoped sends, `tenant` for one tenant. Left out, every tenant and host. |
| `tenant` | `counts`, `sends` | Exact tenant id; required with `scope=tenant` and refused otherwise. |
| `eventId` | `counts`, `sends` | Exact logical event identifier. |
| `notificationType` | `counts`, `sends` | Exact notification type identifier. |
| `channel` | `counts`, `sends` | Exact channel identifier (`email`, `sms`, `push`, or a custom channel). |
| `recipientKind` | `counts`, `sends` | Exact recipient kind (`user`, `device`, etc.). |
| `recipientId` | `counts`, `sends` | Exact recipient identifier. |
| `referenceKind`, `referenceId` | `counts`, `sends` | The application record the sends are about, matched exactly. Pass both or neither; one alone answers `400` naming the missing one. |
| `createdFrom`, `createdBefore` | `counts`, `sends` | ISO 8601 times such as `2026-11-27T10:00:00Z`. `createdFrom` is included, `createdBefore` is not, and `createdBefore` must be later. A time without an offset is UTC. |
| `locale` | `counts`, `sends` | Exact persisted BCP-47 locale tag (`en-US`, `ar-EG`). |
| `sendStatus` | `sends` | `Pending`, `Sent`, `Retrying`, `Failed`, `Unknown`, `Denied`, or `Cancelled`, in any case. Numbers are refused. |
| `deliveryStatus` | `counts`, `sends` | `None`, `Queued`, `Sent`, `Delivered`, `Opened`, `Clicked`, `Failed`, `Bounced`, or `Complained`, in any case. Numbers are refused. |
| `after` | `sends` | Opaque `nextCursor` returned by an earlier page. |
| `limit` | `sends` | 1 to 200, default 50; values outside the range are clamped. |

- A filter, cursor, limit, or GUID the module cannot parse or validate against `NotificationFieldLimits` and portable-key rules answers `400` naming the field.
- Any unexpected store failure answers `503` whose `detail` is `The notification ledger store is unavailable.` and is logged without leaking keys or SQL into the response.

## The screen

Notifications displays six stat cards (`Sends`, `Sent`, `Pending`, `Retrying`, `Failed`, `Unknown`), status filter chips for all seven `NotificationSendStatus` values, exact-match filters for scope/tenant, event id, delivery status, notification type, channel, recipient kind, recipient id, reference, and locale, a creation-time range, and a keyset-paginated send table. Opening a row (or deep-linking with `?open=<id>`) opens the send's detail panel with its outcome, failure summary, the provider's failure code and delivery failure code, its reference and routing metadata, timestamps, and fenced lease state.

Because `INotificationLedgerInspector` serves no live stream, the screen refreshes on **Refresh** and when the browser window regains focus, and shows when it last read.
