# Headless.Notifications.SqlServer

SQL Server send-ledger storage provider for `Headless.Notifications`.

## Why use this package

Register `setup.UseSqlServer(...)` inside `AddHeadlessNotifications` to persist the `NotificationSends` ledger in SQL Server with `FencedRows` leases, `SchemaContribution` provisioning, and enlisted `unit.Notifications` transactions.

## Install

```bash
dotnet add package Headless.Notifications.SqlServer
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationssqlserver)
