---
title: Permission grants that belong to a unit of work are written on that unit
applies_when:
  - granting, revoking, or deleting permissions in the same operation as other database writes
  - creating or deleting a user, role, or workspace together with its permission grants
  - changing permission grant rows directly
tags: [permissions, unit-of-work, caching]
---

Inside a unit of work, write grants through `unit.Permissions`. The grant then commits or rolls back with the other rows, and the grant cache changes only after the commit.

- An injected `IPermissionManager` write commits on its own connection before it returns, so it stays when the unit rolls back.
- After `unit.Permissions` wrote a user or role, do not write the same one through `IPermissionManager` in that unit. The two connections wait for each other until the command times out.
- Never change grant rows with EF Core or raw SQL. The cache keeps the old answer for hours.

Outside a unit of work, use `IPermissionManager`.

Details: [Writing grants inside a unit of work](../../docs/llms/permissions.md#writing-grants-inside-a-unit-of-work).
