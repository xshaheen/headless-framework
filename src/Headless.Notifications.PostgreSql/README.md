# Headless.Notifications.PostgreSql

PostgreSQL send-ledger storage provider for `Headless.Notifications`.

## Why use this package

Register `setup.UsePostgreSql(...)` inside `AddHeadlessNotifications` to persist the `notification_sends` ledger in PostgreSQL with `FencedRows` leases, `SchemaContribution` provisioning, and enlisted `unit.Notifications` transactions.

## Install

```bash
dotnet add package Headless.Notifications.PostgreSql
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Notifications guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/notifications.md#headlessnotificationspostgresql)
