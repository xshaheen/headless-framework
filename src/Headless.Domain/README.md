# Headless.Domain

Core domain-driven design building blocks: entities, aggregate roots, value objects, auditing, event contracts, and the in-process domain event dispatcher.

## Why use this package

Provides building blocks for implementing DDD patterns: entities with identity, aggregate roots with domain events, value objects, auditing interfaces, and event contracts. `AddHeadlessDomainEventDispatcher` registers the `IDomainEventDispatcher` that resolves in-process handlers from the DI container.

## Install

```bash
dotnet add package Headless.Domain
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Core guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/core.md#headlessdomain)
