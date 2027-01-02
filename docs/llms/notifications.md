---
domain: Notifications
packages: Notifications.Abstractions, Notifications, Notifications.InMemory, Notifications.PostgreSql, Notifications.SqlServer, Notifications.AspNetCore, Notifications.Ses, Notifications.Resend, Notifications.Twilio, Notifications.Dashboard, Notifications.Testing
---

# Notifications

> At-most-once notification dispatch layer over Email, SMS, and Push: a fenced send ledger (`notification_sends`), atomic fan-out through `unit.Notifications` over Messaging or Jobs, channel-choice policy with three-state preference merge, send-time address lookup and template rendering, planned and cancelled sends, recurring abandonment sweep, monotonic delivery-status callbacks, and ledger inspection.

## Orientation

Install `Headless.Notifications.Abstractions` in domain and application libraries. At the composition root, install `Headless.Notifications` plus one send-ledger storage provider (`Headless.Notifications.PostgreSql`, `Headless.Notifications.SqlServer`, or `Headless.Notifications.InMemory` for tests and local development), and optionally `Headless.Notifications.AspNetCore` for HTTP webhook endpoints and `Headless.Notifications.Testing` in test projects.

| Need | Package | Call |
| --- | --- | --- |
| Contracts, `unit.Notifications`, policy, renderer, callback contracts | `Headless.Notifications.Abstractions` | — |
| Runtime, Messaging or Jobs delivery, Jobs sweep, built-in Email/SMS/Push senders | `Headless.Notifications` | `AddHeadlessNotifications(...)` |
| PostgreSQL send ledger | `Headless.Notifications.PostgreSql` | `setup.UsePostgreSql(...)` |
| SQL Server send ledger | `Headless.Notifications.SqlServer` | `setup.UseSqlServer(...)` |
| In-memory send ledger (dev/tests only) | `Headless.Notifications.InMemory` | `setup.UseInMemory()` |
| ASP.NET Core Minimal API and MVC webhook helpers | `Headless.Notifications.AspNetCore` | `app.MapNotificationCallback(...)` / `this.ProcessNotificationCallbackAsync(...)` |
| Ready-made Amazon SES delivery callbacks | `Headless.Notifications.Ses` | `setup.UseSesCallbacks()` |
| Ready-made Resend delivery callbacks | `Headless.Notifications.Resend` | `setup.UseResendCallbacks()` |
| Ready-made Twilio SMS delivery callbacks | `Headless.Notifications.Twilio` | `setup.UseTwilioCallbacks()` |
| Unified dashboard module (read-only ledger inspection UI and API) | `Headless.Notifications.Dashboard` | `dashboard.AddNotifications(...)` |
| Test harness and assertions | `Headless.Notifications.Testing` | `services.AddNotificationTestHarness()` |

```csharp
builder.Services.AddHeadlessJobs(); // the recurring sweep is a job under either delivery
builder.Services.AddHeadlessNotifications(setup =>
{
    setup.UsePostgreSql(); // uses AddPostgreSqlSql(), or pass a connection string / configuration section
    setup.UseMessagingDelivery(); // needs AddHeadlessMessaging; or UseJobsDelivery() when the application has no message broker
    setup.UseRecipientResolver<AppNotificationRecipientResolver>();
    setup.UseRenderer<AppNotificationRenderer>();
    setup.UsePreferenceProvider<AppNotificationPreferenceProvider>();
    setup.UseRecipientLocaleResolver<AppRecipientLocaleResolver>();
    setup.UseTwilioCallbacks(); // Headless.Notifications.Twilio
});
```

Dispatch inside your business transaction with `unit.Notifications` so ledger rows (`Pending` and `Denied`) and the queued deliveries commit or roll back atomically with your domain writes:

```csharp
await unitOfWorkFactory.RunAsync(db, async (unit, ct) =>
{
    var order = Order.Place(command); // inside, because the block can run again
    db.Orders.Add(order);
    await db.SaveChangesAsync(ct);

    await unit.Notifications.DispatchAsync(
        new NotificationRequest
        {
            EventId = $"order-shipped:{order.Id}",
            NotificationType = "orders.shipped",
            TemplateCode = "order_shipped",
            Channels = [NotificationChannels.Email],
            Recipients = [new NotificationRecipient { Kind = "user", Id = order.CustomerId.ToString() }],
            Reference = new NotificationReference("order", order.Id.ToString()),
        },
        ct
    );
}, ct);
```

For standalone dispatch outside a business transaction, inject `INotificationDispatcher` and call `DispatchAsync`. To send later or to stop a waiting send, see [Schedule, postpone, and cancel](#schedule-postpone-and-cancel).

A request carries identifiers only. At send time your application looks up the address and the template data:

```csharp
public sealed class AppNotificationRecipientResolver(AppDbContext db) : INotificationRecipientResolver
{
    public async ValueTask<NotificationDestination?> ResolveAsync(
        NotificationRecipientContext context,
        CancellationToken cancellationToken
    )
    {
        var userId = Guid.Parse(context.RecipientId);
        var email = await db.Users.Where(x => x.Id == userId).Select(x => x.Email).FirstOrDefaultAsync(cancellationToken);

        return email is null ? null : new NotificationDestination { Email = email };
    }
}

public sealed class AppNotificationRenderer(AppDbContext db) : INotificationRenderer
{
    public async ValueTask<RenderedNotification> RenderAsync(
        NotificationRenderContext context,
        CancellationToken cancellationToken
    )
    {
        var orderId = Guid.Parse(context.Reference!.Id); // the record the request named
        var order = await db.Orders.SingleAsync(x => x.Id == orderId, cancellationToken);

        return RenderedNotification.ForEmail(
            new SendSingleEmailRequest
            {
                From = "noreply@example.com",
                Destination = new EmailRequestDestination { ToAddresses = [new(context.Destination!.Email!)] },
                Subject = "Your order shipped",
                MessageText = $"Track it with {order.TrackingNumber}.",
            }
        );
    }
}
```

**Verify:** on PostgreSQL or SQL Server, `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for `<Provider>/headless/Notifications`, and `dotnet MyApp.dll describe` lists the `headless.notifications.sweep` recurring job and the `headless.notifications.dispatch` job, which are registered under either delivery. A `headless.notifications.delivery_failure` job is listed too, and runs only with `UseJobsDelivery()` and a [failure handler](#delivery-failures). With `UseMessagingDelivery()`, it also lists the `headless.notifications.dispatch` Messaging consumer. In tests, register `UseInMemory()` and `AddNotificationTestHarness()`, dispatch a request, and assert with `NotificationTestHarness.WasDispatched(...)` and `GetLedgerRecordAsync(...)`.

## Agent Rules

- **Supply a stable business `EventId` on every `NotificationRequest`.** The ledger deduplicates on `(tenant_id, event_id, channel, recipient_kind, recipient_id)`. A fresh `Guid.NewGuid()` per retry defeats deduplication.
- **Pick the receiver for atomicity.** Call `unit.Notifications.DispatchAsync(...)` inside a unit of work so ledger rows and queued deliveries commit or roll back with your business writes. Injected `INotificationDispatcher` commits autonomously and never joins a caller's unit.
- **Never retry an `Unknown` send automatically.** A timeout, mid-flight cancellation, or worker crash after the provider call started transitions the row to `NotificationSendStatus.Unknown`. Because the request may have reached the provider, neither the consumer nor the sweep ever resends it automatically.
- **Load template data in the renderer, never at dispatch.** The request has no parameters. Name the row the template needs in `NotificationRequest.Reference`, and read that row inside `INotificationRenderer.RenderAsync` from `NotificationRenderContext.Reference`. Do not parse it out of `EventId`, whose format exists for deduplication. `NotificationRequest.Metadata` and `NotificationRecipient.Metadata` reach only the dispatch-time policy, locale resolver, and observer. They are not stored.
- **Send a secret by reference.** For an OTP or a reset link, save the encrypted value in your own table in the same unit, with its expiry, and decrypt it in the renderer by `Reference`. Do not generate the secret in the renderer: a retried attempt renders again and would make a second one. Never put a secret in `EventId`, `RecipientId`, `Reference`, or `Metadata`.
- **Choose exactly one delivery.** Call `UseMessagingDelivery()` or `UseJobsDelivery()`. Calling neither or both throws `InvalidOperationException` at registration.
- **Read the tenant from `ICurrentTenant` or the context in your policy, resolvers, and renderer.** At dispatch and at send time, both are the notification's tenant, also when `NotificationRequest.TenantId` names another tenant than the caller's.
- **Keep the channel policy free of side effects.** It runs before the ledger refuses a duplicate, so a repeated dispatch evaluates it again, and `RecheckPolicyBeforeSend` runs it once more before each send attempt.
- **Plan a later send with `NotificationRequest.SendAt`,** not with a job of your own that dispatches later. The send is then visible in the ledger, and `CancelAsync` can stop it.
- **Cancel by `Reference`, and check `InFlightCount`.** A cancel never stops a send that a worker holds. Do not tell a user that nothing was sent while `InFlightCount` is above zero.
- **Use a new `EventId` to send again after a cancel.** The cancelled send keeps its key, so the same `EventId` returns `Duplicate`.
- **Name the channels.** `DefaultNotificationChannelPolicy` throws when `NotificationRequest.Channels` is empty. Leave it empty only with a custom `INotificationChannelPolicy` that chooses the channels.
- **Branch on `FailureKind` and `FailureCode`, never on `FailureError`.** For a built-in channel, `FailureError` is a fixed sentence without the provider's own message. See [Failure codes and provider text](#failure-codes-and-provider-text).
- **Turn on `StoreProviderErrorText` only when the ledger may hold personal data.** The text it stores can repeat the address the provider rejected, and observers and dashboard viewers see it too.
- **Keep addresses out of what your own `INotificationChannelSender` returns.** The ledger stores the `FailureError` that your sender passes to `Fail`, `Retry`, or `Unknown`. Pass the provider's message as `providerErrorText` instead.
- **Register one storage provider per host.** Call `AddHeadlessNotifications` once with exactly one of `UseInMemory`, `UsePostgreSql`, or `UseSqlServer`. Calling it twice or with zero or several providers throws `InvalidOperationException`.
- **Keep channel policy, consent rules, and templates in your application.** Implement `INotificationPreferenceProvider` (for the built-in three-state merge + `IsCritical` bypass) or replace `INotificationChannelPolicy` for custom consent/matrix rules, and implement `INotificationRenderer` for send-time rendering.
- **Use the ready-made callbacks for SES, Resend, and Twilio.** Install the provider's `Headless.Notifications.*` package instead of writing a verifier. Both register the same `(provider, channel)` pair, and the last one registered wins.
- **Verify every webhook signature.** For any other provider, register an `INotificationWebhookVerifier` per `(provider, channel)` that validates the cryptographic signature over `NotificationCallbackRequest.RawBody`, `Headers`, and `RawQueryString` before returning events. Callbacks without a registered verifier return `UnknownProvider` (HTTP 404).
- **React to dead addresses in `UseDeliveryFailureHandler<T>()`, not in an observer.** An observer runs once in the process that handled the callback, and its exception is only logged. The handler runs from the queue and is tried again. Make it safe to repeat. See [Delivery failures](#delivery-failures).
- **Provision schema and seed jobs before serving traffic.** Run `resources provision` to create the ledger table and indexes, and `seed` (or `deploy`) to register the `headless.notifications.sweep` recurring job.

## Core Concepts

### Send ledger and fencing

Each `(tenant_id, event_id, channel, recipient_kind, recipient_id)` maps to at most one row in `notification_sends` (PostgreSQL) or `NotificationSends` (SQL Server), enforced by a unique index. Dispatch inserts `Pending` (for allowed channels) or `Denied` (with `denial_reason`) before any provider call. Duplicates return `NotificationDispatchOutcome.Duplicate` without inserting a second row or enqueuing a second delivery.

Mutual exclusion across workers uses `FencedRows` (`LeaseTakeover.AfterSweep`) in five lease columns on the ledger row rather than holding a database connection or advisory lock across external provider I/O:

1. The delivery claims the row with a generation and lease expiry, commits, and releases the DB connection before calling the provider.
2. Concurrent redeliveries see `Held` (live lease) or `Expired` (worker died mid-call) and never take over or resend.
3. Outcome writes (`Sent`, `Failed`, `Unknown` via `SettleAsync`; `Retrying` via `ReleaseAsync`) are generation-fenced atomic statements.

### Delivery

A queued delivery holds the send id and the tenant, and nothing else. Everything the send needs is read from the ledger row or resolved by your application when it runs. Both deliveries share one failure policy, one attempt limit (`MaxAttempts`), and the same ledger guarantees.

| | `UseMessagingDelivery()` | `UseJobsDelivery()` |
| --- | --- | --- |
| Choose it when | the application already runs Headless Messaging | the application has no message broker |
| Needs | `AddHeadlessMessaging`, before or after; without it the host fails to start | `AddHeadlessJobs` |
| `unit.Notifications` writes | an outbox message in the unit's transaction | a job in the unit's transaction |
| `INotificationDispatcher` writes | a stored message, whatever `DefaultDeliveryMode` the host sets | a stored job |
| The unit must be on | the Messaging storage's database | the Jobs store's database |
| In-memory unit (`RunAsync(operation, ct)` without a connection) | joins with in-memory Messaging storage | throws `InvalidOperationException`: dispatch through `INotificationDispatcher` in such a test |

The recurring sweep runs through Jobs under either delivery, so keep `AddHeadlessJobs` registered with `UseMessagingDelivery()` too. Without it the host does not start. Every notification job declares its own failure policy, so they need no `DefaultFailurePolicy`.

### Send-time steps

Each attempt runs these steps with `ICurrentTenant` set to the tenant on the ledger row:

1. With `NotificationsOptions.RecheckPolicyBeforeSend`, evaluate the policy again. Turn it on when a reason to send can end between dispatch and send, such as an appointment that was cancelled. The context has `SendId` set, `UnitOfWork` null, no `Metadata`, and the one channel being sent. A denial, or no decision for that channel, ends the send as `Denied`. A `Postpone` to a later time puts the send back to `Pending` until then, without counting the attempt. An allowed answer changes nothing: the sender name recorded at dispatch stays.
2. Call `INotificationRecipientResolver` when one is registered. `null` ends the send as `Denied` with `recipient_not_found`. When a built-in sender serves the channel, a destination without the address it needs (`Email`, `Phone`) ends it as `Denied` with `missing_destination`. For push, that check runs after step 3 and only when `RenderedNotification.PushClientIdentifier` is blank too, so the renderer can get a destination without a `PushToken`. Your own `INotificationChannelSender` gets the destination unchecked. Without a resolver, `NotificationRenderContext.Destination` is null and the renderer supplies the address in its payload.
3. Render inside the recipient's culture.
4. Call the channel sender.

An exception in steps 1 to 3 is retried up to `MaxAttempts`, because nothing was sent yet, and then ends as `Failed` with `FailureKind = "PreparationFailed"`. `FailureError` names the exception type only; the log has the message.

When the database is down, writing the outcome can fail too. The worker tries that write again until `SendLeaseDuration` is over, or for up to 5 seconds once the host stops. If the database is still down then, the sweep records the send as `Unknown` and it is not retried, even when no provider call started. Raise `SendLeaseDuration` to ride out longer outages.

### Outcome states and failure classification

| `NotificationSendStatus` | Meaning | Retried automatically? |
| --- | --- | --- |
| `Pending` | Committed before the provider call; awaiting execution at `DueAt` or later | Claimed by the delivery; swept if abandoned |
| `Sent` | Provider accepted the message (`ProviderMessageId` recorded when returned) | No |
| `Retrying` | Explicit pre-send transient or rate-limited failure, or an exception before the provider call, within `MaxAttempts` | Yes |
| `Failed` | Permanent rejection (`InvalidRecipient`, `InvalidToken`/`Unregistered`, `AuthFailure`, `Configuration`, `MessageRejected`, `InvalidPayload`), exhausted retries, expired before send, or unclaimed row swept after it was due for `AbandonmentTimeout` | No |
| `Unknown` | Ambiguous failure after the send started (timeout, mid-flight cancellation, unclassified transport error, or expired active lease swept) | Never |
| `Denied` | The policy denied the channel at dispatch or before the send, or the recipient or address no longer exists, or the send was postponed to or past its `ExpiresAt` (`DenialReason` recorded) | No |
| `Cancelled` | Your application cancelled the send before the provider call | No |

### A wait the provider asks for

When an email or push provider says how long to wait, the next attempt starts no earlier, under both deliveries. The immediate retry does not run before the wait ends. Three limits apply, and the shortest wins: 15 minutes, the longest delay of the delivery's failure policy; half of `AbandonmentTimeout`; and half of the time left before the send's `ExpiresAt`. The last two let the send try again before the sweep fails it. APNs and FCM failures can carry a [default wait](push-notifications.md) when the service names none: an APNs 5xx waits 15 minutes, so give an urgent push an `ExpiresAt` to have it retried sooner. The SMS contract reports no wait, so an SMS retry uses the policy's own delays.

Your own `INotificationChannelSender` reports a wait with `NotificationChannelSendResult.RetryAfter`:

```csharp
return NotificationChannelSendResult.Retry("RateLimited", "The gateway is busy.") with
{
    RetryAfter = TimeSpan.FromSeconds(90),
};
```

### Failure codes and provider text

A failed send has two codes, because a provider can accept a message and lose it later:

| `NotificationSendRecord` | Set by | Meaning |
| --- | --- | --- |
| `FailureCode` | The send attempt | The provider's code for the last failed attempt, such as Twilio's `21211` or SMTP's `550`. `null` when the provider gave none, after a successful attempt, and when the sweep or the expiry ended the send. |
| `DeliveryFailureCode` | A delivery-status callback | The `NotificationCallbackEvent.FailureCode` of the callback that last advanced `DeliveryStatus`, such as a bounce type. `null` when that callback had none, so a `Complained` without a code clears the code of an earlier `Bounced`. With a [failure handler](#delivery-failures), a hard bounce also replaces the code of an earlier soft one. |

- A code holds 1 to 128 ASCII letters, digits, `_`, `.`, `:`, or `-`. Anything else is stored as `null` without a log entry, because it can be a sentence or an address.
- The code is the provider's own value without a prefix, so read it together with the channel and `SenderName`. The guides of [Email](emails.md), [SMS](sms.md), and [Push](push-notifications.md) list the source of `FailureCode` for each provider.
- By default the ledger and `INotificationSendObserver` get no text from the provider and no exception message. The application log has the exception that a sender threw. Set `NotificationsOptions.StoreProviderErrorText` to `true` to store that text in `FailureError`. `NotificationChannelSendResult.ProviderErrorText` then holds it for observers, and is `null` otherwise.

`NotificationFailureClassifier` maps `EmailFailureKind`, `SmsFailureKind`, and `PushFailureKind` onto these outcomes. Any unknown or future enum value degrades safely to `Unknown`.

### References

`NotificationRequest.Reference` names the one application record the notification is about: `new NotificationReference("receipt", receipt.Id.ToString())`. Every send of the request stores it, and the policy, the recipient resolver, the renderer, the observers, and the callback results receive it. Use it to answer "what was sent about this receipt?" without a table of your own:

```csharp
var sends = await inspector.ListAsync(
    new NotificationLedgerQuery
    {
        Tenant = NotificationTenantFilter.Of(tenantId),
        Reference = new NotificationReference("receipt", receiptId.ToString()),
    },
    cancellationToken: ct
); // the original send and every resend, newest first
```

- **Resend with a new `EventId` and the same `Reference`.** The `EventId` decides what is a duplicate. The reference never does, so many sends can share it.
- **A duplicate keeps the first reference.** A repeated dispatch with the same natural key writes nothing, also when it names another reference.
- **Set the tenant filter yourself.** A query without `Tenant` reads every tenant.
- `Kind` holds up to 64 characters and `Id` up to 256. Both are compared exactly, case included. Never put an address or a secret in them.
- **Limit resends with the `EventId`, not with a count.** Two requests that count three sends at the same moment both send a fourth. To allow three resends of a receipt, use `receipt:{id}:resend:1` to `receipt:{id}:resend:3`, and treat `Duplicate` as "that number is taken".

### Schedule, postpone, and cancel

`NotificationRequest.SendAt` is the earliest time a request's sends go out. `null`, or a time that has passed, means now. A `SendAt` at or after `ExpiresAt` throws `ArgumentException`. The ledger row and the delayed message or job are written at dispatch, so with `unit.Notifications` both roll back with your unit. Dispatch planned sends that way. `INotificationDispatcher` writes the row first and the message second, so a crash in between leaves a send that nothing delivers, and the sweep fails it only `AbandonmentTimeout` after its due time.

Plan a reminder when the order is placed, and cancel it when the order is paid:

```csharp
await unit.Notifications.DispatchAsync(
    new NotificationRequest
    {
        EventId = $"payment-reminder:{order.Id}",
        NotificationType = "orders.payment_reminder",
        TemplateCode = "payment_reminder",
        Channels = [NotificationChannels.Email],
        Recipients = [new NotificationRecipient { Kind = "user", Id = order.CustomerId.ToString() }],
        Reference = new NotificationReference("order", order.Id.ToString()),
        SendAt = order.PlacedAt.AddDays(3),
    },
    ct
);

// later, in the unit that records the payment
var cancelled = await unit.Notifications.CancelAsync(new NotificationReference("order", order.Id.ToString()), ct);
```

- **A send leaves at its due time or a little later.** `NotificationSendRecord.DueAt` is the later of the dispatch, `SendAt`, and the time the policy postponed it to. A send can also leave up to 5 seconds early, because clocks differ.
- **A cancel reaches every waiting send of the reference in the current tenant,** on all channels, for all recipients and notification types. Use a separate `Kind` or `Id` for sends that you cancel separately. To cancel for another tenant, change `ICurrentTenant` first.
- **`CancelledCount` sends ended as `Cancelled`. `InFlightCount` sends were already being sent,** and each keeps the outcome of its attempt. When the attempt gives the send back for later, by a retry or a postponement, the send ends as `Cancelled` too. An attempt that denies or fails the send before the provider call keeps `Denied` or `Failed`.
- **Inside a unit, cancel late and commit soon.** Every send of both counts stays locked until the unit ends, and a worker that is sending one waits to record its outcome. Keep the unit much shorter than `SendLeaseDuration`, and shorter than the 5 seconds a stopping host allows. A worker that waits longer cannot record a send the provider accepted, and the sweep ends it as `Unknown`.
- **The queued message or job stays** until the send's due time and then finishes without sending. Messaging and Jobs still list it as waiting.
- **Observers are not called for a cancel.** `CancelAsync` returns the counts. When an attempt gives back a send that ends as `Cancelled`, `OnAttemptCompletedAsync` and the attempt metric report the attempt as `Retrying`. Read the ledger for the send's status.

To respect quiet hours, return `NotificationChannelDecision.Postpone(channel, until)` from your channel policy. This policy judges the planned time in the recipient's time zone, and lets critical notifications through:

```csharp
public sealed class QuietHoursPolicy(AppDbContext db, TimeProvider clock) : INotificationChannelPolicy
{
    private static readonly TimeSpan _Start = TimeSpan.FromHours(22);
    private static readonly TimeSpan _End = TimeSpan.FromHours(8);

    public async ValueTask<IReadOnlyList<NotificationChannelDecision>> EvaluateAsync(
        NotificationChannelPolicyContext context,
        CancellationToken cancellationToken
    )
    {
        if (context.IsCritical)
        {
            return [.. context.CandidateChannels.Select(channel => NotificationChannelDecision.Allow(channel))];
        }

        var userId = Guid.Parse(context.Recipient.Id);
        var zoneId = await db.Users.Where(x => x.Id == userId).Select(x => x.TimeZoneId).SingleAsync(cancellationToken);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);

        // SendAt is the planned time. It is null when the send goes out now.
        var until = _GetQuietEnd(context.SendAt ?? clock.GetUtcNow(), zone);

        return
        [
            .. context.CandidateChannels.Select(channel =>
                until is { } end
                    ? NotificationChannelDecision.Postpone(channel, end)
                    : NotificationChannelDecision.Allow(channel)
            ),
        ];
    }

    private static DateTimeOffset? _GetQuietEnd(DateTimeOffset at, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone).DateTime;

        if (local.TimeOfDay >= _End && local.TimeOfDay < _Start)
        {
            return null;
        }

        // Add days and hours to the local time, not to the instant: a night with a clock change is not 24 hours away.
        var end = (local.TimeOfDay < _End ? local.Date : local.Date.AddDays(1)) + _End;

        while (zone.IsInvalidTime(end))
        {
            end = end.AddMinutes(15); // the clocks jump over this time
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(end, zone));
    }
}

setup.UseChannelPolicy<QuietHoursPolicy>();
setup.ConfigureOptions(options => options.RecheckPolicyBeforeSend = true);
```

- **Turn on `RecheckPolicyBeforeSend` to catch a send that runs late.** Without it, the policy runs at dispatch only. A retry or a queue delay can then move a send into quiet hours.
- **A policy can move a send later, never earlier.** The later of `SendAt` and `until` applies, and an `until` that has passed postpones nothing.
- **A send postponed to or past its `ExpiresAt` is never sent.** It ends as `Denied` with the reason `postponed_past_expiry`, at dispatch or at the check before the send.
- **The package stores no quiet hours and no time zones.** Keep them with your users.

**Verify:** dispatch with a `SendAt` a day ahead, read the send with `INotificationLedgerInspector.GetByIdAsync`, and see `Pending` with that `DueAt`. Call `CancelAsync` with its reference and see `CancelledCount` of 1 and the status `Cancelled`.

### Channel policy, preference merge, and recipient locale

Channel policy runs at dispatch time: denied channels write a `Denied` row with their `DenialReason` and enqueue nothing; allowed and postponed channels write a `Pending` row and enqueue one delivery. `NotificationChannelPolicyContext.UnitOfWork` is the unit the dispatch joined, so a custom policy can read rows the caller wrote but has not committed. It is null for `INotificationDispatcher`.

The default policy merges three-state preferences (`NotificationPreferenceState.Unset`, `On`, `Off`) via `NotificationPreferenceMerger.IsChannelEnabled` in precedence order: `UserNotificationType` -> `UserGlobal` -> `SystemDefault` -> `DefaultEnabled`. When `NotificationRequest.IsCritical` is `true`, both user preference layers are skipped.

Recipient locale resolves at dispatch time through the shared `IRecipientLocaleResolver` (`Headless.Context.Abstractions`) with precedence: `NotificationRequest.Locale` -> `NotificationRecipient.Locale` -> `IRecipientLocaleResolver.ResolveAsync` -> the dispatcher's culture, which the delivery carries -> `NotificationsOptions.DefaultLocale`. The resolved BCP-47 tag is persisted on `notification_sends.locale` (filterable via `NotificationLedgerQuery.Locale`) and applied around `INotificationRenderer.RenderAsync` through `CultureHelper.Use(...)` so recipient language beats the publisher's ambient culture. Use `PreferredLocale.ToCultureInfo()` (`Headless.Context`) when your store persists `PreferredLocale`.

### Abandonment sweep

`NotificationAbandonmentSweepJob` (`headless.notifications.sweep`, default cron `0 * * * * *`, `OnOverlap = CronOverlapPolicy.Skip`) calls `INotificationAbandonmentSweeper.SweepAsync` in two guarded phases:

1. **Expired active leases:** `FencedRows.AbandonExpiredAsync` transitions expired `Active` leases to `Abandoned` and sets `send_status = Unknown` (the worker died while a provider call may have been in flight).
2. **Abandoned idle rows:** unclaimed `Pending` or `Retrying` rows that were due for `AbandonmentTimeout`, or that are due and past `ExpiresAt`, transition to `Failed`. The time counts from `NotificationSendRecord.DueAt`, so a send planned for next week is not touched before then.

With a [failure handler](#delivery-failures), the sweep then queues the failures that an earlier attempt recorded but could not queue.

A failed sweep does not retry (`NoRetryFailurePolicy`): the next minute's occurrence sweeps the same rows.

### Delivery-status callbacks

`INotificationCallbackProcessor.ProcessAsync` looks up the `INotificationWebhookVerifier` for `(provider, channel)`, verifies the signature, correlates each event by `CallbackToken` (preferred, globally unique) or `(tenant_id, channel, provider_message_id)`, binds `provider_message_id` idempotently when absent (never failing on repeated binds), and advances `NotificationDeliveryStatus` strictly forward (`None < Queued < Sent < Delivered < Opened < Clicked < Failed < Bounced < Complained`). Repeated or out-of-order callbacks return `AlreadyAtOrBeyond` (HTTP 200).

The built-in email sender adds the callback token to each email as the tag `headless_notification_token` (`NotificationEmailTags.CallbackToken`), and overwrites a tag of that name that the renderer set. Amazon SES and Resend return the tag in their events. Azure Communication Services and SMTP have no tags, so they drop it. The ledger row exists before the provider call, so an event that arrives before the send finishes still finds its row. With `GenerateCallbackTokens = false`, and for emails sent before this tag existed, there is no tag.

An email can have several recipients, but a send has one status. The status moves only forward, so a bounce or complaint of any recipient, `cc` and `bcc` included, stays even when the others got the email.

Return `NotificationWebhookVerificationResult.Unavailable(reason)` when your verifier cannot check a request now, such as when it cannot read a signing key. The outcome is `Unavailable` and the HTTP endpoints answer `503`, so the provider sends the callback again. Return `Verified()` without events to accept a callback that changes nothing.

Set `NotificationCallbackEvent.FailureCode` in your verifier to the provider's code for a failed delivery. For a send the processor found, `NotificationCallbackItemResult` has the send's `Key`, `Reference`, and stored `DeliveryFailureCode`, so an observer can react to a bounce without reading the ledger.

Set `NotificationCallbackEvent.IsPermanent` to `false` for a bounce the provider calls temporary, such as a full mailbox. `null` counts as permanent, and the value has no effect on any other status. The send is `Bounced` either way, but only a permanent bounce reaches the [failure handler](#delivery-failures).

`NotificationsOptions.CallbackTokenQueryParameter` names the query parameter for the sender and the receiver: the sender appends the token to `CallbackBaseUrl` under that name, and the default processor reads it back. The processor takes the first non-blank token in this order and sets it as `NotificationCallbackRequest.CallbackToken` before it calls the verifier:

1. The `CallbackToken` already on the request. The HTTP endpoints set it from the `callbackToken` argument (MVC only), then from the route value that `NotificationCallbackEndpointOptions.TokenRouteParameter` names.
2. The `QueryParameters` entry with the configured name, ignoring case. The HTTP endpoints join the values of a repeated parameter with commas, also when the names differ only in case, so a callback URL must carry the parameter once. If you call `ProcessAsync` yourself with both spellings as separate entries, a non-blank exact match wins.

When every source is blank, the verifier receives a `null` `CallbackToken`. The token is untrusted until your verifier decides that the signature covers it. If you register your own `INotificationCallbackProcessor`, it receives no query token in `CallbackToken` and must read `QueryParameters` itself.

Links already sent keep the parameter name they were written with. After you change `CallbackTokenQueryParameter`, a callback to an older link no longer fills `CallbackToken`. A verifier that only copies that value then finds the send only through a `ProviderMessageId` that the send already stores.

### Delivery failures

Some failures say that an address or a device should not be used again. Register one handler to act on them, for example to delete a push token or to stop emailing a recipient:

```csharp
public sealed class AppDeliveryFailureHandler(AppDbContext db) : INotificationDeliveryFailureHandler
{
    public async ValueTask HandleAsync(NotificationDeliveryFailure failure, CancellationToken cancellationToken)
    {
        var recipientId = Guid.Parse(failure.Key.RecipientId);

        if (failure.Kind == NotificationDeliveryFailureKind.UnregisteredToken)
        {
            // Push goes to one recipient for each device, so RecipientId names the device and not the user.
            // A token stored after the failed attempt started is a new one.
            await db.Devices
                .Where(x => x.Id == recipientId && x.TokenStoredAt <= failure.OccurredAt)
                .ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            await db.Users
                .Where(x => x.Id == recipientId)
                .ExecuteUpdateAsync(x => x.SetProperty(u => u.EmailBlockedAt, failure.OccurredAt), cancellationToken);
        }
    }
}

setup.UseDeliveryFailureHandler<AppDeliveryFailureHandler>();
```

| `NotificationDeliveryFailureKind` | Called when | `OccurredAt` |
| --- | --- | --- |
| `HardBounce` | A callback reports `Bounced` and does not call it temporary | The provider's time, or else when the callback arrived |
| `Complaint` | A callback reports `Complained` | The same |
| `UnregisteredToken` | The push service no longer knows the token, or calls it invalid, and the send ends as `Failed` | When the attempt started, before your resolver looked up the token |

- **It is called at least once for each kind of a send,** in the send's tenant and in a scope of its own. The ledger records the failure first. When the process stops before it is queued, the next sweep that finds it a minute old queues it. So make the handler safe to repeat.
- **A repeated or late callback does not call it again.** A hard bounce that follows a soft one does, although `DeliveryStatus` stays `Bounced`. A send that bounces and then gets a complaint calls it once for each.
- **An exception runs it again:** once at once, and then ten times over about four hours. After that it ends as a failed message in Messaging or a failed job in Jobs, where you can run it again.
- **The failure holds no address and no push token.** Look them up by `Key.RecipientKind` and `Key.RecipientId`. `FailureCode` is the provider's code, and is `null` when the provider gave none or a later status replaced it before the sweep queued the failure. When a bounce and a complaint of one send both waited for the sweep, both carry the earlier `OccurredAt`.
- **Address a push to a device, not to a user.** The failure names only the recipient. When one user recipient has several devices, the handler cannot tell which token is dead, and must not delete them all. Dispatch one recipient for each device, such as `Kind = "device"` with the ID of your device row.
- **Register it in every host that runs sends, receives callbacks, or runs the sweep job.** A host without it records no failure, and nothing queues that failure later. Its sweep skips the failures that other hosts recorded. A failure that reaches a host without a handler ends as a failed message or job, whose error names the missing call.
- **One handler for each application.** A second `UseDeliveryFailureHandler` call throws `InvalidOperationException`.
- **Twilio reports no bounce or complaint,** so an SMS never calls it.
- **With `UseMessagingDelivery()`, `Development` and `Test` run it twice** for each failure on a database storage, because Messaging [rehearses consumers](messaging/storage.md#rehearsal-of-a-consumer). To stop that, call `setup.Tune("headless.notifications.delivery_failure", c => c.Rehearse(false))` inside `AddHeadlessMessaging`.
- **The package keeps no suppression list.** Block the next send in your recipient resolver or channel policy, from what the handler stored.

**Verify:** with `UseMessagingDelivery()`, `dotnet MyApp.dll describe` lists the `headless.notifications.delivery_failure` consumer only when a handler is registered. In a test, post a signed hard bounce to the callback endpoint and assert the change your handler makes.

### Ledger inspection

Inject `INotificationLedgerInspector` for operator views, admin endpoints, and tests: `GetByIdAsync`, `GetByKeyAsync`, keyset-paged `ListAsync` (newest first, up to 500 per page), and per-status `CountAsync`. `NotificationLedgerQuery` also filters by `Reference` and by creation time: `CreatedFrom` is included, `CreatedBefore` is not, and `CreatedFrom` must be the earlier of the two. `CountAsync` stops at 10,000 rows per status and sets `Capped`, so its cost stays small on a large ledger. A filter that few rows match, such as a rare `NotificationType` without a tenant, still has to read the rows it skips. Reads run lock-free (`READPAST` on SQL Server) and never block writers. To expose a ready-made operator screen under `Headless.Dashboard`, install `Headless.Notifications.Dashboard` and call `dashboard.AddNotifications()`; see [Headless.Notifications.Dashboard](#headlessnotificationsdashboard).

---

## Headless.Notifications.Abstractions

Contracts for dispatching notifications, channel policies, preference merging, send-time address lookup and rendering, custom channel senders, webhook verification, and ledger inspection.

### Setup

```bash
dotnet add package Headless.Notifications.Abstractions
```

**Verify:** libraries targeting only `Headless.Notifications.Abstractions` compile without referencing any storage provider, Messaging runtime, or Jobs runtime.

---

## Headless.Notifications

Core runtime, `AddHeadlessNotifications`, the Messaging consumer and the job that deliver a send (`headless.notifications.dispatch`), those that call the delivery-failure handler (`headless.notifications.delivery_failure`), Jobs sweep (`headless.notifications.sweep`), built-in Email/SMS/Push channel senders, and shared relational ledger store.

### Setup

```bash
dotnet add package Headless.Notifications
```

```csharp
builder.Services.AddHeadlessJobs(); // the recurring sweep is a job under either delivery
builder.Services.AddHeadlessNotifications(setup =>
{
    setup.UseInMemory(); // Development and Test only; a deployed host registers a database provider
    setup.UseMessagingDelivery();
    setup.ConfigureOptions(options =>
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

Application hooks registered through `UseRecipientResolver<T>()`, `UseRenderer<T>()`, `UseChannelPolicy<T>()`, `UsePreferenceProvider<T>()`, `UseRecipientLocaleResolver<T>()`, `AddChannelSender<T>()`, `AddWebhookVerifier<T>()`, and `UseDeliveryFailureHandler<T>()` default to `Scoped` lifetime and are resolved per dispatch/send/callback/failure scope, so they can inject a scoped `DbContext` safely under `ValidateScopes = true`.

**Verify:** invalid `NotificationsOptions` (non-positive durations, `MaxAttempts` outside 1..20, invalid `CallbackBaseUrl`, blank `CallbackTokenQueryParameter`) fail host start with `OptionsValidationException`.

### Configuration

Set `NotificationsOptions` with `setup.ConfigureOptions()` (binding `Headless:Notifications`, `NotificationsOptions.SectionPath`), `setup.ConfigureOptions(IConfiguration)`, `setup.ConfigureOptions(options => …)`, or its `(options, IServiceProvider)` overload. The calls run in the order you write them, and a later call overrides an earlier one. `Headless.Notifications` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion. See [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

| `NotificationsOptions` | Default | Range / Rules |
| --- | --- | --- |
| `SendLeaseDuration` | 2 minutes | `(0, 1 hour]` |
| `AbandonmentTimeout` | 1 hour | How long a send may stay due before the sweep fails it. `<= 30 days`; must exceed both `SendLeaseDuration` and the longest retry delay that `MaxAttempts` allows: 36 seconds at 2 attempts, 4 minutes 48 seconds at 5, and 15 minutes at 7 or more, jitter included. A wait a provider asks for counts for at most half of it |
| `MaxAttempts` | `5` | `1..20` |
| `SweepBatchSize` | `100` | `1..1000` |
| `GenerateCallbackTokens` | `true` | Generates 192-bit URL-safe random token per enqueued send |
| `CallbackBaseUrl` | `null` | Absolute HTTP/HTTPS URI with no userinfo or fragment |
| `CallbackTokenQueryParameter` | `"token"` | Query parameter that carries the callback token, for the link and for the endpoint. Non-blank, max 64 chars, also without `CallbackBaseUrl` |
| `RecheckPolicyBeforeSend` | `false` | Runs the channel policy again before each send attempt, which can deny or postpone the send; see [Send-time steps](#send-time-steps) |
| `StoreProviderErrorText` | `false` | Stores the provider's error text or the exception message in `FailureError` and passes it to observers; it can hold an address. See [Failure codes and provider text](#failure-codes-and-provider-text) |
| `LeaseHolder` | `"{MachineName}/{ProcessId}"` | Optional, non-blank, max 200 chars |
| `DefaultLocale` | `null` | Optional fallback BCP-47 culture code used when neither request, recipient, resolver, nor ambient culture specifies a locale |
| `Retention.Window` | `null` | Opt-in retention window for terminal send-ledger rows (`Sent`, `Failed`, `Denied`, `Unknown`, `Cancelled`). `null` disables row deletion |
| `Retention.BatchSize` | `500` | Maximum rows deleted per retention batch (`1..4_000`) |
| `Retention.MaxBatchesPerRun` | `20` | Maximum batches executed per retention pass (`1..1_000`) |
| `Retention.MaxRunDuration` | 30 seconds | Soft monotonic time budget per retention pass (`(0, 10m]`) |

### Metrics

The runtime records under the `Headless.Notifications` meter (`NotificationsDiagnostics.MeterName`). Subscribe with `metrics.AddNotificationsInstrumentation()` (namespace `OpenTelemetry.Metrics`), or with `AddMeter` and the constant. `builder.AddHeadless()` with `OpenTelemetry.Enabled` already subscribes to every `Headless.*` meter. Nothing is recorded until something subscribes.

| Instrument | Kind | Unit | Attributes | Meaning |
| --- | --- | --- | --- | --- |
| `headless.notifications.send.attempts` | Counter | `{attempt}` | `headless.notifications.channel`, `headless.notifications.outcome` (`sent`, `retrying`, `failed`, `unknown`, `denied`), `headless.notifications.failure_kind` when the attempt has one | Attempts whose outcome the ledger holds. |
| `headless.notifications.send.delay` | Histogram | `s` | `headless.notifications.channel` | Time from when the send was due until the provider accepted it. |
| `headless.notifications.delivery.updates` | Counter | `{update}` | `headless.notifications.channel`, `headless.notifications.delivery_status` (`queued`, `sent`, `delivered`, `opened`, `clicked`, `failed`, `bounced`, `complained`) | Callbacks that moved a send's delivery status. |
| `headless.notifications.sweep.ended` | Counter | `{send}` | `headless.notifications.outcome` (`unknown`, `failed`) | Sends the [abandonment sweep](#abandonment-sweep) ended because no attempt finished them. |

- **To count finished sends, leave out `retrying`.** A send that is retried twice and then sent adds two `retrying` attempts and one `sent`. Add `sweep.ended` for the sends no attempt finished.
- **A send denied at dispatch is not an attempt.** `denied` counts only a send that was stopped at send time. To count the denials at dispatch, query the ledger.
- **A send that expires before its attempt counts as `failed` with the kind `Expired`,** although the ledger's `AttemptCount` stays the same.
- **`send.delay` starts at the send's `DueAt`,** and only a `sent` attempt records it. A planned send does not count the time before it is due. A refused attempt moves `DueAt` to the time of the refusal, so after a retry the delay covers only the last wait. A dispatch inside a long unit of work also counts the time until the commit.
- **Cancelling a waiting send and postponing a send add no attempt.** To count cancelled sends, query the ledger.
- **One send can add several `delivery.updates`,** one for each status it moves through. A repeated or late callback adds nothing.
- **`failure_kind` is the ledger's `FailureKind`,** so you can look a spike up with `INotificationLedgerInspector`. Your own channel sender must take it from a small fixed set. A value that is not a name, such as an address or a phone number, is recorded as `other`.

The runtime never tags a tenant, a recipient, an event id, or a reference. The channel is recorded as your policy names it, so take channel names from a small fixed set and never build one from an address or a customer. For numbers per tenant, use `CountAsync` with a tenant filter.

**Verify:** run the host with `metrics.AddNotificationsInstrumentation()` and the console or OTLP exporter, dispatch one notification, and read one `headless.notifications.send.attempts` point of `1` with your channel. In a test, record the meter with `TelemetryRecorder.ForMeterFactory(meterFactory, NotificationsDiagnostics.MeterName)` from `Headless.Testing`.

### Retention

Send-ledger retention is opt-in: set `NotificationsOptions.Retention.Window` (for example `TimeSpan.FromDays(90)`). `AddHeadlessNotifications` registers `INotificationLedgerRetention` and the `IRetentionTarget` named `notifications.sends` (run automatically by `headless.retention` when `Headless.Jobs` is installed, or via `retention run --target notifications.sends`).

- **Eligible rows:** only terminal rows (`Sent`, `Failed`, `Denied`, `Unknown`, `Cancelled`) whose lease is not `Active` and whose `UpdatedAt` is older than `Retention.Window` on the store clock are deleted in bounded, index-backed batches. `Pending` and `Retrying` rows are never deleted by retention; `NotificationAbandonmentSweepJob` handles stuck active/idle rows first. A [delivery failure](#delivery-failures) still waiting to be queued does not hold its row back, so keep the window much longer than any outage of your Messaging or Jobs storage.
- **Natural-key dedup and late webhooks:** `NotificationRequest.Key` deduplication and delivery-status webhook correlation only match existing ledger rows. Once a terminal row is deleted past `Retention.Window`, reusing the same natural key creates a new send, and late provider callbacks for that send return `NotFound`.

**Verify:** configure `options.Retention.Window`, run `dotnet MyApp.dll retention list` to confirm `notifications.sends` is `Enabled`, and invoke `INotificationLedgerRetention.PurgeAsync` or `retention run --target notifications.sends`.

---

## Headless.Notifications.InMemory

In-process send-ledger provider backed by `TimeProvider` and `RowLeaseRules`. Development and tests only: a host outside `Development` and `Test` that registers it fails to start until you allow the `Notifications.InMemory` [development-only rule](utilities.md#development-only-rules).

### Setup

```bash
dotnet add package Headless.Notifications.InMemory
```

```csharp
builder.Services.AddHeadlessNotifications(setup => setup.UseInMemory().UseMessagingDelivery());
```

**Verify:** `INotificationLedgerInspector` resolves and returns rows written by `INotificationDispatcher` or resource-less `unit.Notifications`. Enlisting over a relational unit of work throws `InvalidOperationException`, and so does a resource-less `unit.Notifications` with `UseJobsDelivery()`.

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
    setup.UseMessagingDelivery();
    setup.ConfigureStorage(storage => storage.Schema = "headless");
});
```

`UsePostgreSql` accepts no arguments (uses `AddPostgreSqlSql`), a connection string, `IConfiguration`, `Action<PostgreSqlNotificationsOptions>`, or `Action<PostgreSqlNotificationsOptions, IServiceProvider>`. `PostgreSqlNotificationsOptions` exposes `ConnectionString` (required unless `DataSource` is set), `DataSource` (caller-owned `NpgsqlDataSource?`, takes precedence over `ConnectionString`, inherited automatically by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source), and `CommandTimeout` (default 30 seconds).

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
    setup.UseMessagingDelivery();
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

Status mapping: `Applied` / `AlreadyAtOrBeyond` -> `200`, `InvalidSignature` -> `401`, `MalformedPayload` -> `400`, `UnknownProvider` -> `404`, `Unavailable` -> `503`, `NotFound` -> `NotFoundStatusCode` (default `404`), oversized body -> `413`.

**Verify:** POST a signed webhook to the mapped route and assert HTTP `200` and the updated `DeliveryStatus` in `INotificationLedgerInspector`; POST with an invalid signature and assert HTTP `401`.

---

## Headless.Notifications.Ses

Delivery callbacks from Amazon SES, posted by an Amazon SNS topic. It verifies the SNS signature, confirms the topic's subscription, and updates the send.

### Setup

```bash
dotnet add package Headless.Notifications.Ses
```

```csharp
builder.Services.AddHeadlessNotifications(setup =>
{
    // storage, delivery, and renderer as usual
    setup.UseSesCallbacks(); // binds Headless:Emails:AwsSesWebhook, where TopicArns is required
});

app.MapNotificationCallback("/webhooks/ses", NotificationChannels.Email, SetupNotificationsSes.ProviderName);
```

`UseSesCallbacks` also has `IConfiguration`, `Action<SesWebhookOptions>`, and `Action<SesWebhookOptions, IServiceProvider>` overloads. It registers `SesWebhookVerifier`, so do not call `AddHeadlessSesWebhooks` too. Set up the topic, the configuration set, and the subscription as [Receive SES events over an SNS HTTPS subscription](emails.md#receive-ses-events-over-an-sns-https-subscription) says, but map this endpoint instead of writing one. SES publishes events only for emails sent with a configuration set.

| SES event | `NotificationDeliveryStatus` | `DeliveryFailureCode` |
| --- | --- | --- |
| `Send` | `Sent` | |
| `Delivery` | `Delivered` | |
| `Open`, `Click` | `Opened`, `Clicked` | |
| `Bounce` | `Bounced` | `{bounceType}.{bounceSubType}`, such as `Permanent.General` |
| `Complaint` | `Complained` | The complaint subtype, or else the feedback type, such as `abuse` |
| `Reject`, `Rendering Failure` | `Failed` | `Reject`, `RenderingFailure` |

- **Of the bounces, only permanent ones reach the [failure handler](#delivery-failures):** `bounceType` `Permanent`, not `Transient` or `Undetermined`. Every complaint in the table does too.
- **Accepted without a change (`200`):** `DeliveryDelay`, a bounce with subtype `AutoReply` (an out-of-office reply means the email arrived), a complaint with feedback type `not-spam`, and every event without the callback tag, which belongs to an email sent outside notifications.
- **`503`:** the signing certificate is unavailable or SNS did not confirm the subscription. SNS sends the message again.
- **`404`:** the tag names no send, for example because retention deleted the row. SNS does not retry it.
- **`401` and `400`:** a message of another topic or with a wrong signature, and a body that is not an SNS message.

**Verify:** post a body signed by `SesWebhookTestSigner` and assert `200` and the send's `DeliveryStatus` in `INotificationLedgerInspector`. In AWS, the subscription shows **Confirmed** after you add the endpoint. A missing or malformed `TopicArns` fails the start with `OptionsValidationException`; the ARN of another topic starts, and then every message gets `401`.

---

## Headless.Notifications.Resend

Delivery callbacks from Resend. It verifies the webhook signature and its age, and updates the send.

### Setup

```bash
dotnet add package Headless.Notifications.Resend
```

```csharp
builder.Services.AddHeadlessNotifications(setup =>
{
    // storage, delivery, and renderer as usual
    setup.UseResendCallbacks(); // binds Headless:Emails:ResendWebhook
});

app.MapNotificationCallback("/webhooks/resend", NotificationChannels.Email, SetupNotificationsResend.ProviderName);
```

Add the endpoint on the Webhooks page of the Resend dashboard, and store its signing secret in `Headless:Emails:ResendWebhook:SigningSecret`. The secret starts with `whsec_` and is not the API key. `UseResendCallbacks` also has `IConfiguration`, `Action<ResendCallbackOptions>`, and `Action<ResendCallbackOptions, IServiceProvider>` overloads. The package ships a generated `ConfigurationSchema.json`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

| Resend event | `NotificationDeliveryStatus` | `DeliveryFailureCode` |
| --- | --- | --- |
| `email.scheduled` | `Queued` | |
| `email.sent` | `Sent` | |
| `email.delivered` | `Delivered` | |
| `email.opened`, `email.clicked` | `Opened`, `Clicked` | |
| `email.bounced` | `Bounced` | `{type}.{subType}`, such as `Permanent.General` |
| `email.complained` | `Complained` | |
| `email.failed` | `Failed` | The reason when it is a code, such as `reached_daily_quota` |
| `email.suppressed` | `Failed` | The suppression type |

- **Of the bounces, only permanent ones reach the [failure handler](#delivery-failures):** `type` `Permanent`, not `Transient` or `Undetermined`. `email.complained` does too. `email.suppressed` does not, because Resend already blocked the address.
- **Accepted without a change (`200`):** `email.delivery_delayed`, a bounce with subtype `AutoReply`, any other event type, and every event without the callback tag. Resend disables an endpoint that keeps failing, so emails sent outside notifications must not answer an error.
- **`404`:** the tag names no send. Resend retries it for about a day.
- **`401`:** the signature is missing or wrong, or its timestamp is more than 5 minutes from the host's clock.

**Verify:** sign a body with `ResendWebhookVerifier.ComputeSignature(...)`, post it, and assert `200` and the send's `DeliveryStatus`. A missing secret, or one that is not base64 after `whsec_`, fails the start with `OptionsValidationException`.

---

## Headless.Notifications.Twilio

Delivery callbacks for SMS sent through `UseTwilio`. It verifies `X-Twilio-Signature` with the sender's own options, so it has no options of its own.

### Setup

```bash
dotnet add package Headless.Notifications.Twilio
```

```csharp
builder.Services.AddHeadlessSms(setup =>
    setup.UseTwilio(options =>
    {
        // Sid, AuthToken, and From as usual
        options.StatusCallbackUrl = "https://api.example.com/webhooks/twilio";
        options.StatusCallbackMessageIdQueryParameter = "token"; // NotificationsOptions.CallbackTokenQueryParameter
    })
);
builder.Services.AddHeadlessNotifications(setup =>
{
    // storage, delivery, and renderer as usual
    setup.UseTwilioCallbacks();
});

app.MapNotificationCallback("/webhooks/twilio", NotificationChannels.Sms, SetupNotificationsTwilio.ProviderName);
```

- **Set `StatusCallbackMessageIdQueryParameter` to the value of `CallbackTokenQueryParameter`** (default `token`). Otherwise the callback has no token, and the send is found only by its message SID. That fails for a send of a tenant, and for a callback that arrives before the SID is stored.
- **Name each sender.** `UseTwilioCallbacks()` accepts callbacks of the default sender, and `UseTwilioCallbacks("otp")` those of the sender named `otp`. Call it once per sender; they can share one endpoint.
- **Every sender needs `AuthToken` and `StatusCallbackUrl`.** The host does not start without them, because each callback would get `401`. `StatusCallbackUrl` must be the public URL of the endpoint, since Twilio signs it.
- **Keep the token in the query.** Twilio signs the configured URL and the query, so the package ignores a token from a route value.

| Twilio `MessageStatus` | `NotificationDeliveryStatus` |
| --- | --- |
| `accepted`, `scheduled`, `queued`, `sending` | `Queued` |
| `sent` | `Sent` |
| `delivered` | `Delivered` |
| `read`, or `EventType` `READ` (WhatsApp, RCS) | `Opened` |
| `undelivered`, `failed`, `canceled` | `Failed`, with Twilio's `ErrorCode` as `DeliveryFailureCode` |

Any other status answers `200` without a change. A callback that matches no send answers `404`, also for an SMS sent outside notifications with the same `StatusCallbackUrl`. Set `NotificationCallbackEndpointOptions.NotFoundStatusCode` to `200` to accept those.

**Verify:** send an SMS and assert that the send's `DeliveryStatus` reaches `Delivered`. If every callback gets `401`, compare `StatusCallbackUrl` with the URL in the Twilio request log.

---

## Headless.Notifications.Dashboard

Unified dashboard module (`notifications`, in the Platform product) providing a read-only operator view and HTTP API over `INotificationLedgerInspector`.

### Setup

```bash
dotnet add package Headless.Notifications.Dashboard
```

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
    setup.UseMessagingDelivery();
    setup.UseRenderer<MyTestRenderer>();
});
services.AddNotificationTestHarness();
```

```csharp
var harness = services.GetRequiredService<NotificationTestHarness>();
harness.WasDispatched("user", "u-1", NotificationChannels.Email, NotificationDispatchOutcome.Enqueued).Should().BeTrue();
var record = await harness.WaitForSendStatusAsync(sendId, NotificationSendStatus.Sent, TimeSpan.FromSeconds(5), ct);
```

**Verify:** `NotificationTestHarness.Dispatched` captures every `Enqueued`, `Denied`, and `Duplicate` outcome per recipient and channel, and `WaitForSendStatusAsync` wakes immediately on ledger transitions without polling delays. `GetDispatchedFor(new NotificationReference("order", "42"))` returns every dispatch about one record, and `Attempts` records each completed attempt with its `NotificationType`, `AttemptCount`, `Result`, and `Reference`.
