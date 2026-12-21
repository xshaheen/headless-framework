# Headless.Notifications.Dashboard

The Notifications module of the Headless dashboard: a read-only view of the notification send ledger across host and tenant scopes, with per-status counts, filtered keyset paging, and single-send detail inspection.

## Why use this package

Support and operations engineers need to know whether an order email, SMS, or push notification was accepted, denied by channel policy, failed permanently, or left in an ambiguous `Unknown` state. This module reads `INotificationLedgerInspector` without dispatching, retrying, or exposing callback tokens, filters sends by scope, tenant, event, notification type, channel, recipient, locale, send status, and delivery status, and opens any send's outcome, delivery callbacks, failure details, and fenced lease metadata in a detail panel. It is embedded in the host and served by `Headless.Dashboard` under its base path and sign-in.

## Install

```bash
dotnet add package Headless.Notifications.Dashboard
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationsdashboard)
- [Dashboards guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/dashboards/notifications-module.md#notifications-module)
