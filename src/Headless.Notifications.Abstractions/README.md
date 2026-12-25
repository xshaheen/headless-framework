# Headless.Notifications.Abstractions

Contracts for the Headless notification dispatch layer: send-ledger models, `INotificationDispatcher`, the enlisted `unit.Notifications` unit-of-work accessor, channel-choice policy and three-state preference merge, send-time address lookup (`INotificationRecipientResolver`) and template rendering (`INotificationRenderer`), delivery-status callback verification, and read-only ledger inspection (`INotificationLedgerInspector`).

## Why use this package

Reference this package from domain and application libraries that dispatch notifications, implement channel policies, render templates, or verify delivery-status webhooks without taking a dependency on a storage provider or the Messaging/Jobs runtime.

## Install

```bash
dotnet add package Headless.Notifications.Abstractions
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationsabstractions)
