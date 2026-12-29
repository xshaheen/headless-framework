---
domain: Sequences
packages: Sequences.Abstractions, Sequences, Sequences.Dashboard, Sequences.Sql, Sequences.PostgreSql, Sequences.SqlServer, Sequences.Sqlite
---

# Sequences

> Tenant-scoped, named counters in a relational table that never issue a number twice, in call order unless a fast name opts into block reservation. The fast mode takes a number in its own short write, or from a block of numbers reserved in one write. The gap-free mode takes it inside the caller's unit of work, so a rollback returns the number. Document numbers (`REC-2026-000042`) add a template and a yearly, monthly, daily, or fiscal-year reset. The reported mode follows numbers a device sends, as a replay guard.

## Orientation

Register once with `AddHeadlessSequences` and exactly one provider:

```csharp
builder.Services.AddUnitOfWork(); // the gap-free mode needs a unit of work on the same database
builder.Services.AddHeadlessSequences(setup =>
{
    setup.UsePostgreSql(connectionString); // or setup.UseSqlServer(connectionString) or setup.UseSqlite(connectionString)
    setup.Policy("invoice", new SequencePolicy { Mode = SequenceMode.GapFree });
    setup.Policy("batch", new SequencePolicy { Start = 1000, Step = 10 });
});
```

A counter is identified by the current tenant (`ICurrentTenant.Id`), a name, and an optional partition. Each counter name has one mode:

- **Fast** (the default): inject `ISequenceGenerator` and call `NextAsync` or `ReserveAsync`. The number is committed on its own connection before it returns. If the caller's own transaction later rolls back, that number is never used, which leaves a gap. A fast name can set `BlockSize` to reserve many numbers per database call; see [Blocks](#blocks).
- **Gap-free**: register the name with `Mode = SequenceMode.GapFree` and call `unit.Sequences.NextAsync` on the unit of work that writes the number. The increment runs in the unit's transaction and holds the counter's row lock until the unit ends. A rolled-back unit returns its number to the next caller.
- **Reported**: register the name with `Mode = SequenceMode.Reported` and call `unit.Sequences.AdvanceToAsync(name, value, partition)` with the number a device stamped on its request. The counter keeps the highest value accepted and reports each new one as `Next`, `Skipped` (a gap), or `Stale` (a replay). See [Reported counters](#reported-counters).

```csharp
// Fast: receipts, batch ids, anything where a skipped number is acceptable.
long receipt = await sequences.NextAsync("receipt", partition: "2026", ct);
SequenceRange block = await sequences.ReserveAsync("batch", count: 50, cancellationToken: ct);
foreach (var id in block) { /* block.First .. block.Last, step block.Step */ }

// Gap-free: numbers a regulator audits. Take the number late in the unit.
await unitOfWorkFactory.RunAsync(
    db, // a DbContext through Headless.UnitOfWork.EntityFramework, or a DbConnection
    async (unit, ct) =>
    {
        var invoice = await db.Invoices.SingleAsync(x => x.Id == invoiceId, ct);
        // ... other business writes ...
        invoice.Number = await unit.Sequences.NextAsync("invoice", partition: "2026", ct);
        await db.SaveChangesAsync(ct);
    },
    cancellationToken: ct
);
```

`NextAsync` returns a `long`, and the caller chooses the partition (pass the year for a counter that restarts each year). For a document number, give the policy a `Format` and a `Reset` and call `NextNumberAsync` instead: the period picks the partition and the template formats the text. See [Document numbers](#document-numbers).

```csharp
setup.Policy("receipt", new SequencePolicy
{
    Mode = SequenceMode.GapFree,
    Format = "REC-{yyyy}-{seq:D6}",
    Reset = SequenceReset.Year,
    TimeZone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"),
});

SequenceNumber receipt = await unit.Sequences.NextNumberAsync("receipt", ct); // receipt.Text == "REC-2026-000042"
```

**Verify:** `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for the `<Provider>/headless/Sequences` resource, and a host started before that fails naming it. In a test, a gap-free `NextAsync` in a unit that rolls back hands the same number to the next unit.

## Agent Rules

- Choose the mode per name, and use only that name's entry point. A gap-free name called through `ISequenceGenerator`, or a fast name called through `unit.Sequences`, throws `InvalidOperationException` before any SQL runs. No analyzer catches this at build time, because the name's configured mode decides; the first run of the wrong call throws.
- Use the gap-free mode only for numbers that must have no gaps. It serializes every writer of one counter until each writer's unit commits or rolls back, so its throughput is bounded by transaction length. Take the number as late in the unit as possible.
- When one unit takes several gap-free counters, take them in a fixed order everywhere. Two units taking the same counters in opposite orders deadlock. The gap-free mode never retries inside the caller's transaction, so the unit's owner receives the deadlock.
- Calls on one unit must be sequential. Do not issue two `unit.Sequences` calls on the same unit concurrently (`Task.WhenAll`): they share one connection, which neither Npgsql nor SqlClient allows.
- Run gap-free units at READ COMMITTED, or at READ COMMITTED SNAPSHOT on SQL Server. Stricter isolation fails when another transaction has updated the counter: PostgreSQL REPEATABLE READ or SERIALIZABLE raises `40001`, and SQL Server SNAPSHOT raises update conflict 3960. The error propagates unwrapped, and the unit's owner handles it; `RunAsync(db, …)` under a retrying EF strategy treats it as transient.
- Gap-free calls require a unit on the same database the provider is configured for, with a transaction from that provider. Any other unit is refused before a statement runs.
- In an observed-mode unit (a gap-free call from a domain-event handler during the EF save pipeline's own save), the call marks the unit non-retryable, as `unit.Outbox` and `unit.Jobs` do. A replay would restore a tracked entity carrying a number that the rolled-back counter hands out again. Inside your own `RunAsync(db, …)` block the unit stays replayable, because the replay takes the number again.
- A cancelled call throws `OperationCanceledException` on every provider, including when the cancel interrupts a statement running on SQL Server. The driver's fault is its `InnerException`. Catch `OperationCanceledException`, not `SqlException`, to detect a cancel.
- A fast call cancelled or cut off during its commit may still have consumed a number. Treat that as an ordinary fast-mode gap.
- Set `BlockSize` above 1 only on a fast name whose numbers may come out of call order across hosts and may skip values. Numbers stay unique, but each host hands out its own block, so two hosts interleave, and every unused value of a block is lost on restart, eviction, a policy change, or a period reset. Keep the default 1 for a number readers expect to rise with time. A gap-free or reported policy with a `BlockSize` above 1 fails options validation at startup.
- The tenant is read from `ICurrentTenant` on every call. There is no tenant argument; host code numbering on behalf of a tenant switches with `ICurrentTenant.Change(...)`. With no tenant (`Id` is `null`), calls use the host counter. An empty or whitespace tenant id is refused, so it can never fall into the host counter.
- Names and partitions compare ordinally and case-sensitively: `"INV"` and `"inv"` are two counters. A name may be at most 128 characters, a partition at most 64, and a tenant id at most 128 (`SequenceFieldLimits`). Longer values, a blank name, a whitespace-only partition, and any key part that starts or ends with whitespace throw `ArgumentException` before any SQL runs, so `"acme"` and `"acme "` never share a counter on SQL Server. A key part with a NUL character or an unpaired UTF-16 surrogate throws the same way, because not every provider stores them faithfully. A `null` or empty partition means no partition.
- Create the table at deploy time with `resources provision` (see [Resource provisioning](utilities.md#resource-provisioning)). A host start only verifies it and fails when it is missing. A call against a missing table fails, and on PostgreSQL that failure aborts the caller's unit.
- There is no reset, set, or delete API. Start a new period with a new partition.
- Read a counter's value through `ISequenceInspector`. Never call `NextAsync`, `NextNumberAsync`, or `ReserveAsync` to peek at a counter: each takes a number, and on a gap-free counter that number becomes a real gap. See [Inspecting counters](#inspecting-counters).
- Put every `ISequenceInspector` call behind operator authorization. Inspection ignores `ICurrentTenant` and reads every tenant's counters unless the query sets `TenantId`.
- To give operators a counter screen without writing one, add `dashboard.AddSequences()` from `Headless.Sequences.Dashboard`; see [Headless.Sequences.Dashboard](#headlesssequencesdashboard).
- On SQL Server, first use of a new counter serializes on a per-key transaction-owned `sp_getapplock` rather than a `HOLDLOCK` key-range lock, so creating unrelated counters concurrently in open gap-free units does not block or deadlock across neighboring keys. PostgreSQL and SQL Server both lock only the conflicting key.

## Core Concepts

### Counter key and policy

The stored key is (tenant id, name, partition). The host tenant and "no partition" are both stored as `''`. A `SequencePolicy` sets `Start` (default 1), `Step` (greater than 0, default 1) and `Mode` (default `Fast`). `setup.DefaultPolicy(...)` applies to every name without its own `setup.Policy(name, ...)`.

`Start` is read only when a key's row is created, so changing it never moves an existing counter. A changed `Step` applies from the next call, and the existing counter then mixes both steps.

### Document numbers

`ISequenceGenerator.NextNumberAsync(name)` (fast) and `unit.Sequences.NextNumberAsync(name)` (gap-free) return a `SequenceNumber(Value, Partition, IssuedOn, Text)`, whose `ToString()` is `Text`. The policy decides the rest:

| Policy member | Default | Effect |
| --- | --- | --- |
| `Format` | `null` (the bare value) | Template. `{seq}` is the value and `{seq:D6}` pads it to six digits (widths 1 to 19). `{yyyy}`, `{yy}`, `{MM}`, `{dd}` are the issue date. `{fy}` is the year the fiscal year starts in. `{{` and `}}` write a brace. An unknown token fails options validation at startup, and so does a template that would print one number twice: it must hold exactly one `{seq}`, and the tokens of its reset period (`Year`: `{yyyy}` or `{yy}`; `Month`: also `{MM}`; `Day`: also `{dd}`; `FiscalYear`: `{fy}`). |
| `Reset` | `Never` | `Year`, `Month`, `Day`, or `FiscalYear`. Each period is its own partition (`2026`, `2026-10`, `2026-10-08`, `FY2026`), so the counter starts again from `Start` in each one. Only `NextNumberAsync` picks the period: `NextAsync` and `ReserveAsync` store the partition you pass, or none, under any policy. |
| `FiscalYearStartMonth` | 1 | The month (1 to 12) the fiscal year starts in, for `Reset = FiscalYear` and `{fy}`. With 7, 8 October 2026 is in `FY2026` and 8 March 2027 too. |
| `TimeZone` | UTC | The zone the issue date and period are decided in, so a daily counter starts again at the business's local midnight. Set it in code; a configuration section cannot. |

The date comes from the registered `TimeProvider`, converted into the policy's zone. To show which period a number taken now goes to, or when a counter rolls over, call `policy.PartitionAt(instant)` and `policy.NextResetAt(instant)`. They apply the same calendar, fiscal-year, and time-zone rules as numbering, and both return `null` for `Reset = Never`. `NextResetAt` returns a UTC instant: the local midnight that starts the next period. When a daylight-saving jump skips that midnight, it returns the first instant of the new local date, and when the clock falls back over midnight, the earlier of the two instants. In the gap-free mode, a retry whose first attempt rolled back takes the same number again. A retry that replays a stored response through `Headless.Idempotency.ResponseReplay` returns the number the first attempt committed. Voiding a document is the application's record: the number stays used.

### Reported counters

A device that numbers its own requests, such as a payment terminal's transaction counter, gives a second line of defense behind an idempotency key. When the terminal restarts and loses its keys, it sends a fresh key for a transaction it already sent, and only the device number shows the replay. Register the name with `Mode = SequenceMode.Reported`, and call `unit.Sequences.AdvanceToAsync(name, value, partition: terminalId)` in the unit that records the transaction:

```csharp
var advance = await unit.Sequences.AdvanceToAsync("pos-terminal", request.SequenceNumber, request.TerminalId, ct);

if (advance.Status == SequenceAdvanceStatus.Stale)
{
    return Results.Conflict(); // the same physical transaction may already be recorded
}

if (advance.Status == SequenceAdvanceStatus.Skipped)
{
    logger.LogWarning("Terminal {Terminal} skipped from {Previous} to {Value}", request.TerminalId, advance.Previous, request.SequenceNumber);
    // or throw here to refuse the gap and roll the unit back
}
```

The counter stores the highest value accepted, starting one `Step` below `Start`, so the first expected value is `Start`. `Next` means the value was the next one expected. `Skipped` means it jumped ahead: the counter moves to it, and the caller decides whether a gap only alerts or refuses the request. `Stale` means it was at or below the stored value: nothing changes, and a stale first report on a new counter creates no row in the database. `Previous` is the value accepted before, or `null` for a counter that had accepted none. The counter's row stays locked until the unit ends, so concurrent requests from one device run one at a time, and a rollback leaves the counter where it was, so the device can send the same value again. A reported name refuses `NextAsync`, `NextNumberAsync`, and `ReserveAsync`, and a non-reported name refuses `AdvanceToAsync`.

### Ranges

`ReserveAsync(name, count)` atomically advances the counter by `count * step` and returns a `SequenceRange` with `First`, `Count`, `Step` and `Last`. Enumerating it yields `First, First + Step, …, Last` without allocating. `count` must be at least 1. A `count * step` that cannot fit in a `long` throws `OverflowException` before the database is called. Reserve is fast-mode only.

### Blocks

A fast policy's `BlockSize` (default 1) sets how many values `NextAsync` and `NextNumberAsync` reserve per database call. With `BlockSize = 50`, the first call on a key reserves 50 consecutive values in one write (the same atomic increment `ReserveAsync` uses) and returns the first; the next 49 calls on that key on this host return the rest from memory, without touching the database. Callers racing on an exhausted block wait for one reservation instead of each making their own.

```csharp
setup.Policy("ticket", new SequencePolicy { BlockSize = 50 });
```

- **Unique, not ordered.** A block is reserved atomically, so no other host or block can issue its values. Each host holds its own block of a key, so host A may issue 51 while host B is still issuing 3: across hosts, numbers interleave rather than rise in call order.
- **Unused values become gaps.** A block's remaining values are lost when the process stops, when its key is evicted, when the name's `Step` or `BlockSize` changes, and when a document-number period ends.
- **Never across a reset.** Each reset period is its own partition and so its own key, so a block never spans a reset; the new period's first call reserves a fresh block starting at `Start`.
- **Bounded memory.** `SequencesOptions.MaxCachedBlocks` (default 10,000) caps the keys one host holds a block for. Adding a key past the cap drops the least recently used tenth; each dropped key reserves a fresh block on its next call.
- `ReserveAsync` always reserves its own range from the database, whatever the block size.
- `BlockSize` must be at least 1, and exactly 1 on a gap-free or reported policy: those take each value inside the caller's unit of work.

### Overflow

When an allocation would advance a stored counter past `long.MaxValue`, SQLite throws `OverflowException` and preserves the stored value. PostgreSQL and SQL Server report their native arithmetic errors (`22003` and 8115).

### Inspecting counters

Inject `ISequenceInspector` to show counters to an operator, for example in a dashboard; the unified dashboard's Sequences module already does (see [Headless.Sequences.Dashboard](#headlesssequencesdashboard)). Every call is one read-only statement with no transaction: it never takes, reserves, or changes a number, and does not wait on a gap-free unit's row lock (see the engine notes below for the exceptions).

```csharp
SequenceCounterPage page = await inspector.ListCountersAsync(
    new SequenceCounterQuery { TenantId = "acme", Mode = SequenceMode.GapFree, CurrentPartitionsOnly = true, Limit = 50 },
    ct);

foreach (SequenceCounter counter in page.Items)
{
    // counter.Key (tenant, name, partition), counter.Value, counter.UpdatedAt, counter.Policy,
    // counter.IsCurrentPartition, counter.LastNumber ("REC-2026-000042"), counter.NextResetAt
}

// Pass page.Next as After for the next page; it is null on the last page.
SequencePartitionPage periods = await inspector.ListPartitionsAsync(new SequencePartitionQuery { TenantId = "acme", Name = "invoice" }, ct);
SequenceCounterSummary summary = await inspector.GetSummaryAsync(new SequenceSummaryQuery { TenantId = "acme" }, ct);
```

| Call | Returns |
| --- | --- |
| `ListCountersAsync(SequenceCounterQuery)` | One page of counters in key order (tenant id, name, partition), in the database's binary key order. That order can differ from .NET ordinal order for characters outside the Basic Multilingual Plane. `Next` is the key to pass as `After`. |
| `ListPartitionsAsync(SequencePartitionQuery)` | One page of one name's partitions in one tenant, newest partition first. `Next` is the partition to pass as `Before`. |
| `GetSummaryAsync(SequenceSummaryQuery)` | `Total`, `Fast`, `GapFree`, and `Reported` counts, and `NextResetAt`, the earliest next reset of the registered policies and the default policy. |

Filters, all optional and combined:

- `TenantId`: an exact tenant id, or `""` for the host scope. `null` reads every tenant.
- `Name`: an exact counter name.
- `Search`: text the name or the tenant id contains, matched literally (`%` and `_` match themselves), ignoring case for ASCII letters only. A non-ASCII letter matches only as typed. At most 128 characters.
- `Mode`: the mode of the policy each name resolves to now (its registered policy, else the default policy). Modes are never stored, so changing a name's policy moves its counters to the new mode.
- `CurrentPartitionsOnly`: for a resetting policy, only the partition it chooses now. A policy with `Reset = Never` keeps every partition, so reported counters partitioned by device stay visible. A partition the caller chose under a resetting policy (a device id on a monthly name) is never the policy's period, so it is not current and this filter drops it.

What each counter shows:

- `IsCurrentPartition` is `false` for a closed period, whose `Value` is the period's final value. It is always `true` under a policy that never resets.
- `LastNumber` is `Value` formatted with the policy's `Format`, or `null` for a reported policy or one with no format. Its date is `UpdatedAt` in the policy's zone when that date is inside the partition's period, otherwise the period's first day. Under a policy that never resets, the date is `UpdatedAt` and can differ from the date the number was printed with.
- `Value` of a fast policy with `BlockSize` above 1 is the end of the last reserved block, not the last number a host handed out.
- `UpdatedAt` comes from the database clock.

Limits and engine differences:

- `Limit` is 1 to 200 (default 50); outside that range the call throws `ArgumentOutOfRangeException`. An invalid tenant id, name, partition, or search term (including a search term containing a NUL character or an unpaired UTF-16 surrogate) throws `ArgumentException`, and an undefined `Mode` throws `InvalidEnumArgumentException`, before any SQL runs.
- `GetSummaryAsync` stops counting at 10,000 counters. Past that, `Capped` is `true` and the counts cover the first 10,000 in key order.
- On PostgreSQL and SQLite, a counter an open gap-free unit is writing shows its last committed value. SQL Server skips that counter (`READPAST`), so a page or a count can miss it until the unit ends. `READPAST` skips row locks only, so on SQL Server an inspection still waits behind a page or table lock an open unit holds.
- On SQLite with the default rollback journal, an inspection waits while a writer commits, and a long read delays that commit. Set `PRAGMA journal_mode=WAL` on the database so reads and commits never wait on each other.
- There is no write, reset, or edit member. Inspection reads only.

**Verify:** after `NextAsync("receipt")` in tenant `acme`, `ListCountersAsync(new SequenceCounterQuery { TenantId = "acme", Name = "receipt" })` returns one counter with `Value` 1, and a second read leaves the value unchanged. In a test, assert the counter's value before and after inspection.

## Choosing a Provider

| Provider | Use when | Avoid when | Trade-off |
| --- | --- | --- | --- |
| `Headless.Sequences.PostgreSql` | The application's units of work run on PostgreSQL | Units run on SQL Server | One `INSERT … ON CONFLICT DO UPDATE` per call, locking only the counter's key |
| `Headless.Sequences.SqlServer` | The application's units of work run on SQL Server | Units run on PostgreSQL | Existing counters take point `UPDLOCK`s; first use of a new key serializes through a per-key transaction-owned `sp_getapplock` without range locks |
| `Headless.Sequences.Sqlite` | Embedded or single-host applications whose units run on a SQLite file | Many processes or threads number concurrently | Every call, fast or gap-free, holds the database write lock for its whole transaction, so all writers to the file serialize |

The provider must sit on the database the gap-free units run on. The counters are rows in that database, written inside the unit's transaction.

---

## Headless.Sequences.Abstractions

Consumer contracts: `ISequenceGenerator`, `SequenceRange`, `SequenceNumber`, `SequenceAdvance`, `SequenceAdvanceStatus`, `SequenceMode`, and the `unit.Sequences` accessor on `IUnitOfWork`.

### Setup

```bash
dotnet add package Headless.Sequences.Abstractions
```

Reference it from code that takes numbers. Registration lives in `Headless.Sequences` and the provider packages.

**Verify:** nothing to verify alone. Reading `unit.Sequences` throws `InvalidOperationException` naming `AddHeadlessSequences` when no provider is registered.

### Design and runtime behavior

- `ISequenceGenerator.NextAsync(name, partition, ct)` returns the counter's next value. `ReserveAsync(name, count, partition, ct)` returns a consecutive `SequenceRange`. `NextNumberAsync(name, ct)` returns a `SequenceNumber`. All three are fast-mode only.
- `unit.Sequences` (namespace `Headless.UnitOfWork`) returns a facade bound to the unit, and repeated reads on one unit return the same instance. Its `NextAsync(name, partition, ct)` and `NextNumberAsync(name, ct)` are gap-free only. Its `AdvanceToAsync(name, value, partition, ct)` → `SequenceAdvance(Status, Previous)` is reported-only.
- `unit.Sequences` throws `InvalidOperationException` naming `AddHeadlessSequences` when no provider registered the feature.

---

## Headless.Sequences

Registration, policies, key resolution, and the provider seam.

### Setup

```bash
dotnet add package Headless.Sequences
```

Applications reach it through a provider package; call `AddHeadlessSequences` as shown in [Orientation](#orientation).

**Verify:** `AddHeadlessSequences` throws `InvalidOperationException` when no provider or more than one is chosen, and an invalid policy fails options validation at host start. In a test, two `NextAsync` calls on one name return values one `Step` apart.

### Configuration

| Builder member | Effect |
| --- | --- |
| `Policy(name, SequencePolicy)` | Sets one name's start, step, mode, and document-number format, reset, fiscal-year start month, and time zone |
| `DefaultPolicy(SequencePolicy)` | Sets the policy of every unregistered name (default: fast, start 1, step 1) |
| `ConfigureOptions()` / `ConfigureOptions(IConfiguration)` / `ConfigureOptions(Action<SequencesOptions>)` / `ConfigureOptions(Action<SequencesOptions, IServiceProvider>)` | Binds `Headless:Sequences` (`SequencesOptions.SectionPath`), a custom section, or configures in code: sets `DefaultPolicy`, `Policies`, and `MaxCachedBlocks` |

The calls run in the order you write them, and a later call overrides an earlier one. To keep policies in `appsettings.json`, call `setup.ConfigureOptions()`:

```json
{
  "Headless": {
    "Sequences": {
      "Policies": {
        "invoice": { "Mode": "GapFree", "Format": "INV-{yyyy}-{seq:D6}", "Reset": "Year" }
      }
    }
  }
}
```

- **Set a time zone in code.** Configuration cannot express `SequencePolicy.TimeZone`, and a value for it is ignored. Register the zone with `setup.Policy(...)` or `setup.DefaultPolicy(...)` before `setup.ConfigureOptions()`, and the policy keeps it.
- **Spell a policy name exactly as your code does, in every configuration source.** Configuration keys ignore case and counter names do not. When `appsettings.json` has `invoice` and an environment variable has `INVOICE`, only one spelling gets the policy, and a call with the other uses the default policy.
- **Set the policy of a name that contains `:` in code.** `:` separates configuration keys, so a section cannot hold that name.

`Headless.Sequences` ships a generated `ConfigurationSchema.json` for `appsettings.json` completion. See [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion).

`SequencePolicy.BlockSize` (default 1) and `SequencesOptions.MaxCachedBlocks` (default 10,000) control block reservation; see [Blocks](#blocks).

A policy with `Step` of 0 or less, a reported policy whose `Start - Step` falls below `Int64.MinValue`, a `BlockSize` below 1 or, on a gap-free or reported policy, above 1, an unknown `Format` token or unbalanced brace, a `Format` without exactly one `{seq}` or without its reset period's date tokens, or a `FiscalYearStartMonth` outside 1 to 12 fails options validation at startup, as does a `MaxCachedBlocks` below 1.

### Design and runtime behavior

- `AddHeadlessSequences` requires exactly one `Use…` provider call and throws when there are none or several, or when it is called twice.
- It registers `ISequenceGenerator` and the gap-free unit-of-work feature as singletons, and `TimeProvider.System` unless the host registered a `TimeProvider`. It also registers the async-local `CurrentTenant` as the `ICurrentTenant` fallback, so `ICurrentTenant.Change(...)` works with no other tenancy registration. A real tenancy registration wins.
- A gap-free call checks the arguments, the name's mode, the unit's state, and the unit's database and transaction before it writes. A refused call runs no statement and leaves the unit retryable.
- It registers `ISequenceInspector` as a singleton. Inspection reads through `ISequenceCounterReader`, which each provider registers, and never resolves `ICurrentTenant` or a numbering service.
- `ISequenceStore` is the numbering provider seam, and `ISequenceCounterReader` the inspection one. Applications call neither.

---

## Headless.Sequences.Dashboard

The Sequences module of the unified dashboard: a read-only view of every stored counter across host and tenant scopes, with its value, last formatted number, partition, policy, and next reset, and the partitions of its name. Use it instead of writing the operator screen [Inspecting counters](#inspecting-counters) describes.

Read [dashboards.md](dashboards.md) for the shell, its authentication modes, and the production security boundary. [dashboards/sequences-module.md](dashboards/sequences-module.md) lists the endpoints, their query parameters, the counter id, and the `400`, `404`, and `503` answers.

### Setup

```bash
dotnet add package Headless.Sequences.Dashboard
```

```csharp
using Headless.Dashboard;
using Headless.Sequences;

builder.Services.AddHeadlessSequences(setup => setup.UsePostgreSql(connectionString));
builder.Services.AddHeadlessDashboard(dashboard => dashboard
    .WithHostAuthentication(host => host.ViewPolicy = "ops.view")
    .AddSequences());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapHeadlessDashboard();
```

**Verify:** start the host. Without `AddHeadlessSequences(...)` it fails to start naming that call. With it, the Platform tab shows Sequences with the number of stored counters, and a signed-in viewer's `GET /headless/api/sequences/counters` answers `200` with them.

### Runtime behavior

- Every read goes through `ISequenceInspector`, so opening the screen never takes a number. The module has no command and no route that changes a counter.
- The screen shows every tenant's counters. Give its view policy only to operators who may see every tenant's numbering.
- The list filters by mode, by scope (every tenant, the host scope, or one exact tenant id), by current partition, and by text in the name or tenant id. The filters live in the URL, and `?open=<id>` opens one counter.
- A counter whose name has no registered policy reads Default policy, because its mode comes from `SequencesOptions.DefaultPolicy`.
- A failing counter store answers `503` with `The sequence store is unavailable.` and the screen shows the error, never a zero count.
- The engine notes under [Inspecting counters](#inspecting-counters) apply: SQL Server skips a counter an open gap-free unit is writing, and SQLite needs WAL mode so reads never wait on a commit.

---

## Headless.Sequences.Sql

The relational counter store the PostgreSQL, SQL Server, and SQLite providers share.

### Setup

```bash
dotnet add package Headless.Sequences.Sql
```

Each relational provider package references it, so applications install the provider instead.

**Verify:** see the provider's Verify step.

### Design and runtime behavior

- Each call is one upsert that creates the counter row on first use and adds the step on every later use, returning the value it wrote.
- Each inspection call is one `SELECT` on its own connection with no transaction, over a table reference that never waits on a locked row, and retries a transient fault.
- `RelationalSequencesOptions` is the options base every relational provider's options derive from (`PostgreSqlSequencesOptions`, `SqlServerSequencesOptions`, `SqliteSequencesOptions`): `ConnectionString`, `CommandTimeout` (positive, at most 1 hour; default 30 seconds), `Schema`, and `TableName`.

---

## Headless.Sequences.PostgreSql

PostgreSQL storage for both modes.

### Setup

```bash
dotnet add package Headless.Sequences.PostgreSql
```

```csharp
builder.Services.AddHeadlessSequences(setup => setup.UsePostgreSql(connectionString));
// or reuse the connection from services.AddPostgreSqlSql(connectionString): setup.UsePostgreSql();
// or bind options: setup.UsePostgreSql(builder.Configuration.GetSection("Sequences"));
// or: setup.UsePostgreSql(options => { options.ConnectionString = cs; options.Schema = "numbering"; });
```

The parameterless overloads (`UsePostgreSql()`, `UseSqlServer()`, `UseSqlite()`) bind `Headless:Sequences:{Provider}` (`PostgreSqlSequencesOptions.SectionPath`, `SqlServerSequencesOptions.SectionPath`, `SqliteSequencesOptions.SectionPath`) when present and fall back to the shared `Add*Sql` connection when `ConnectionString` is not set there; see [sql.md § Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features) and [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion). Each relational sequences provider ships a generated `ConfigurationSchema.json` for `appsettings.json` completion.

Gap-free units begin over a PostgreSQL connection or an EF `DbContext` (`AddUnitOfWork()` or the EF unit-of-work package).

**Verify:** `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for the `PostgreSql/headless/Sequences` resource (the schema and a configured table name change the name). A host started before that fails, naming the resource and `resources provision`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | required unless `DataSource` is set | The database that holds the counters and that gap-free units must run on |
| `DataSource` | `null` | Caller-owned `NpgsqlDataSource` (not disposed by Headless). Takes precedence over `ConnectionString`; inherited by parameterless `UsePostgreSql()` when `AddPostgreSqlSql` uses a data source |
| `CommandTimeout` | 30 seconds | Also bounds how long a gap-free call waits for another unit's row lock |
| `Schema` / `TableName` | `headless` / `sequences` | Validated as PostgreSQL identifiers, with `pk_<TableName>` within 63 UTF-8 bytes. Sequences has no `ConfigureStorage`; the schema is a provider option. `headless` is the schema every Headless feature shares |

### Design and runtime behavior

- Each call is one `INSERT … ON CONFLICT (tenant_id, name, partition) DO UPDATE … RETURNING`, so concurrent first calls on a new key never collide. Key columns use `COLLATE "C"`.
- The fast path opens its own connection and runs the one statement with no explicit transaction, so concurrent callers of one counter wait only for the statement. It retries a transient fault (a deadlock, `40P01`, a serialization conflict, `40001`, or anything Npgsql reports as transient, except a statement that ran past `CommandTimeout`) on a fresh connection up to 3 attempts, waiting a jittered delay (`n × 10–50 ms` before retry `n`, on the registered `TimeProvider`) between them. A retried fault may come after the server applied the statement; that value was never returned, so the retry leaves a gap, never a duplicate. The statement runs at the server's default isolation level; a stricter default than READ COMMITTED can turn racing first calls on a new key into `40001`, which the retry absorbs within its 3 attempts.
- The gap-free path runs on the unit's own connection and transaction, with no retry. A failed or cancelled statement aborts the caller's PostgreSQL transaction, so the unit can then only roll back.
- The table is a step `resources provision` applies through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts). It is recorded in `headless_schema_history` as `Sequences/1` (`Sequences:<table>/1` for a configured table name). Do not drop the table by hand without deleting those rows, or provisioning will not recreate it.

---

## Headless.Sequences.SqlServer

SQL Server storage for both modes.

### Setup

```bash
dotnet add package Headless.Sequences.SqlServer
```

```csharp
builder.Services.AddHeadlessSequences(setup => setup.UseSqlServer(connectionString));
// or reuse the connection from services.AddSqlServerSql(connectionString): setup.UseSqlServer();
```

The parameterless overloads (`UsePostgreSql()`, `UseSqlServer()`, `UseSqlite()`) bind `Headless:Sequences:{Provider}` (`PostgreSqlSequencesOptions.SectionPath`, `SqlServerSequencesOptions.SectionPath`, `SqliteSequencesOptions.SectionPath`) when present and fall back to the shared `Add*Sql` connection when `ConnectionString` is not set there; see [sql.md § Shared connection and schema for storage features](sql.md#shared-connection-and-schema-for-storage-features) and [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion). Each relational sequences provider ships a generated `ConfigurationSchema.json` for `appsettings.json` completion.

Gap-free units begin over a SQL Server connection or an EF `DbContext` (`AddUnitOfWork()` or the EF unit-of-work package).

**Verify:** `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for the `SqlServer/headless/Sequences` resource (the schema and a configured table name change the name). A host started before that fails, naming the resource and `resources provision`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | required | The database that holds the counters and that gap-free units must run on |
| `CommandTimeout` | 30 seconds | Also bounds how long a gap-free call waits for another unit's locks |
| `Schema` / `TableName` | `headless` / `Sequences` | Validated as SQL Server identifiers, with `pk_<TableName>` within PostgreSQL's 63-byte cross-provider limit. Sequences has no `ConfigureStorage`; the schema is a provider option. `headless` is the schema every Headless feature shares |

### Design and runtime behavior

- Each call is one batch: a seeked `IF EXISTS (… WITH (UPDLOCK, ROWLOCK, FORCESEEK))` updates an existing counter in place, and an absent key serializes through a per-key transaction-owned `sp_getapplock` before re-checking and inserting (avoiding `HOLDLOCK` key-range locks that deadlock disjoint keys). A caller transaction running `SET XACT_ABORT ON` is safe: the batch never relies on catching a duplicate key.
- Key columns use a binary (`_BIN2`) collation, so names compare ordinally, as on PostgreSQL. Inspection folds A-Z on both sides of a search (`TRANSLATE`, which needs SQL Server 2017 or later), so it still ignores ASCII case, and it reads with `READPAST`, so it skips a counter an open unit is writing. The clustered primary key is exactly `(TenantId, Name, Partition)`, serving the seeked upsert and enforcing uniqueness.
- The fast path opens its own connection and sends the increment as one command that opens and commits its own READ COMMITTED transaction under `SET XACT_ABORT ON`, so a call costs one round trip and concurrent callers of one counter wait only for that command. Both settings stay on the fast path's own pooled connection, which the pool resets before reuse. It retries a transient fault (a deadlock, 1205, a snapshot update conflict, 3960, a lock timeout, 1222, or a connection fault EF Core's SQL Server retry set covers) on a fresh connection up to 3 attempts, waiting a jittered delay (`n × 10–50 ms` before retry `n`, on the registered `TimeProvider`) between them. A retried fault may come after the server committed the command; that value was never returned, so the retry leaves a gap, never a duplicate.
- The gap-free path runs the plain batch on the unit's own connection and transaction with no retry, and leaves the session's `XACT_ABORT` setting as the caller set it. With `XACT_ABORT ON`, a timeout or cancellation rolls back the caller's transaction.
- A call cancelled through its token throws `OperationCanceledException` on both paths, with the driver's `SqlException` as its `InnerException`, because SqlClient reports a command it cancelled as a `SqlException`. Catch `OperationCanceledException`, not `SqlException`.
- The table and its clustered key are a step `resources provision` applies through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts). It is recorded in `headless_schema_history` as `Sequences/1` (`Sequences:<table>/1` for a configured table name).

---

## Headless.Sequences.Sqlite

SQLite storage for both modes.

### Setup

```bash
dotnet add package Headless.Sequences.Sqlite
```

```csharp
builder.Services.AddHeadlessSequences(setup => setup.UseSqlite("Data Source=app.db"));
// or reuse the connection from services.AddSqliteSql(connectionString): setup.UseSqlite();
```

Give it a database file: every call and the schema runner open their own connections, so a private `:memory:` database would vanish between them.

Gap-free units begin over a SQLite connection (`AddUnitOfWork()`).

**Verify:** `dotnet MyApp.dll resources provision -k Schema` reports `Ok` for the `Sqlite/headless/Sequences` resource. A host started before that fails, naming the resource and `resources provision`.

### Configuration

| Option | Default | Notes |
| --- | --- | --- |
| `ConnectionString` | required | The database file that holds the counters and that gap-free units must run on |
| `CommandTimeout` | 30 seconds | Also bounds how long a call waits for another writer's lock |
| `Schema` / `TableName` | `headless` / `sequences` | Validated as PostgreSQL-style identifiers, with `pk_<TableName>` within 63 UTF-8 bytes. SQLite has no schemas, so the table is named `<schema>_<table>` (`headless_sequences`) |

### Design and runtime behavior

- Each call is an `UPDATE … RETURNING` of an existing counter, else an `INSERT … RETURNING` of a new one, in one batch. Both run under the database write lock, which the transaction takes when it begins (`BEGIN IMMEDIATE`), so concurrent first calls on a new key never collide. Key columns are `TEXT` with SQLite's binary collation, so names compare ordinally.
- A gap-free unit holds the write lock from its begin to its commit, so a second unit waits at its own begin, not only at the counter row, and every other writer to the file waits too. Keep gap-free units short.
- The fast path opens its own connection and retries `SQLITE_BUSY` and `SQLITE_LOCKED` raised before the commit in a fresh transaction, up to 3 attempts. The driver already waited out its busy timeout (`Default Timeout`, 30 seconds) before raising either.
- The table is a step `resources provision` applies through the [schema runner](sql.md#schema-runner-apply-verify-and-deploy-time-scripts) and records in `<schema>_headless_schema_history` as `Sequences/1` (`Sequences:<table>/1` for a configured table name).

