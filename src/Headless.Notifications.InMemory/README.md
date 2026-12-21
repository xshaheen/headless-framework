# Headless.Notifications.InMemory

In-process send-ledger storage provider for `Headless.Notifications`, backed by `TimeProvider` and `RowLeaseRules`. Intended for tests and local development only.

## Why use this package

Register `setup.UseInMemory()` inside `AddHeadlessNotifications` when running unit tests or local development without PostgreSQL or SQL Server.

## Install

```bash
dotnet add package Headless.Notifications.InMemory
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationsinmemory)
