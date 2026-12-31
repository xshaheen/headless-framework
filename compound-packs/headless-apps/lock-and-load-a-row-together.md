---
title: A row that is locked and then changed is loaded by the locking query
applies_when:
  - adding or changing a row lock, FOR UPDATE, or UPDLOCK
  - reading a row, deciding from it, and saving it while another request may change it
  - creating a row only when it does not exist yet
tags: [entity-framework, row-locks, concurrency]
---

Lock and load in one tracked query: `ForUpdate()`, or `ForNoKeyUpdate()` on PostgreSQL for a parent row. Load nothing of that row in the unit before it.

- An entity the context already tracks keeps its old values after the lock. A save then compares against stale data and can leave a concurrent change in place. When an earlier read cannot move, call `ReloadAsync` after the lock.
- A row that does not exist locks nothing, so another transaction can still insert it. Protect it with a unique index or `unit.TransactionLocks`.
- Lock the same rows in the same order on every path. Opposite orders deadlock.
- Do not write `FOR UPDATE` or `UPDLOCK` by hand in `FromSql`. A composed query drops the lock.

Flag a lock query followed by a separate load of the same row, and a lock that is expected to hold a row that may be missing.

Details: [Row-lock queries](../../docs/llms/orm.md#row-lock-queries).
