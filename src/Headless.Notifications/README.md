# Headless.Notifications

Notification dispatch runtime for Headless: at-most-once send ledger with `FencedRows` leases, enlisted `unit.Notifications` and autonomous `INotificationDispatcher`, delivery through Messaging or Jobs, Jobs abandonment sweep, HTTP-agnostic webhook callback pipeline, and built-in Email, SMS, and Push channel senders.

## Why use this package

Install this package together with one storage provider (`Headless.Notifications.PostgreSql`, `Headless.Notifications.SqlServer`, or `Headless.Notifications.InMemory`) to register `AddHeadlessNotifications` in your host.

## Install

```bash
dotnet add package Headless.Notifications
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotifications)
