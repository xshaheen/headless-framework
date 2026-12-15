# Headless.AuditLog.Abstractions

Defines the audit log contracts for tracking entity changes and recording business events with their original timestamps, structured payloads and optional enrichment metadata.

## Why use this package

Provides a provider-agnostic audit log API for representing field-level entity changes and explicit events (PII reveals, cross-tenant access, etc.) without binding consumers to a capture engine or storage implementation.

## Install

```bash
dotnet add package Headless.AuditLog.Abstractions
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Audit Log guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/audit-log.md#headlessauditlogabstractions)
