---
title: Code that relies on its own commit or rollback passes RejectAmbient
applies_when:
  - adding or changing a helper, service, or command that opens a unit of work with RunAsync
  - calling a command or service that opens a unit of work from inside another unit
  - handling a failure or a refusal inside a unit of work
tags: [unit-of-work, transactions, entity-framework]
---

`IUnitOfWorkFactory.RunAsync` on a context or connection that already carries a live unit joins it: the block runs in the owner's transaction and cannot commit or roll back by itself.

- When the code needs its own unit (a lock order taken first, a rollback of its own writes, a record that must commit now), pass `UnitOfWorkScopeOption.RejectAmbient`. `RunAsync` then throws before the block runs. Do not write the check by hand.
- When the code may join, report failure by returning a failed `Result` from the block. That marks the owner's unit rollback-only, so nothing in it commits. A `bool`, a tuple, or an exception the owner catches does not mark the unit, and the owner commits what the joined block wrote.
- A caller reads the result of a command it runs inside its unit and returns that error. It never infers success from the absence of an exception.

Flag a block that relies on its own rollback but neither passes `RejectAmbient` nor returns a failed `Result`, and a caller that ignores the result of a joined command.

Details: [Return an error from a block](../../docs/llms/unit-of-work.md#return-an-error-from-a-block).
