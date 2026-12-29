# Headless.UnitOfWork.EntityFramework

EF Core provider for Headless units of work.

## Why use this package

Gives a plain EF Core `DbContext` the two unit-of-work entry points it needs: an execution-strategy-safe block (`RunAsync(db, …)` begins the transaction, runs your code, commits, and drains everything enlisted inside) and an observed enlist (`Enlist(db, transaction)`, for code that owns its own commit edge). Misuse is loud: a block on a context that already has a transaction or tracked entities throws a message that names the remedy. No interceptor, no options configuration, no startup gate — the unit of work owns its commit edge, so nothing needs to observe EF's transaction events.

## Install

```bash
dotnet add package Headless.UnitOfWork.EntityFramework
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Unit of Work guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/unit-of-work.md#headlessunitofworkentityframework)
