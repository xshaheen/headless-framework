---
domain: Testing
packages: Testing, Testing.Database, Testing.AspNetCore, Testing.Testcontainers, EntityFramework.Testing
---

# Testing

> Test base classes, an ASP.NET Core test host, Docker-backed fixtures, and tenant-isolation assertions for an application's xUnit v3 tests.

## Orientation

Pick the package by the kind of test you write:

| Package | Use for | Main types |
| --- | --- | --- |
| `Headless.Testing` | Unit tests | `TestBase`, `Bounded()`, `Eventually`, `AddTestTimeProvider()`, `TimerSignalingFakeTimeProvider`, `SwitchableOptions<TOptions>`, `AddSwitchableOptions()`, `TestCurrentUser`, `TestCurrentTenant`, `TelemetryRecorder`, `RecordingLoggerProvider`, `StubHttpMessageHandler`, `ProblemDetailsHttpAssertions`, `TenantWorld`, `TenantIsolationHttpAssertions` |
| `Headless.Testing.Database` | Database reset between integration tests (PostgreSQL, SQL Server, SQLite) | `DatabaseReset`, `DatabaseResetOptions`, `DatabaseTable`, `DatabaseResetEngine`, `PostgreSqlResetStrategy` |
| `Headless.Testing.AspNetCore` | Integration tests of an ASP.NET Core host | `HeadlessTestServer<TProgram>`, `WebApplicationFactory.CreateClient(IPAddress)` |
| `Headless.Testing.AspNetCore` | Unit tests of a host's composition, without Docker | `WebApplicationFactory.ValidateCompositionAsync()` |
| `Headless.Testing.Testcontainers` | Integration tests that need a real database, cache, broker, or blob store | `HeadlessPostgreSqlFixture`, `HeadlessSqlServerFixture`, `HeadlessRedisFixture`, `HeadlessRabbitMqFixture`, the other fixtures, and `SqlServerQueryStore` |
| `Headless.EntityFramework.Testing` | EF Core tenant-isolation assertions and deterministic command/race/fault test interceptors | `TenantIsolationDbAssertions`, `DbCommandRecorderInterceptor`, `RecordedDbCommand`, `SaveChangesRaceInterceptor`, `DbCommandRaceInterceptor`, `SaveChangesFailureInterceptor`, `DbCommandFailureInterceptor`, `DbTransactionFailureInterceptor` |
| `Headless.Messaging.Testing` | Asserting published, consumed, and faulted messages | `MessagingTestHarness`, documented in [messaging.md](messaging/test-harness.md#headlessmessagingtesting) |
| `Headless.Emails.Testing` | Script email responses and check retries | [RecordingEmailSender](emails.md#headlessemailstesting) |
| `Headless.Sms.Testing` | Script SMS responses and check retries | [RecordingSmsSender](sms.md#headlesssmstesting) |

The packages build on xUnit v3, AwesomeAssertions (a FluentAssertions fork), Bogus, and `Microsoft.Extensions.TimeProvider.Testing`. Write the application's tests on the same stack.

The default integration setup is one xUnit collection fixture that owns a `HeadlessTestServer<Program>` and any container fixtures, plus an `IntegrationTestBase : TestBase` that resets shared state before each test.

## Agent Rules

- Derive test classes from `TestBase`. It gives `Logger` (written to the test's output), `Faker` (Bogus), and `AbortToken` (the running test's cancellation token). Pass `AbortToken` to every async call.
- Bound every wait on a signal that another thread, timer, or handler completes with `.Bounded()`: `await released.Task.Bounded()`. An unbounded `await` turns one regression into a hang of the whole test run. The limit is a ceiling for a stuck wait, so do not tighten it to assert speed.
- Poll state that raises no signal, such as a row's status or a counter, with `Eventually.UntilAsync(...)`, not a `while (...) await Task.Delay(...)` loop: `await Eventually.UntilAsync(ct => store.GetStatusAsync(id, ct), s => s == Status.Done)`. It bounds the wait and fails naming the last value it read. Prefer `.Bounded()` whenever the code under test completes a signal. The poll waits real time, so do not pass it the `FakeTimeProvider` that drives the code under test.
- To control the app clock, use `FakeTimeProvider`. In a container, call `services.AddTestTimeProvider()`. In a `HeadlessTestServer`, call `App.AdvanceTime(...)` or `App.SetTime(...)`. Do not write a clock wrapper: `TimeProvider` is the abstraction.
- Resolve the fake clock as `TimeProvider`, not as `FakeTimeProvider`: `(FakeTimeProvider)provider.GetRequiredService<TimeProvider>()`. The concrete type is not registered.
- When the code under test waits on the clock from another thread or loop, advance only after its timer exists: use `TimerSignalingFakeTimeProvider` and await `WaitForTimerAsync(...)` or `WhenTimerCreated(...)` before `Advance(...)`. Do not write a local `FakeTimeProvider` subclass that overrides `CreateTimer` to signal.
- A `FakeTimeProvider` alone cannot move a database or Redis clock. For PostgreSQL Jobs and Messaging, opt in to the [PostgreSQL test clock](#postgresql-test-clock). Keep real time for reconnects, I/O timeouts and store expiry tests that need the actual server clock.
- For ASP.NET Core integration tests, use `HeadlessTestServer<TProgram>`, not a hand-wired `WebApplicationFactory<TProgram>`. Wrap it for project helpers. Do not reimplement its clock, database reset, or scope execution.
- To vary an options object across tests on a shared host without booting a variant, register `services.AddSwitchableOptions<TOptions>()` (or `AddSwitchableOptions(initialValue)`) and scope each test's override with `using (options.Use(overrideValue))`. Do not boot a `DeriveAsync` host just to toggle one options value.
- To run a database-free host test (middleware, routing, rate limits, CORS, OpenAPI, wire serialization) without Postgres or other stores, start `HeadlessTestServer<TProgram>` with `setupResources: false, seed: false, verifyResources: false, waitForWarmup: false` (or call `services.DisableResourceStartupChecks()` on a `WebApplicationFactory<TProgram>`). Do not disable individual resource kinds by hand.
- To run a test against a host configured differently, call `await using var variant = await App.DeriveAsync(...)`. Never call `App.Factory.WithWebHostBuilder(...)`: that host skips the warm-up wait, readiness checks, shared clock, own host name, and database reset, and stays alive until the fixture is disposed.
- To run code as a tenant in an integration test, call `App.ExecuteScopeAsync(sp => ..., tenantId: "t1")`. Do not open `ICurrentTenant.Change(...)` by hand around a scope: a throwing action then leaks the tenant into the next test unless you add the `try`/`finally` yourself.
- To test code that reads the client IP, send the request through `App.CreateClient(IPAddress.Parse("10.0.0.7"))`. Do not fake it with an `X-Forwarded-For` header: the in-memory server sets no remote address, and that header counts only when the application's forwarded-headers settings trust the sender.
- To wait for a log line that another thread, a hosted service, or a handler writes, `await logs.WaitForEntryAsync(entry => ..., timeout, AbortToken)`. Do not poll `logs.Entries` with `Eventually` or a delay loop: the wait completes on the `Log` call itself.
- To assert an error response, `await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(response, HttpStatusCode.UnprocessableEntity, "g:must_be_not_empty", "name", AbortToken)`. Do not deserialize the body and search `errors` by hand: the framework puts codes in three shapes, and the assertion reads all of them and quotes the body when it fails.
- Share the test server through an xUnit collection fixture, not a class fixture. Reset shared state from `IntegrationTestBase.InitializeAsync()` so tests run in any order.
- `ResetDatabaseAsync()` clears database rows, the host's in-memory caches, and its cached data keys. Reset distributed caches, other singleton state, the `MessagingTestHarness` (`App.Services.ResetMessagingHarnessAsync()`), ambient tenant and user scopes, and external fakes yourself.
- Assert EF-persisted timestamps with `Should().BeCloseTo(expected, TimeSpan.FromMicroseconds(1))`, not exact equality. The column stores fewer digits than a .NET tick.
- Use `MessagingTestHarness` to assert messages. Do not query the outbox table: a direct-published message never enters it.
- Expect a `RunAsync` block and a transactional-inbox consumer to run twice in a `Development` or `Test` host. Assert what was committed, not how many times a fake was called. See [Rehearsed blocks and consumers](#rehearsed-blocks-and-consumers).
- For tenant isolation, use `TenantWorld`, `TenantIsolationDbAssertions`, and `TenantIsolationHttpAssertions`. Do not hand-roll a forged-claim test: tenant resolution already rejects a principal whose tenant claim disagrees with the resolved tenant.
- Use `Headless.Testing.Testcontainers` only in integration tests. It needs a running Docker engine.
- To assert the SQL or plan SQL Server ran, read the test database's Query Store with `SqlServerQueryStore`. Do not query `sys.dm_exec_query_stats`, `sys.dm_exec_sql_text`, or `sys.dm_exec_query_plan`: they scan every database on the server, and on a shared container they fail while another test process's database goes offline or is dropped.

---

## Headless.Testing

Base classes, waits, clock and context fakes, telemetry recording, and assertions for unit tests.

### Setup

```bash
dotnet add package Headless.Testing
```

```csharp
using Headless.Testing.Tests;

public sealed class OrderServiceTests : TestBase
{
    [Fact]
    public async Task should_create_order()
    {
        // given
        var sut = new OrderService(Logger);
        var customer = Faker.Person.FullName;

        // when
        var result = await sut.CreateAsync(customer, AbortToken);

        // then
        result.Should().NotBeNull();
    }
}
```

**Verify:** the test runs under `dotnet test`, and lines written through `Logger` appear in that test's output.

### API

| Member | Namespace | Behavior |
| --- | --- | --- |
| `TestBase` | `Headless.Testing.Tests` | `Logger`, `LoggerFactory`, `LoggerProvider`, `Faker`, and the static `AbortToken`. Override `InitializeAsync()` for per-test setup and `DisposeAsyncCore()` for teardown; call the base method. |
| `task.Bounded(timeout?)` | `System.Threading.Tasks` (no `using` needed) | Waits for a `Task`, `Task<T>`, `ValueTask`, or `ValueTask<T>` for at most `HeadlessTestTaskExtensions.DefaultTimeout` (30 seconds) or the given limit, and until the running test is cancelled. On expiry it throws `TimeoutException` naming the awaited expression: `Waited 30 s for 'released.Task', which did not complete.` A `TimeoutException` the task throws itself passes through unchanged. |
| `Eventually.UntilAsync(...)` | `Headless.Testing` | Probes a condition, or reads a value until it satisfies a condition, every `Eventually.DefaultInterval` (10 ms) or the given `interval`, for at most `HeadlessTestTaskExtensions.DefaultTimeout` (30 seconds) or the given `timeout`, and until the running test or the given `cancellationToken` is cancelled. The value overloads return the first value that passed. On expiry it throws `TimeoutException` naming the probe and the last value: `Waited 30 s for '_ => store.CountAsync()' to satisfy 'n => n == 3'; the last of 41 probe(s) returned 2.` An async probe receives a token cancelled at the limit, so a probe that hangs ends the wait too. Probe exceptions propagate. `timeProvider` is the poll's own clock and defaults to `TimeProvider.System`. |
| `services.AddTestTimeProvider()` | `Headless.Testing.DependencyInjection` | Removes every `TimeProvider` registration, registers a `FakeTimeProvider` as `TimeProvider`, and returns it. It replaces the `TimeProvider.System` default that provider packages register. |
| `SwitchableOptions<TOptions>` | `Headless.Testing` | Thread-safe mutable options holder implementing `IOptions<TOptions>`, `IOptionsSnapshot<TOptions>`, and `IOptionsMonitor<TOptions>`. Exposes `DefaultValue`, `CurrentValue` (get/set), `Set(value)`, `Reset()`, scoped `Use(value)` (tracks active scopes so out-of-order disposal removes only its own scope and keeps the top active scope; `Set`, `Reset`, and `CurrentValue =` clear open scopes), and live `OnChange` notifications (notifying every listener and re-notifying on `Use` rollback). |
| `services.AddSwitchableOptions(...)` | `Headless.Testing.DependencyInjection` | Replaces `IOptions<TOptions>`, `IOptionsSnapshot<TOptions>`, and `IOptionsMonitor<TOptions>` with one `SwitchableOptions<TOptions>` singleton and registers `SwitchableOptions<TOptions>` itself. Pass an explicit `initialValue` or existing `SwitchableOptions<TOptions>` to get the handle back, or call the parameterless overload `AddSwitchableOptions<TOptions>()` to initialize `DefaultValue` from `IOptionsFactory<TOptions>` (keeping configuration bindings, post-configure callbacks, and validators). |
| `TimerSignalingFakeTimeProvider` | `Headless.Testing` | A `FakeTimeProvider` that reports every timer created or re-armed via `ITimer.Change` (skipping inert `Timeout.InfiniteTimeSpan` creations and disarms), so a test advances the clock only after the timer it means to fire exists; an advance that lands first is lost. `WhenTimerCreated(dueTime)` and `WhenTimersCreated(count)` also match timers created before the call, and `WatchForTimer(dueTime)` matches only a later one; all three return the signal, so await it with `.Bounded()`. `WaitForTimerAsync(...)` consumes armed timers in creation order (including repeated `CancelAfter` re-arms), each once (the next one, the next with a given due time, or the next matching a predicate under one shared deadline) and returns the due time, and `TryTakeTimer(out dueTime)` takes one without waiting. `AdvanceOnTimerAsync(delta)` consumes one timer and then advances, and `AdvanceUntilAsync(done, step)` repeats that until `done` holds, returning promptly if `done` turns true while waiting. The `...Async` waits fail after `HeadlessTestTaskExtensions.DefaultTimeout`. `TimersCreated` counts them. |
| `RetryFactAttribute`, `RetryTheoryAttribute` | `Headless.Testing.Retry` | Run the test up to `MaxRetries` total attempts (default 3) and report the last failure. A retry hides a race in the code under test, so reserve them for a dependency you do not control. |
| `AlphaTestsOrderer` | `Headless.Testing.Order` | Orders test cases alphabetically by method name: `[TestCaseOrderer(typeof(AlphaTestsOrderer))]`. |
| `TestCurrentUser`, `TestCurrentTenant` | `Headless.Testing` | Settable `ICurrentUser` and `ICurrentTenant` for unit tests. `TestCurrentUser` gates `UserId`, `AccountId`, `AccountType`, and `Roles` on `IsAuthenticated` and stays consistent with `Principal` claims. `TestCurrentTenant.Change(id, name)` opens an async-local, order-safe scope matching production `CurrentTenant`. |
| `TestHelpers` | `Headless.Testing` | `CreateXUnitLoggerFactory(...)`, a shared `JsonSerializerOptions`, and `PrettyPrintJson()`. |
| `RecordedTestActivity.Start()` | `Headless.Testing` | Starts a fully recorded `Activity` on a private source and makes it `Activity.Current`, so a test asserts span tags without an OpenTelemetry pipeline. Dispose it to stop it. |
| `TelemetryRecorder(sourceName, spans, metrics)` | `Headless.Testing` | Records the stopped activities (including spans started with a string `parentId`) and meter measurements (including `RawTags` in emission order) of one named source through `Activities`, `Measurements`, and `Of(instrument)`. See [Telemetry assertions](#telemetry-assertions). |
| `TelemetryRecorder.ForMeterFactory(meterFactory, meterName)` | `Headless.Testing` | Records only the measurements of the meter named `meterName` that `meterFactory` created, such as one host's `IMeterFactory`. It records no spans. See [Counting one host's measurements](#counting-one-hosts-measurements). |
| `RecordingLoggerProvider` | `Headless.Testing` | Thread-safe in-memory `ILoggerProvider` capturing `RecordedLogEntry` items (structured `Properties`, `OriginalFormat`, `Rendered` text, and async-local `Scopes` tracked across categories and shared hosts), with `CreateLogger<T>()` for direct unit tests. `Dispose()` is a no-op so shared hosts keep recording; `Clear()` resets entries. `WaitForEntryAsync(predicate, timeout, cancellationToken)` returns the first entry that matches. See [Waiting for a log entry](#waiting-for-a-log-entry). |
| `StubHttpMessageHandler` / `RecordedHttpRequest` | `Headless.Testing` | Thread-safe `HttpMessageHandler` that eagerly captures every request (method, URI, case-insensitive request/content headers, exact raw `BodyBytes`, and decoded text `Body` with UTF-8 fallback for unknown charsets, without making non-seekable `StreamContent` replayable across retries) and answers via a sync/async delegate, canned status/body, `FromException(...)`, or `FromSequence(...)`. Honors cancellation, sets `response.RequestMessage`, and exposes `CallCount`, `Requests`, and `Clear()`. |
| `ThrowErrorAsync(error)` | `AwesomeAssertions.Specialized` | Asserts an async call throws an exception that carries an equal `Error`: `await act.Should().ThrowErrorAsync(OrderErrors.NotFound())`. Errors compare by kind, codes, and messages, never by `Params`. Assert a returned error with `error.Should().Be(...)`. |
| `AllBeSecretHashes(algorithmId)` | `AwesomeAssertions.Collections` | Asserts a string collection, such as a queried hash column, holds only PHC-encoded secret hashes of one algorithm. A failure names the index and the reason, never the value. See [hashing.md](hashing.md). |
| `faker.NullableBool()` | `Bogus` | A random `bool?`. |
| `ProblemDetailsHttpAssertions.ShouldBeProblemAsync(response, statusCode, errorCode, field?, cancellationToken)` | `Headless.Testing` | Asserts a response is a framework problem with that status and error code, on that field when given. See [Asserting a problem response](#asserting-a-problem-response). |
| `TenantWorld`, `TenantIsolationHttpAssertions` | `Headless.Testing` | See [Tenant isolation](#tenant-isolation). |

### Controllable time

```csharp
using Microsoft.Extensions.Time.Testing;

var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
var service = new ExpirationService(timeProvider); // takes a TimeProvider

timeProvider.Advance(TimeSpan.FromDays(30));
var isExpired = service.IsExpired(); // true
```

To put the fake clock in a container:

```csharp
using Headless.Testing.DependencyInjection;

var services = new ServiceCollection();
services.AddMyFeature();

var timeProvider = services.AddTestTimeProvider(); // the registered FakeTimeProvider

var provider = services.BuildServiceProvider();
timeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
```

The fake clock is the app clock: the authority for when something happened (audit fields, `CreatedAt`, logs). Ownership time, such as lease, lock, and TTL expiry, belongs to the store's clock. To prove code that decides ownership does not read the app clock, set the `FakeTimeProvider` far from real time and assert the behavior does not change.

### Waiting for a log entry

Use `WaitForEntryAsync` when the code under test logs from another thread, such as a hosted service, a message handler, or a timer callback:

```csharp
using var logs = new RecordingLoggerProvider("MyApp.Billing");
// register logs with the host or the ILoggerFactory under test, then trigger the work

var entry = await logs.WaitForEntryAsync(
    e => e.Level == LogLevel.Warning && e.OriginalFormat == "Invoice {InvoiceId} retried",
    TimeSpan.FromSeconds(10),
    AbortToken
);
entry["InvoiceId"].Should().Be(42);
```

- An entry recorded before the call counts, so the wait completes at once when one already matches. `Clear()` the provider first when an earlier entry must not count.
- The wait completes on the `Log` call that records the match. It never polls.
- `timeout` runs on real time, not on the `FakeTimeProvider` the host uses, because logging threads run in real time. Pass `Timeout.InfiniteTimeSpan` to wait only on `cancellationToken`.
- On expiry it throws `TimeoutException` with the number of recorded entries that did not match. Cancellation throws `OperationCanceledException`.
- The predicate runs on the logging thread for each new entry. Keep it cheap. A predicate that throws fails the wait with that exception and never fails the code that logged.

**Verify:** the awaited call returns the entry, and a wait for a message the code never logs throws `TimeoutException` after `timeout`.

### Asserting a problem response

Use `ProblemDetailsHttpAssertions.ShouldBeProblemAsync` to check a framework error response in one call:

```csharp
using System.Net;
using Headless.Testing;

using var response = await client.PostAsJsonAsync("/orders", new { name = "" }, AbortToken);

await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
    response,
    HttpStatusCode.UnprocessableEntity,
    "g:must_be_not_empty",
    field: "name",
    cancellationToken: AbortToken
);
```

- The response must answer `statusCode` with content type `application/problem+json`.
- The code counts wherever the framework puts one: the single `error` that answers such as 401, 403, 404, 409, and 428 carry, or the `errors` map of a 422 validation problem. Omit `field` to accept the code anywhere.
- `field` names a key of the 422 `errors` map. Every validation failure is keyed by its camelCase property path, such as `name` or `address.street`. That includes an `Error.Validation(...)`, returned or thrown: a field written as `nameof(request.Name)` answers under `name`. The match is exact, so `"Name"` does not match `name`. Only a 422 carries fields, so naming a field on any other problem fails.
- Codes match exactly, including app codes such as `orders:already_shipped`.
- Every failure message quotes the body. A missing code or field also lists the codes the body carries, grouped by field.
- The body stays readable after the call, so you can assert more of it, such as an error's `params`.
- A Development host that answers exceptions with the developer error page sends HTML, not a problem. Run the test host as `Test`, as for the [HTTP assertion](#http-assertion).

**Verify:** the call passes for the response you expect, and fails with a message that quotes the body when you change `errorCode` to a code the endpoint does not return.

### Telemetry assertions

Use `TelemetryRecorder` instead of a hand-written `ActivityListener` that appends to a `List`. Listeners are process-wide, so tests running in parallel fire the callback on their own threads, and the recorder's queues are safe for that. The recorder still receives those tests' telemetry for the same source name. Filter assertions by a tag unique to the test, or run the class in a non-parallel collection. To count one host's measurements, use `TelemetryRecorder.ForMeterFactory` instead.

Call `recorder.Observe()` to read observable instruments such as gauges. Each call appends the current readings to `Measurements`. Counters and histograms record as the application emits them. With `metrics: false`, `Observe()` does nothing.

Call `recorder.Clear()` between phases to discard measurements and stopped activities. It keeps subscriptions active and leaves instruments and earlier snapshots unchanged. Finish any work from the first phase before clearing so late callbacks cannot enter the second phase.

#### Counting one host's measurements

Use `TelemetryRecorder.ForMeterFactory` when a test asserts a total, such as rows written or requests denied, and other tests or hosts in the process emit the same meter. Framework packages create their meters through the host's `IMeterFactory`, so the host's factory tells its measurements apart from every other host's. Do not write a `MeterListener` that filters on `Meter.Scope` yourself.

```csharp
using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.Testing;

using var host = await StartHostAsync(); // the host under test
using var capture = TelemetryRecorder.ForMeterFactory(
    host.Services.GetRequiredService<IMeterFactory>(),
    AuditLogDiagnostics.MeterName
);

await writer.WriteAsync(new AuditLogWriteRequest { Action = "orders.shipped" }, AbortToken);

capture.Of("headless.audit_log.rows.written").Sum(m => m.Value).Should().Be(1);
```

- Create the recorder before the code under test runs. A measurement recorded before it starts is not captured.
- A meter with the same name that another `IMeterFactory` created, or that code constructed with `new Meter(...)`, is not recorded.
- The recorder records no spans, because an `ActivitySource` has no owning host. Use the constructor to record spans.
- Every instrument value type is recorded as a `double` in `Measurement.Value`. A `decimal` with more than about 15 significant digits, or a `long` beyond 2^53, is rounded, so assert such a value with a tolerance.
- Dispose the recorder to stop listening.

**Verify:** the total matches the work the test did while another test emits the same instrument on its own host.

### Configuration

None.

---

## Headless.Testing.Database

First-party dirty-table database resetter for PostgreSQL, SQL Server, and SQLite. Discovers the schema once in `DatabaseReset.CreateAsync` and clears only tables holding rows on each `ResetAsync` call, with native `CancellationToken` support and zero ASP.NET Core, EF Core, or database-driver dependencies.

### Setup

```bash
dotnet add package Headless.Testing.Database
```

```csharp
using Headless.Testing.Database;
using Npgsql;

await using var connection = new NpgsqlConnection(connectionString);
await connection.OpenAsync(AbortToken);

var reset = await DatabaseReset.CreateAsync(
    connection,
    hostServices, // preserves dialect history tables and SchemaContribution.HostStateTables
    new DatabaseResetOptions
    {
        TablesToPreserve = [new DatabaseTable("app", "countries")],
    },
    AbortToken
);

await reset.ResetAsync(connection, AbortToken);
```

**Verify:** after `ResetAsync`, tables written by the test contain 0 rows, preserved and history tables keep their rows, and identity/sequence values continue counting.

### Options (`DatabaseResetOptions`)

| Property | Default | Effect |
| --- | --- | --- |
| `Engine` | `DatabaseResetEngine.Auto` | Auto-detects PostgreSQL (`NpgsqlConnection`), SQL Server (`SqlConnection`), or SQLite (`SqliteConnection`), including decorated connections exposing `InnerConnection`/`WrappedConnection`. Set explicitly for custom `DbConnection` wrappers. |
| `PostgreSqlStrategy` | `PostgreSqlResetStrategy.ReplicaDelete` | Strategy used on PostgreSQL. Ignored on SQL Server and SQLite. |
| `TablesToPreserve` | empty | Tables whose rows survive a reset, such as startup reference data. A `DatabaseTable` without a schema matches the name in every schema. |
| `SchemasToInclude` | empty | When non-empty, discovers and resets only tables in these schemas, leaving sibling schemas untouched for logical isolation on a shared database (assuming sibling schemas do not declare `ON DELETE CASCADE` or, under `DirtyTruncate`, any foreign key referencing a reset table). Ignored on SQLite. |
| `SchemasToExclude` | empty | Excludes schemas from discovery. Wins over `SchemasToInclude` when both name a schema. Ignored on SQLite. |
| `TableFilter` | `null` | Optional predicate `Func<DatabaseTable, bool>` narrowing which tables this resetter owns (for example prefix-isolated runs sharing one schema or SQLite file). History and preserved tables are still kept even when the predicate returns `true`. |
| `PreserveHostStateTables` | `true` | Keeps host-state tables declared by `SchemaContribution.HostStateTables` when created with `IServiceProvider`. Disable only when the test restores host state and clears cached keys before reuse. |
| `CommandTimeout` | `null` | Optional per-command timeout override; defaults to the driver's command timeout. |
| `ConnectionProvider` | `null` | Required for `HeadlessTestServer<TProgram>.ConfigureDatabaseReset`; unused for standalone `DatabaseReset`. |
| `MaxAttempts` | `3` | Total attempts per reset, including the first. Set to `1` to disable retries. Standalone `DatabaseReset.ResetAsync` retries deadlocks and lock contention (`40P01`, SQL Server `1205`, SQLite `BUSY`/`LOCKED`) up to this count; `HeadlessTestServer.ResetDatabaseAsync` retries all transient failures with fresh connections. |
| `RetryDelay` | 100 ms | Real-time wait after a failed attempt, numbered from 1. Return `TimeSpan.Zero` to retry immediately. Negative delays are rejected. |
| `AdditionalTransientExceptionFilter` | `null` | Adds a provider-specific transient exception to the retry set. |

### Engine behavior

- **PostgreSQL (`ReplicaDelete`, default):** one round trip in one transaction. Runs `SET LOCAL row_security = off;`, probes every owned table in a single `ARRAY[CASE WHEN EXISTS ...]` expression, and only when at least one table holds rows sets `SET LOCAL session_replication_role = replica;` and deletes the dirty tables. Avoids `ACCESS EXCLUSIVE` locks and background-poller deadlocks, handles foreign-key cycles, skips clean tables, never cascades into preserved tables, handles declarative partitioned tables (emitting `ONLY` on plain tables so classic table inheritance does not leak into preserved children), excludes extension-owned tables, and fails loudly (`42501`) when an RLS policy hides rows. Requires superuser or `GRANT SET ON PARAMETER session_replication_role` (PostgreSQL 15+).
- **PostgreSQL (`DirtyTruncate`):** locks all owned tables in deterministic `ACCESS EXCLUSIVE` order, probes with `SET LOCAL row_security = off;`, and runs one `TRUNCATE TABLE ... CASCADE` over dirty tables. Works without `session_replication_role` privilege. Note that `CASCADE` also empties any preserved or filtered-out table (including tables in sibling schemas) whose foreign key references a dirty reset table.
- **PostgreSQL (`OrderedDelete`):** deletes only dirty tables in foreign-key topological order with `SET LOCAL row_security = off;`, without `session_replication_role` or `ACCESS EXCLUSIVE` locks. Foreign keys declared on leaf partitions map to their partition root for ordering, and delete order follows transitive `ON DELETE CASCADE` paths across preserved or filtered-out tables. Throws `InvalidOperationException` at `CreateAsync` if resettable tables form a foreign-key cycle, including cycles crossing a cascading preserved or filtered-out table (even when the tables are empty). Because foreign-key triggers remain enabled, an `ON DELETE CASCADE` or `ON DELETE SET NULL` foreign key from a preserved or filtered-out table to a dirty reset table still fires.
- **SQL Server:** discovers tables and system-versioned temporal tables (`temporal_type = 2`) from database-scoped `sys.tables` and `sys.foreign_keys` (safe on shared containers). Deletes dirty tables in topological order (`IF EXISTS (SELECT 1 FROM [s].[t]) DELETE FROM [s].[t];`), following transitive `ON DELETE CASCADE` paths across preserved or filtered-out tables, with zero `Sch-M` locks on acyclic tables. Foreign-key cycles (including cycles crossing a cascading preserved or filtered-out table) are isolated into strongly connected components (ignoring already-disabled foreign keys) and only disable and re-enable the specific enabled in-cycle foreign-key constraints plus any enabled bridge foreign keys from cycle tables to non-resettable tables reachable via `ON DELETE CASCADE` from the cycle when a table in the cycle holds rows, preserving each constraint's original trust state (`WITH CHECK` or `WITH NOCHECK`) and leaving disabled constraints and `CHECK` constraints untouched. Dirty or previously disabled temporal tables (or their history tables) automatically have `SYSTEM_VERSIONING` toggled `OFF`, cleared, and restored `ON` in `finally` with their finite `HISTORY_RETENTION_PERIOD` preserved (guarded on live temporal state so a retry recovers cleanly). Because acyclic constraints remain enabled, `ON DELETE CASCADE` / `ON DELETE SET NULL` foreign keys from preserved or filtered-out tables still fire.
- **SQLite:** discovers tables from `pragma_table_list` (`schema = 'main'`, `type IN ('table', 'virtual')`, excluding `sqlite_%` internal tables with `ESCAPE '\'` and virtual-table shadow tables). Probes dirty tables in chunked `UNION ALL EXISTS` queries (zero write lock or WAL churn when clean). When dirty, reads `PRAGMA foreign_keys`, turns it `OFF` **outside** the transaction, deletes dirty tables in one transaction, and restores the original `PRAGMA foreign_keys` state in `finally`.
- **Preserved child referencing a dirty reset table:**

| Engine / Strategy | Effect on a preserved (or filtered-out) table referencing a dirty reset table |
| --- | --- |
| PostgreSQL `ReplicaDelete` / SQLite | Preserved rows stay untouched (foreign-key checks are bypassed during the reset). |
| PostgreSQL `OrderedDelete` / SQL Server | Foreign-key constraints remain active: `NO ACTION`/`RESTRICT` fails with an FK violation; `ON DELETE CASCADE`/`SET NULL` fires on the preserved table, and transitive `ON DELETE CASCADE` paths through preserved or filtered-out tables are folded into delete ordering and cycle detection. |
| PostgreSQL `DirtyTruncate` | `TRUNCATE ... CASCADE` empties the referencing table whenever its referenced reset table held rows. |
- **Sequences and identities:** none of the engines restart sequences or identities, so IDs keep counting across resets.
- **Cancellation:** `CancellationToken` flows natively into every discovery and reset command without closing the caller's connection.

### Tables a reset preserves

| Tables | Kept | Why |
| --- | --- | --- |
| `__EFMigrationsHistory`, `headless_schema_history` in every schema, and each registered feature's history table under the name its dialect uses (on SQLite, `<schema>_headless_schema_history`) | Always | They record schema work the reset leaves in place. Without `headless_schema_history`, the next host on the database (a `DeriveAsync` variant) replays every schema step against existing tables. |
| Host-state tables that framework features declare | When `PreserveHostStateTables` is `true` (default) | The host depends on feature, permission and setting definitions, feature and permission groups, [Encryption keys and scopes](encryption.md#headlessencryption), and coordination membership (`coordination_node_generation`, `coordination_descriptor`, and `coordination_liveness`). |
| `TablesToPreserve` | Always | Your own tables. |

Everything else is cleared, including Messaging's outbox and inbox, Jobs, idempotency, audit, and sequence tables. Jobs keeps its tables in your `DbContext` and declares no host-state table, so cron definitions written by its seeder are cleared unless you add the cron-job table to `TablesToPreserve`.

The overload without `IServiceProvider` keeps only `__EFMigrationsHistory`, `headless_schema_history`, and `TablesToPreserve`, which on SQLite misses schema-prefixed history tables. Pass the host's root `IServiceProvider` whenever a host owns the database.

---

## Headless.Testing.AspNetCore

`HeadlessTestServer<TProgram>`: an integration-test host over `WebApplicationFactory<TProgram>` with a fake clock, scope helpers, warm-up and readiness waits, and database reset.

### Setup

```bash
dotnet add package Headless.Testing.AspNetCore
```

```csharp
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Npgsql;

[CollectionDefinition(nameof(IntegrationTestCollection))]
public sealed class IntegrationTestCollection : ICollectionFixture<TestFixture>;

public sealed class TestFixture : IAsyncLifetime
{
    public HeadlessTestServer<Program> App { get; } = new();

    public async ValueTask InitializeAsync()
    {
        App.ConfigureDatabaseReset(options => options.ConnectionProvider = _ => new NpgsqlConnection("..."));

        await App.InitializeAsync();
    }

    public async Task ResetStateAsync()
    {
        // Drain messaging first: the database reset deletes the outbox and inbox rows the harness waits on.
        await App.Services.ResetMessagingHarnessAsync(); // Headless.Messaging.Testing, when the host uses it
        await App.ResetDatabaseAsync();
    }

    public async ValueTask DisposeAsync() => await App.DisposeAsync();
}

[Collection(nameof(IntegrationTestCollection))]
public abstract class IntegrationTestBase(TestFixture fixture) : TestBase
{
    protected TestFixture Fixture { get; } = fixture;
    protected HeadlessTestServer<Program> App => Fixture.App;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await Fixture.ResetStateAsync();
    }
}
```

**Verify:** `App.InitializeAsync()` completes, and `App.Services.GetRequiredService<TimeProvider>()` is a `FakeTimeProvider`. A host whose gating warm-ups do not finish fails the fixture with a `TimeoutException` naming each pending warm-up. A missing resource fails it with the host's startup error.

### What the server does on start

`InitializeAsync()` starts the host, not the constructor. Fixture types call `App.InitializeAsync()` from their own `InitializeAsync()`. Reading `App.Factory`, `App.Services`, or `CreateClient()` before it completes throws `InvalidOperationException` ("Server not initialized").

On start, the server does these steps in order:

1. Runs `configureTestServices` with a default fake clock unless you supplied `InitialTimeProvider`. An explicit clock takes precedence over both service and host configuration. It also gives the host its own name (see [Host name](#host-name)).
2. Runs the deploy steps that `AddDeployStepsOnStartup` runs: it provisions every resource and runs every seeder, through `TryAddDeployStepsOnStartup`. Pass `setupResources: false` or `seed: false` to skip either step. An application that registers the startup deploy steps itself keeps its own choice. To provision only some kinds, such as the broker topology of a host whose login may not create the other resources, configure the steps in `configureTestServices`, which runs after the default: `services.AddDeployStepsOnStartup(o => { o.Resources = ResourceStartupAction.Provision; o.ResourceKinds = ["NatsJetStream"]; o.Seed = false; })`. Set every option there, because each one it leaves keeps the value from `setupResources` and `seed`, or the default when both are `false`. See [utilities.md](utilities.md#resource-provisioning) and [utilities.md](utilities.md#database-seeders).
3. Waits for every warm-up that gates readiness, up to `warmupTimeout` (default 60 seconds). See [utilities.md](utilities.md#warm-up).
4. Runs each `AddReadinessCheck` probe in registration order, each under its own timeout (default 30 seconds). A probe that times out throws `TimeoutException`.

### Host name

Every `HeadlessTestServer` has its own `IHostIdentityAccessor.HostName`, so two servers that share a database or Redis are two Coordination cluster nodes. A host that registers no identity gets one.

- When your application and delegates leave the host name to discovery, the server appends `-server-` and a random token to the discovered name.
- A host name that differs from the discovered one is kept. Two servers you give the same name are one node.

### API

| Member | Behavior |
| --- | --- |
| `InitialTimeProvider` | Set in the object initializer to start on a specific clock, including during provisioning and seeding. The default fake starts at 2000-01-01 UTC. |
| `TimeProvider` | The clock the host resolves after initialization. Readiness checks that need the clock should resolve `TimeProvider` from their `IServiceProvider` parameter. |
| `AdvanceTime(TimeSpan)`, `SetTime(DateTimeOffset)` | Move the fake clock and return the resulting UTC time. Both throw `InvalidOperationException` when the host runs on another clock. |
| `ExecuteScopeAsync(...)` | Runs a delegate in a new DI scope, optionally with a `ClaimsPrincipal` or as a tenant (`tenantId:`). Returns the delegate's result when it has one. See [Running a scope as a tenant](#running-a-scope-as-a-tenant). |
| `CreateClient()` | An `HttpClient` to the in-memory server. |
| `CreateClient(remoteIpAddress, options)` | An `HttpClient` whose requests reach the application with `HttpContext.Connection.RemoteIpAddress` set to `remoteIpAddress`. `options` defaults to the options `CreateClient()` uses. Also available as an extension method directly on `WebApplicationFactory<TEntryPoint>` in `Microsoft.AspNetCore.Mvc.Testing`. See [Client IP](#client-ip). |
| `AddReadinessCheck(check, timeout)` | Adds a post-start probe (accepting `IServiceProvider`, or `IServiceProvider` and a `CancellationToken` cancelled when `timeout` elapses). Call it before `InitializeAsync()`. |
| `ConfigureDatabaseReset(configure)` | Turns on first-party database reset via `Headless.Testing.Database`. Call it before `InitializeAsync()`. Reset is off until you call it. |
| `ResetDatabaseAsync(cancellationToken)` | Clears application tables, then the host's in-memory caches and cached data keys. See [Database reset](#database-reset). |
| `DeriveAsync(configureTestServices, configureWebHost, configureHost, timeProvider)` | Starts an initialized variant host with its own host name, on this server's clock or on `timeProvider`. See [Varying host settings per test](#varying-host-settings-per-test). |
| `EndpointAssertions.ShouldBeValid(services, configure)` | Fails once with every endpoint that clashes with another, every Minimal API request type that does not bind as declared, and, on request, every mediator request without a validator and every error code an endpoint answers but does not declare. See [Endpoint checks](#endpoint-checks). |
| `factory.ValidateCompositionAsync(scopedServiceTypes, validateScope, cancellationToken)`, `HeadlessWebApplicationFactoryExtensions.ValidateCompositionAsync<TProgram>(configure, ...)` | Checks that the application's host composes without starting it. See [Validating composition without starting](#validating-composition-without-starting). |
| `services.AddRateLimiterRelease()` | Lets a disposed host leave memory when the application calls `UseRateLimiter`. Call it only on a host you start from your own `WebApplicationFactory<TProgram>`. See [Host release with your own factory](#host-release-with-your-own-factory). |
| `serviceProvider.SetHttpContext(principal, remoteIp, userAgent)` | Creates a `DefaultHttpContext` on a scoped provider and assigns it to `IHttpContextAccessor`, for code that reads the current request outside a real request. Its feature collection is minimal, so code that reads `IHttpConnectionFeature` directly gets `null`. |

### Configuration

To start at a specific instant, use `new HeadlessTestServer<Program> { InitialTimeProvider = new FakeTimeProvider(start) }`. A derived server shares that clock unless you pass `timeProvider:` to `DeriveAsync`.

| Constructor parameter | Default | Effect |
| --- | --- | --- |
| `configureTestServices` | `null` | DI registrations applied after the application's own. Register another `TimeProvider` here, such as `TimeProvider.System`, to run the host on that clock. |
| `configureWebHost` | `null` | Web host settings, such as the environment and configuration values. Keep the environment `Development`, the default, or `Test`; see the note below the table. |
| `configureHost` | `null` | Generic-host settings with no web-host equivalent: `UseDefaultServiceProvider(...)`, `ConfigureHostOptions(...)`, or a logging provider for `IHostBuilder`. Runs after `configureWebHost`, just before the host is built. |
| `warmupTimeout` | 60 seconds | How long the gating warm-ups may take before a `TimeoutException` names each pending one. |
| `setupResources` | `true` | Provisions every resource on start. Pass `false` for a test whose resources already exist or that tests the startup check. |
| `seed` | `true` | Runs every seeder on start, so definitions and scheduled jobs exist before the tests. |
| `verifyResources` | `true` | Verifies registered resources on start (`FailStart` and `GateReadiness`). Pass `false` for database-free host tests to call `services.DisableResourceStartupChecks()` before `configureTestServices`, so `configureTestServices` can still opt individual kinds back in. Propagates to `DeriveAsync`. |
| `waitForWarmup` | `true` | Waits for gating `IWarmup` steps during `InitializeAsync()`. Pass `false` alongside `setupResources: false, seed: false, verifyResources: false` for database-free host tests whose store-backed warm-ups cannot finish without a database. Propagates to `DeriveAsync`. |

With `setupResources` or `seed` on, the server runs deploy steps as the host starts, which only a `Development` or `Test` host accepts. Under any other environment name, `Testing` and `Staging` included, the start fails on the `Hosting.DeployStepsOnStartup` [development-only rule](utilities.md#development-only-rules). Pass `setupResources: false, seed: false`, or allow the rule, when a test needs such a name.

`DatabaseResetOptions`, passed to `ConfigureDatabaseReset`, comes from `Headless.Testing.Database` (see [Options (`DatabaseResetOptions`)](#options-databaseresetoptions)):

```csharp
using Headless.Testing.Database;

App.ConfigureDatabaseReset(options =>
{
    options.ConnectionProvider = _ => new NpgsqlConnection(connectionString);
    options.TablesToPreserve.Add(new DatabaseTable("app", "countries")); // seeded once at startup
});
```

### Database reset

- `ResetDatabaseAsync()` defaults to the running test's cancellation token and passes it natively to discovery and reset commands.
- The first connection open and schema discovery run once. If either fails, the next call tries setup again.
- The server retries `DbException`, `IOException`, `SocketException`, their wrappers, and failures accepted by `AdditionalTransientExceptionFilter` up to `MaxAttempts`. Cancellation and other failures propagate immediately.
- Each retry opens a fresh connection. A failed replacement open counts as an attempt. After the last transient failure, `InvalidOperationException` reports the attempt count and carries that failure as its inner exception.
- After the rows are deleted, the server clears what the process may have cached from them: every `IInMemoryCache` the host registers (the default, the local tier of a hybrid cache, and named instances) and the data keys behind `IDataKeyCacheInvalidator`. It does this on the server, on the server it was derived from, and on every running derived server, so permission grants, settings, and feature values cached only in memory are read from the database again. A server you constructed separately keeps its memory.
- For engine selection, PostgreSQL strategies (`ReplicaDelete`, `DirtyTruncate`, `OrderedDelete`), SQL Server temporal tables, SQLite foreign keys, logical schema/prefix isolation, and preserved tables, see [Headless.Testing.Database](#headlesstestingdatabase).

#### Allow more time for contention

If locks routinely outlast the two default waits, allow up to eight attempts and increase the delay by 100 ms after each failure:

```csharp
App.ConfigureDatabaseReset(options =>
{
    options.ConnectionProvider = _ => new NpgsqlConnection(connectionString);
    options.MaxAttempts = 8;
    options.RetryDelay = failedAttempt => TimeSpan.FromMilliseconds(100 * failedAttempt);
});
```

**Verify:** on the fourth attempt, a reset that failed transiently three times can now clear the test rows. The server waits 100, 200, and 300 ms without advancing the test clock.

#### State that database reset does not clear

Clear this state in `ResetStateAsync()`, or observations from one test leak into the next:

- **Distributed caches.** The server never flushes one, including the L2 of a hybrid cache, because other tests may share the store. Register `Headless.Caching.InMemory` for integration tests so the reset clears the cache. When a test needs Redis, clear it explicitly (`HeadlessRedisFixture.FlushAllAsync()`).
- **Other singleton state.** Your own caches, including `IMemoryCache`, registries, and schedulers held by singletons survive. Reset them, or seed them through the public API.
- **`MessagingTestHarness` observations.** Call `await App.Services.ResetMessagingHarnessAsync()` so `WaitForPublishedAsync<T>()` starts with a clean history. When several hosts share the test database, use `await App.Services.ResetMessagingHarnessAsync(StorageWaitScope.ThisHost)`. See [Share a database across hosts](messaging/test-harness.md#share-a-database-across-hosts).
- **Ambient `ICurrentTenant` and `ICurrentUser` scopes.** Close each scope inside the test that opened it.
- **External fakes** such as WireMock. Reset their recorded requests and stubs.

### Varying host settings per test

```csharp
[Fact]
public async Task should_limit_attempts_with_redis_cache()
{
    await using var variant = await App.DeriveAsync(
        configureWebHost: builder => builder.UseSetting("App:Cache:Type", "Redis")
    );

    using var client = variant.CreateClient();
    // ...
}
```

- The variant runs the server's own `configureTestServices`, `configureWebHost`, and `configureHost` first, then yours, so your settings win.
- It waits for warm-ups, runs the server's readiness checks, and supports `ResetDatabaseAsync()` with the server's reset configuration.
- It shares the server's `TimeProvider`, so `App.AdvanceTime(...)` moves both clocks. Pass `timeProvider:` to run it on its own clock instead, such as a second `FakeTimeProvider` for a node whose time must not move with the server's. The clock you pass wins over any clock your delegates register.
- It always gets its own host name: the server's `IHostIdentityAccessor.HostName` followed by `-variant-` and a number, with the server's `ApplicationName`. Coordination treats two hosts with one host name as one cluster node, so a variant on the server's name would take over its membership. A host name your delegates set is replaced too.
- It is a separate host with its own background services and connection pools. Dispose it at the end of the test. Disposing it never stops the shared server. Disposing the server disposes every variant still running, and still stops the server when a variant fails to stop; it then throws `AggregateException` with each variant's failure, followed by the server's own failure when the server also failed to stop.
- A disposed host leaves memory, also when the application calls `UseRateLimiter`: the server disposes the limiter that ASP.NET Core's middleware creates and never disposes. It leaves `RateLimiterOptions.GlobalLimiter` to you, because hosts may share it. A rate limiter inside an endpoint's own pipeline (`endpoints.CreateApplicationBuilder()`) is not released, and keeps its host in memory until the process ends.
- Each host is disposed once. A `DisposeAsync()` call that overlaps a disposal in progress, such as yours on a variant while the server disposes it, waits for that disposal to finish and does not repeat its failure.
- Each variant costs a host start. Put additive settings, such as an extra test controller, in the shared server's configuration instead.
- `DeriveAsync` throws `InvalidOperationException` when the server is not initialized. It throws `ObjectDisposedException` once the server's disposal has begun, including when the disposal begins while the variant starts; that variant is disposed before the exception is thrown.

To run two cluster nodes on separate clocks:

```csharp
var nodeBClock = new FakeTimeProvider(App.TimeProvider.GetUtcNow());
await using var nodeB = await App.DeriveAsync(timeProvider: nodeBClock);

App.AdvanceTime(TimeSpan.FromMinutes(5)); // node B's clock stays where it was
```

**Verify:** `nodeB.Services.GetRequiredService<IHostIdentityAccessor>().HostName` differs from the server's, and `nodeB.TimeProvider` is `nodeBClock`.

### Validating composition without starting

`ValidateCompositionAsync` checks that the application's host composes, in a unit test with no Docker: a missing provider, an unmet `RequireRegisteredService<T>`, an invalid `ValidateOnStart` option, or a skipped `UseHeadless()` call fails the test.

```csharp
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;

await using var factory = new WebApplicationFactory<Program>();
await factory.ValidateCompositionAsync(cancellationToken: AbortToken);

// The same from the entry point type alone, with changes to the host.
await HeadlessWebApplicationFactoryExtensions.ValidateCompositionAsync<Program>(
    web => web.UseSetting("Feature:Enabled", "true"),
    cancellationToken: AbortToken
);
```

**Verify:** remove a provider registration the application requires, and the call throws `MissingRequiredServiceException`.

- **What runs.** The entry point up to the start of the host, so the code between `Build()` and `Run()` runs, including `UseHeadless()` and `MapHeadlessEndpoints()`. Then the `ValidateOnStart` options and every `IHeadlessStartupValidator` except the live resource check, with the exception behavior of [startup validators](utilities.md#startup-validators).
- **What does not run.** The host builds its hosted services after this point, with both `RunAsync` and `RunHeadlessAsync`, so no hosted service or background worker is built or started. The server never listens, no resource is probed, and no deploy step runs. The start is aborted with `HostAbortedException`, so code after the start in the entry point or an overridden `CreateHost` cannot use the host. A catch-all around the run in `Program` should let `HostAbortedException` through, or it logs the abort as a crash.
- **Your factory still applies.** The check runs on a host derived from the factory, so its `ConfigureWebHost` and `CreateHost` overrides apply, and the factory's own server is not touched. The factory keeps a reference to each derived factory until you dispose it, so a suite that runs many checks on a shared fixture factory should use the static overload.
- **Pipeline checks.** A check that runs as an `IStartupFilter`, such as the one for `app.MapHeadlessDashboard()` or unmapped `app.MapEndpoints()` groups, does not run, because the pipeline is never built. Test those with a started host.
- **Partly registered graphs.** To check only some roots, pass them: `factory.ValidateCompositionAsync([typeof(OrderReader)], cancellationToken: AbortToken)`, or resolve them in `validateScope`. Both resolve in one temporary scope that is disposed when the call ends, and both turn off `ValidateOnBuild` and remove the hosted services, so an incomplete handler or worker that no named root needs does not fail the test. Without them the application's own setting applies. `validateScope` receives the scope's provider and a `CancellationToken`.
- **Without a web host.** Use `HostCompositionValidator` in `Headless.Hosting.Testing`: see [validating composition](utilities.md#validating-composition-without-starting).

### Host release with your own factory

ASP.NET Core's rate limiter middleware never disposes the limiter it creates, so each disposed host that calls `UseRateLimiter` stays in memory until the test process ends. `HeadlessTestServer` already releases it. When your suite starts hosts from its own `WebApplicationFactory<TProgram>` instead, register the release yourself:

```csharp
using Headless.Testing.AspNetCore;

public sealed class AppFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services => services.AddRateLimiterRelease());
    }
}
```

- It works the same from `WithWebHostBuilder`. A repeated call registers no second release, so a factory and a host derived from it can both register it.
- It covers a rate limiter that a startup filter adds, also when the filter is registered later. A filter inserted ahead of the others (`services.Insert(0, ...)`) after the call is not covered: call `AddRateLimiterRelease()` again after it, which moves the release back to the front.
- It leaves `RateLimiterOptions.GlobalLimiter` to you, because hosts may share it. It does not release a rate limiter inside an endpoint's own pipeline (`endpoints.CreateApplicationBuilder()`).

**Verify:** no startup signal. In a separate `[MethodImpl(MethodImplOptions.NoInlining)]` method, start the factory, send a request, dispose the factory, and return a `WeakReference` to its `Services`. A disposed factory you still reference keeps its host alive. Then collect garbage from the caller in a bounded loop until `IsAlive` is `false`. Without the call it stays `true`.

### Running a scope as a tenant

```csharp
var invoices = await App.ExecuteScopeAsync(
    sp => sp.GetRequiredService<IInvoiceStore>().ListAsync(AbortToken),
    tenantId: "tenant-a"
);
```

- The scope's `ICurrentTenant` is changed to `tenantId` for the delegate, and the tenant that was current before is restored afterwards, also when the delegate throws. Pass `tenantId: null` to run with no current tenant.
- Name the argument (`tenantId:`). A bare `null` is ambiguous with the `ClaimsPrincipal` overload and does not compile.
- The host must register an `ICurrentTenant` that applies the change: the application's tenancy, or a `TestCurrentTenant` in `configureTestServices`. Without one, or with one that ignores the change such as `NullCurrentTenant`, the call throws `InvalidOperationException` before the delegate runs.
- `TestCurrentTenant.Change(...)` scopes are async-local per execution flow (matching production `CurrentTenant`), so parallel scopes stay isolated and flows that did not inherit the scope (such as background services started earlier) do not see it. Direct `Id` and `Name` assignment sets the default observed when no scope is open.

**Verify:** inside the delegate, `sp.GetRequiredService<ICurrentTenant>().Id` is `"tenant-a"`, and after the call it is the outer tenant again.

### Endpoint checks

ASP.NET Core accepts some endpoint mistakes without an error and fails only the requests that meet them. Write one test per application: `EndpointAssertions.ShouldBeValid(services, configure)` reads every endpoint of a started host and fails once with every finding, grouped by kind.

```csharp
[Fact]
public void should_map_only_valid_endpoints()
{
    EndpointAssertions.ShouldBeValid(
        App.Services,
        options =>
            options
                .RequireValidators(typeof(CreateOrder).Assembly)
                .AllowWithoutValidator(typeof(GetOrder))
                .RequireErrorCodes(typeof(Program).Assembly, typeof(CreateOrder).Assembly)
    );
}
```

| Finding | What a request gets without the test | Runs |
| --- | --- | --- |
| [Two endpoints take the same request](#clashing-endpoints) | 500 with an `AmbiguousMatchException` | Always, MVC actions included |
| [A request type does not bind as declared](#request-binding) | 400, or a value the declaration does not show | Always, Minimal API only |
| [A mediator request has no validator](#messages-without-a-validator) | No validation, so an invalid value reaches the handler | With `RequireValidators` |
| [An endpoint answers an error code it does not declare, or declares one it cannot answer](#undeclared-error-codes) | An answer the OpenAPI document and the generated clients do not know | With `RequireErrorCodes`, MVC actions included |

**Verify:** map one route twice, and expect the test to fail naming both endpoints.

### Clashing endpoints

`ShouldBeValid` reports endpoints with the same route, order, and verb, such as `GET /a/{id}` and `GET /a/{key}`. Give one of them another route or verb, or remove the copy.

- A parameter's name, default, and `?` do not separate two routes, and neither does the case of a literal.
- Endpoints that routing tells apart pass: by verb, `RequireHost`, `Accepts`, `WithOrder`, a different constraint, an MVC action constraint, or a `MatcherPolicy` the application registers.
- A JSON and a form variant of one route pass, although a request without a `Content-Type` header still answers 500 there.
- Constraints that overlap, such as `{id:int}` and `{id:long}`, are not reported, although `/a/5` answers 500. The same goes for segments that mix text and a parameter, such as `pre{x:int}` and `pre{x}`, and for one constraint written in two ways, such as `range(1,10)` and `range(1, 10)`. Check them by hand.
- Dynamic endpoints, such as `MapDynamicControllerRoute`, are not checked.
- Endpoints that a policy tells apart by the request, such as API versions or MVC action constraints, are not checked against each other. Two copies with the same version pass, although a request to them answers 500.
- One route in two pipeline branches, such as `/health` at the root and inside `app.Map("/admin", ...)` with its own `UseRouting`, is reported although both requests succeed, because a host lists the endpoints of all its branches together. Call `WithOrder(1)` on one of them. Routing compares orders only within a branch, so set it on every endpoint there that could match the same path.

### Messages without a validator

`RequireValidators(assemblies)` names each mediator request (`IRequest` or `IRequest<TResponse>`) of those assemblies that has a public readable property and no registered `IValidator<T>`. Pass the assemblies that declare the requests. Requests without such a property, and abstract, open generic, private nested, or file-local types are left out.

- Pass a type to `AllowWithoutValidator` only when any value of its properties is acceptable. The failure lists one type per line, so you can copy the first list from it.
- An allowed type that has a validator now, has no properties, or is no request of the named assemblies fails the test. Remove it.
- An open generic validator, registered as `typeof(IValidator<>)`, counts for every request, also for one that its type constraints exclude.
- The check proves that a validator is registered, not that it runs. Keep one test that sends an invalid request and expects 422.

### Undeclared error codes

`RequireErrorCodes(assemblies)` compares the codes each endpoint declares, with `.ProducesErrorCodes(...)`, `.ProducesErrorCode(...)`, or `[ProducesErrorCode]`, with the codes its code can create. Pass every assembly of the application that maps endpoints, handles requests, or creates errors. It reads their compiled code and runs no endpoint, so the test needs no request per error. It does create the services it meets, once, in a scope of their own.

```text
POST /orders: order:closed through PlaceOrderHandler.HandleAsync → Order.Place → OrderErrors.Closed. Add .ProducesErrorCodes(OrderErrors.Codes.Closed).
```

From an endpoint or an MVC action it follows calls, lambdas, async methods, and iterators. It also follows an interface to the type the host registers, a sent request to its handler and to the application's `IRequestBehavior` types, and a created domain event to its handlers.

- **The application declares what its own code creates.** A code counts when an assembly you passed calls a catalog method, an `Error` factory, or an error constructor, also with a code of a Headless package.
- **Codes the framework answers itself are never reported:** authorization, `If-Match`, idempotency, rate limits, and any other Headless package. Common codes such as `g:not_found` and validation codes are left out too. Statuses are not compared.
- **A declared code that no code creates is reported,** except a common code or one from a Headless package's catalog.

| Failure | Do this |
| --- | --- |
| Can answer but does not declare | Add the declaration the line ends with. When no client ever gets the code, such as one a caller catches, use `AllowUndeclared("POST /orders", OrderErrors.Codes.Closed, "<why>")` |
| Declares but no code creates | Remove the declaration. When a middleware or filter answers the code, use `AllowUnreachable(endpoint, code, "<what answers it>")` |
| A call the check cannot follow | Declare the codes behind the call, and pass the method or endpoint the line starts with to `AllowUnseenCalls("OrderImport.Run", "<which codes>")`. An endpoint that reaches the call gets no "declares but no code creates" report |
| An assembly that was not passed | Pass it to `RequireErrorCodes`. The check names one that followed code calls directly and that references `Headless.Primitives`, itself or through another assembly |
| An allowance that excuses nothing | Remove it, or write the endpoint and the method exactly as the failure does |

An allowance without a reason throws `ArgumentException`.

The check fails on a call it cannot follow: a member invoked through reflection, `dynamic`, a function pointer, an interface without an implementation, a request without a handler, a request known only as `IRequest`, a code that is no constant, and a delegate that an endpoint takes from the services, from the code that maps it, or from a field no followed code fills with such a type.

It passes in silence over these, so declare their codes yourself and cover them with a request:

- Middleware, Minimal API endpoint filters, MVC filters, MVC model binders, authorization handlers, and what the host maps with `MapException` or `MapError`.
- Razor Pages, SignalR hubs, and gRPC services.
- A message or job that is enqueued, because its errors do not reach this response.
- A registered type that only the framework calls, such as a `DelegatingHandler` or an EF Core interceptor, and an application object that a method passes to the framework without creating it.
- A stored delegate when followed code creates another delegate of the same type.
- A domain event the framework raises itself, such as `EntityCreatedEventData<T>`.
- The constructor of a service that code asks for by a `Type` value, such as `GetRequiredService(type)`.
- A service that the tests replace with a double. Run the assertion on a host with the application's own registrations.

It reports more than a client gets where only running the code would tell:

- A code that a caller catches, replaces, or only compares still counts.
- Each keyed registration of a service counts, whichever key the code asks for. So does each type of the application that implements a service the host cannot create outside a request.
- A type that followed code creates counts wherever an interface it implements is called. Inside a decorator, each implementation of the decorated interface counts.

**Verify:** remove one `.ProducesErrorCodes(...)`, and expect the test to fail naming the endpoint, the code, and the path to it.

### Request binding

`ShouldBeValid` reports every Minimal API request type that does not bind as it is declared. MVC actions are skipped.

| Declaration | What a request gets | Declare instead |
| --- | --- | --- |
| A settable member of an `[AsParameters]` type with a default: `int Size { get; init; } = 10` | 400 when the value is missing, or `null` for a nullable member. The default never applies | A nullable member without a default, or a positional record parameter: `record Page(int Size = 10)` |
| `IEnumerable<T>` without a source attribute | An empty sequence, resolved from the services | `T[]` |
| An array of simple values without a source attribute on POST, PUT, or PATCH | The JSON body, and never the query string | `[FromQuery] T[]`, or `[FromBody]` when the body is the array |
| A `required` nullable member of a form type, or one with `[DataMember(Name = "nick", IsRequired = true)]` | 400 when the field is missing and another one of its object is sent | The nullable member without the requirement |
| A nullable or defaulted constructor parameter of a form type: `record Profile(string Name, string? Nickname)` | 400 when the field is missing and another one of its object is sent | A nullable property: `record Profile(string Name) { public string? Nickname { get; init; } }` |
| An optional object of a form that holds an `IFormFileCollection` or an `IReadOnlyList<IFormFile>` and requires another member: `Attachment? Attachment` for `record Attachment(string Note, IFormFileCollection Files)` | 400 when the note is missing, even with no field of the object sent | The list of files outside the object, or the object's other members as nullable properties |
| A nullable struct of several values in a form type: `Point? Location` | Always `null`, even when every field is sent | A class, or a non-nullable `Point` |
| A form type, or the type of one of its members, that is an interface, is abstract, or has several public constructors | The whole form is `null`, without an error | A class with exactly one public constructor |

A member of a form type is read from one field only when its type implements `IParsable<T>`. A type with nothing but a static `TryParse` is filled member by member there, so the rows above apply to its members too.

ASP.NET Core creates an object of a form type once any of its fields is sent, so three shapes pass the assertion:

- An object with a single field a form can fill, such as `record Tag(string? Value)`. Without that field the object itself is `null`.
- `IFormFileCollection` and `IReadOnlyList<IFormFile>`, which a form without files binds empty. An object that holds one is therefore created for every form and is never `null`, unless its type also holds itself. `IFormFile`, `IFormFile[]`, and `List<IFormFile>` follow the table.
- A member declared as a type parameter, such as `T Value`, which counts as non-nullable even in `Box<string?>`. `T? Value` counts as nullable.

The assertion does not check how a client names its files. Inside a form type, `IFormFile[]` and `List<IFormFile>` read only files sent as `Photos[0]`, `Photos[1]`, and stay `null` when a client sends several files as `Photos`, as a browser's `<input type="file" multiple>` does. Declare `IFormFileCollection` or `IReadOnlyList<IFormFile>` for those.

A member of an `[AsParameters]` type of type `List<T>`, `IReadOnlyList<T>`, or `IReadOnlyCollection<T>` makes ASP.NET Core refuse to build its endpoints, so the assertion fails with ASP.NET Core's own exception, one member at a time. An `[AsParameters]` type whose constructor throws is reported as unchecked.

**Verify:** give one request type `int Size { get; init; } = 10`, and expect the test to fail naming the type, the member, and the endpoints that use it.

### Client IP

The in-memory server sets no remote address, so `HttpContext.Connection.RemoteIpAddress` is `null` for requests from `CreateClient()`. Use `CreateClient(remoteIpAddress)` for code that reads the client IP, such as rate limiting, audit, or IP allow-lists:

```csharp
using var client = App.CreateClient(IPAddress.Parse("10.0.0.7"));
using var response = await client.PostAsync("/login", content, AbortToken);
```

- Every request from that client carries the address. Create one client per address.
- The second parameter takes the same `WebApplicationFactoryClientOptions` as `CreateClient(options)`: base address, redirects, and cookies. It defaults to the options `CreateClient()` uses.
- The address is set before the application pipeline runs, so forwarded-headers middleware can still replace it.
- Tests that drive `WebApplicationFactory<TEntryPoint>` directly get the same `factory.CreateClient(remoteIpAddress, options)` extension from `Headless.Testing.AspNetCore` in the `Microsoft.AspNetCore.Mvc.Testing` namespace.

**Verify:** an endpoint that returns `HttpContext.Connection.RemoteIpAddress` answers `10.0.0.7`.

### Time in integration tests

Advance time before you seed data, so timestamps have a known reference point:

```csharp
var now = App.AdvanceTime(TimeSpan.FromMinutes(30));
App.SetTime(now.AddSeconds(5));
```

`App.TimeProvider` is typed `TimeProvider`. Cast it to `FakeTimeProvider` for members the server does not expose, such as `AutoAdvanceAmount`.

PostgreSQL `timestamptz` stores microseconds, while `DateTimeOffset` ticks every 100 ns, so exact equality across a database round trip fails intermittently. The same applies to MySQL `DATETIME(6)` and SQL Server `datetime2(N)` with `N < 7`. Match the tolerance to the column precision:

```csharp
result.CreatedAt.Should().BeCloseTo(expected, TimeSpan.FromMicroseconds(1));
```

### EF Core query filters in tests

`Headless.EntityFramework` applies two global query filters in tests exactly as in production:

| Interface | Filter | Effect |
| --- | --- | --- |
| `IMultiTenant`, `IMultiTenant<TTenantId>` | `TenantId == ICurrentTenant.Id` | Rows of other tenants are hidden. |
| `IDeleteAudit` | `IsDeleted == false` | Soft-deleted rows are hidden. |

Use `IgnoreQueryFilters()` only when a test seeds `IsDeleted = true` and reads the row back, or tests the filter itself. To act as another tenant, change the tenant in a scope instead of bypassing the filter:

```csharp
var tenant = serviceProvider.GetRequiredService<ICurrentTenant>();
using (tenant.Change(tenantId, "Test Tenant"))
{
    // Code here runs as tenantId; the previous tenant is restored on dispose.
}
```

See [multi-tenancy.md](multi-tenancy.md) for the ownership and bypass model.

---

## Headless.Testing.Testcontainers

xUnit v3 fixtures that start a real database, cache, broker, or blob store in Docker.

### Setup

```bash
dotnet add package Headless.Testing.Testcontainers
```

```csharp
using Headless.Testing.Testcontainers;
using StackExchange.Redis;

public sealed class CacheIntegrationTests(HeadlessRedisFixture redis) : IClassFixture<HeadlessRedisFixture>
{
    [Fact]
    public async Task should_cache_value()
    {
        await using var multiplexer = await ConnectionMultiplexer.ConnectAsync(redis.Container.GetConnectionString());
        var db = multiplexer.GetDatabase();

        await db.StringSetAsync("key", "value");
        var result = await db.StringGetAsync("key");

        result.ToString().Should().Be("value");
    }
}
```

**Verify:** the fixture starts and the round-trip assertion passes. With Docker stopped, the fixture fails before any test runs.

### Fixtures

| Fixture | Isolation | Shared container by default |
| --- | --- | --- |
| `HeadlessPostgreSqlFixture` | A database per fixture | Yes |
| `HeadlessSqlServerFixture` | A database per fixture. SQL Server 2022 on x86_64, Azure SQL Edge on ARM64. | Yes |
| `HeadlessRabbitMqFixture` | A virtual host per fixture | Yes |
| `HeadlessRedisFixture` | A private container by default; opt-in shared container (`ShareContainer => true`) with per-fixture `KeyPrefix` | No (opt-in) |
| `HeadlessNatsFixture` | A private container by default; opt-in shared container (`ShareContainer => true`, `EnableJetStream => true` for JetStream) with per-fixture `KeyPrefix` | No (opt-in) |
| `HeadlessKafkaFixture`, `HeadlessAzuriteFixture`, `HeadlessLocalStackFixture` | A private container by default; opt-in shared container (`ShareContainer => true`) with per-fixture `KeyPrefix` | No (opt-in) |
| `HeadlessRedisClusterFixture` | A private container: three primaries, no replicas. Kept private because tests mutate hash slots (`UnassignSlotAsync`). See [Redis Cluster](#redis-cluster). | No |
| `HeadlessRustFsFixture` | A private container by default; opt-in shared container (`ShareContainer => true`) with a bucket of your own per run, named under the per-fixture `KeyPrefix`. RustFS has no per-database isolation, so the bucket is the only isolation. | No (opt-in) |

Other types:

- `TestImages` pins every image tag. No fixture uses `:latest`.
- `SharedTestContainers.NewIsolationPrefix()` generates a unique prefix (`t-` plus 10 lowercase hex digits) safe for `Headless:Prefix`, Redis key prefixes, NATS streams/subjects, Kafka topics/groups, Azure blob container names, and S3 bucket names. Each prefix-isolated fixture exposes one as `KeyPrefix`.
- `HeadlessRedisFixture.FlushAllAsync(ct)` and the `RedisContainer.FlushAllAsync(ct)` extension (namespace `Testcontainers.Redis`) run `redis-cli FLUSHALL` inside the container, so the next test starts clean without a client connection or `allowAdmin`, and throw `InvalidOperationException` when `redis-cli` exits non-zero or returns a non-`OK` reply (such as `NOAUTH`). On a `HeadlessRedisFixture` subclass that overrides `ShareContainer => true`, `FlushAllAsync` throws `InvalidOperationException` regardless of whether container sharing is enabled in the environment, so concurrent test runs cannot wipe each other's keys; isolate keys with `KeyPrefix` (e.g. `Headless:Prefix`) instead.
- `HeadlessNatsFixture` exposes `protected virtual bool EnableJetStream => false`. Override `EnableJetStream => true` to start NATS with `-js` (and keep JetStream shared containers separate from plain NATS shared containers).
- `RedisBuilder.WithHostPingWaitStrategy()` holds the container start until this container's Redis answers through the mapped host port, compared by its `run_id`. Call it on a `RedisBuilder` you build yourself: the stock check pings inside the container, so a client that connects right after `StartAsync` can be refused while Docker still sets up the port forward, and StackExchange.Redis's default `abortConnect=true` turns that into `RedisConnectionException`. When another Redis or listener answers on the host port, the start fails with `InvalidOperationException`. To restart on another port instead, start the container through `PublishedPortCheck` (see [Port check after start](#port-check-after-start)).
- `HeadlessRustFsFixture` runs a plain `ContainerBuilder` container. Build a client from its `ConnectionString` and its `AccessKey` and `SecretKey` constants, not from `Container`. To share one RustFS server across test processes, override `protected override bool ShareContainer => true;` in your fixture and give every bucket a name of its own per run: `$"{KeyPrefix}-blobs"`, or your own run id, as in `zad-test-blobs-<runId>`. On a shared server never list, empty, or delete a bucket you did not create, and do not assert on the server-wide bucket list: it holds other runs' buckets. Keep a suite that expects an empty server on the default private container.
- `HeadlessResourceReaperFixture` starts Testcontainers' resource reaper (Ryuk) before any test runs and retries the start once. See [Resource reaper start](#resource-reaper-start).
- `TestContextMessageSink` forwards Testcontainers diagnostics to xUnit v3.
- `SqlServerQueryStore` captures the statements one SQL Server database runs, with their plans. See [SQL Server Query Store](#sql-server-query-store).

### Redis Cluster

`HeadlessRedisClusterFixture` runs three primaries (`PrimaryCount`), with no replicas, in one container. Use it for code that only runs on a cluster, such as per-hash-slot command splitting. Connect with `ConnectionString`, which seeds every primary; `Endpoints` lists them.

- Each node announces `127.0.0.1` and its host-mapped port, so the fixture needs a local Docker engine. On a remote engine it fails the start with `NotSupportedException`.
- `UnassignSlotAsync(slot)` takes one hash slot from its primary, so commands for that slot fail with `CLUSTERDOWN Hash slot not served` while the rest of the cluster keeps serving. Dispose the returned handle to give the slot back; its keys are kept.
- `FlushAllAsync()` runs `FLUSHALL` on every primary.

### Customize a fixture

- xUnit calls each fixture through `IAsyncLifetime`. A subclass overrides `protected virtual ValueTask InitializeAsync()` (call `base.InitializeAsync()` first, then seed its database) and `protected virtual ValueTask DisposeAsyncCore()`.
- The Redis, NATS, Kafka, Azurite, LocalStack, and RustFS fixtures take `protected override TBuilder Configure()`. For the six opt-in shared fixtures (`HeadlessRedisFixture`, `HeadlessNatsFixture`, `HeadlessKafkaFixture`, `HeadlessAzuriteFixture`, `HeadlessLocalStackFixture`, `HeadlessRustFsFixture`), overriding `Configure()` is only allowed with `ShareContainer => false`.
- The SQL Server, PostgreSQL, and RabbitMQ fixtures fix their server configuration so one server serves every fixture. They expose `ConnectionString` for the fixture's own database or virtual host. The PostgreSQL and RabbitMQ fixtures accept `ConfigureContainer(builder)` only together with `ShareContainer => false`.
- To clone the PostgreSQL fixture's database from a migrated and seeded template instead of provisioning it per fixture, override `TemplateKey` and `ProvisionTemplateAsync`. See [Template databases](#template-databases).
- Every fixture takes `protected override string Image`, defaulting to its `TestImages` pin. Override it for a server with extensions, such as PostGIS. The image must keep the official entrypoint the fixture drives: for PostgreSQL, `-c` settings and `POSTGRES_USER`/`POSTGRES_PASSWORD` (as `postgis/postgis` does); for RabbitMQ, `rabbitmqctl`; for SQL Server, the "SQL Server is now ready" log line and the `sa` password. For the shared fixtures, the image is part of the shared container's name, so a fixture on another image gets a server of its own.

### Logical isolation

- `HeadlessSqlServerFixture` and `HeadlessPostgreSqlFixture` create a database named `hf_` plus 12 hex digits per fixture, and `ConnectionString` points at it. Use `AdminConnectionString` only for server-level statements.
- `HeadlessRabbitMqFixture` creates a virtual host per fixture. Pass `VirtualHost` to the client options and `-p` to any `rabbitmqctl` command.
- For a second database, take its name from `DerivedDatabaseName("suffix")` and create it with `CreateDatabaseAsync` (empty) or `CreateDatabaseFromTemplateAsync` (cloned from the fixture's `TemplateKey` template, throwing `InvalidOperationException` when `TemplateKey` is `null`), so it carries the owner's id and is cleaned up with it.
- A fixture drops its own databases or virtual host on dispose. Every fixture start also drops those left by a dead test process: a database whose owner's session lock (`sp_getapplock`, `pg_try_advisory_lock`) is free, and a RabbitMQ virtual host with no connection that is at least two minutes old. If dropping one dead owner's database or virtual host fails, the sweep skips it and continues cleaning up the remaining leftovers so one stuck resource does not block new fixtures.
- A PostgreSQL, SQL Server, or RabbitMQ fixture on a private container (`ShareContainer => false`, or sharing off) skips the drop and removes the container, so a test may leave that server stopped. Each `rabbitmqctl` command the RabbitMQ fixture runs has a one-minute bound. A command that hangs runs once more within that bound, because `rabbitmqctl` occasionally hangs on ARM64 before it reaches the broker. A command that does not return in time fails the fixture's start or dispose with `TimeoutException` instead of holding the test run. A virtual host whose delete timed out is swept by the next fixture start.

### PostgreSQL test clock

Use one clock per dedicated test database. After the fixture starts and before the host starts:

1. Create a `TimerSignalingFakeTimeProvider` named `fake` at the desired UTC instant. Leave `AutoAdvanceAmount` at zero.
2. Call `var clock = await PostgreSqlTestClock.CreateAsync(fixture, fake, cancellationToken);`. Pass `clock.ConnectionString` to the Jobs store and Messaging storage. Give every host that uses these rows the same connection string and set `InitialTimeProvider = fake`.
3. Wait for the relevant timer or persisted state. Call `await clock.AdvanceAsync(delta, cancellationToken);` to move the database before firing application timers. Calling `fake.Advance`, `App.AdvanceTime` or `App.SetTime` directly moves only the application.

**Verify:** on a connection opened with `clock.ConnectionString`, `SELECT now(), clock_timestamp(), statement_timestamp()` returns the fake instant to microsecond precision, including in an open transaction. The original fixture connection string keeps the server clock.

`clock.ConnectionString` searches the `headless_test_clock` schema before `pg_catalog`, then the connection string's own `Search Path` entries, or `public` when it has none. Qualify application tables because unqualified creates land in the first schema. All unqualified calls to those three functions on that connection follow the test clock. PostgreSQL timeouts, `CURRENT_TIMESTAMP`, `transaction_timestamp()`, and calls qualified with `pg_catalog` still use real time. Use the original connection string to test clock skew or transaction-start semantics. Disposing the fixture removes the clock with its database.

#### Another database or a restricted login

A suite that creates a database per host installs the clock with an owner connection string for that database instead of the fixture. To let the application's own login read the clock, name its role:

```sql
-- Run once, as a superuser or a role with CREATEROLE, before installing the clock.
CREATE ROLE app_reader LOGIN PASSWORD '<password>';
```

```csharp
var clock = await PostgreSqlTestClock.CreateAsync(
    ownerConnectionString,
    fake,
    readerRole: "app_reader",
    cancellationToken: cancellationToken
);
var appClocked = PostgreSqlTestClock.WithSearchPath(appConnectionString);
```

- PostgreSQL roles belong to the server, not the database. A fixture that creates a fixed role such as `app_reader` must override `ShareContainer` to `false` (see [Shared containers](#shared-containers)), or create a role with a unique name per run and drop it with `DROP OWNED BY ...; DROP ROLE ...` at teardown.
- The role must already exist. Spell it as PostgreSQL stores it: the name is quoted, so `App_Reader` and `app_reader` differ. A blank name, `public`, or one longer than 63 UTF-8 bytes throws `ArgumentException`, and a missing role throws `PostgresException` and installs nothing.
- The role gets `USAGE` on the `headless_test_clock` schema, `SELECT` on its sequence, and `EXECUTE` on the three clock functions. It reads every advance, and `setval` or `nextval` fails with SQLSTATE `42501`. Grant it access to your own tables yourself.
- Give the application `appClocked`, not `clock.ConnectionString`, which keeps the owner's credentials. `WithSearchPath` puts `headless_test_clock` and `pg_catalog` first and keeps the connection string's `Search Path` entries after them, or `public` when it has none. A search path set on the role or database (`ALTER ROLE ... SET search_path`) or through the connection string's `Options` is replaced, so list its schemas in `Search Path`.
- Advance through `clock.AdvanceAsync`, which writes with the owner login.

### Template databases

A `HeadlessPostgreSqlFixture` subclass can start from a provisioned database instead of an empty one. Use it when every fixture runs the same migrations and seeders: the server builds one template per key, and each fixture's database is a clone of it, which costs about as much as creating an empty database however large the schema is.

Build the template with the host's own deploy steps, so it holds what `resources provision` and `seed` produce: the Headless schema tables, the EF Core migrations registered with `AddDbContextMigrations<TContext>()`, and the seed data. Key it by the migration set, so the template is rebuilt only when a migration changes.

```csharp
public sealed class TestFixture : HeadlessPostgreSqlFixture
{
    // Bump when a seeder's data changes; the migration script covers the schema.
    private const string _SeedVersion = "1";

    // The full migration script, generated without a database. It changes when a migration is added, removed, or
    // edited in place, and stays the same across code changes that touch no migration.
    protected override string TemplateKey
    {
        get
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options;
            using var db = new AppDbContext(options);
            return _SeedVersion + "\n" + db.GetService<IMigrator>().GenerateScript();
        }
    }

    protected override async Task ProvisionTemplateAsync(string connectionString, CancellationToken cancellationToken)
    {
        // The host's deploy steps: provision every resource and run every seeder, then stop.
        await using var host = new HeadlessTestServer<Program>(
            configureWebHost: web => web.UseSetting("ConnectionStrings:Default", connectionString)
        );
        await host.InitializeAsync();
    }

    public HeadlessTestServer<Program> App { get; private set; } = null!;

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync(); // clones the template into this fixture's database

        // The clone already holds the schema and the seed data, so the host only verifies them.
        App = new HeadlessTestServer<Program>(
            configureWebHost: web => web.UseSetting("ConnectionStrings:Default", ConnectionString),
            setupResources: false,
            seed: false
        );
        await App.InitializeAsync();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await App.DisposeAsync();
        await base.DisposeAsyncCore();
    }
}
```

- `TemplateKey` defaults to `null`, which keeps the empty database. Return a key that changes whenever what `ProvisionTemplateAsync` builds changes. A stale key clones a stale schema. The framework version is already part of the template's identity, so a Headless upgrade needs no key change.
- Key by the migration script, not by the assembly's `ModuleVersionId`. Deterministic builds give the assembly a new `ModuleVersionId` on every code change, so that key rebuilds the template on every edit, and with more than eight edits between runs it evicts the templates of other checkouts on the same server. A key of migration ids alone misses a migration edited in place.
- `GenerateScript()` needs a provider but no connection. A context whose model needs services the host registers (a tenant accessor, an interceptor) builds the same way your design-time factory builds it for `dotnet ef`; call that factory in `TemplateKey`.
- Pass `setupResources: false` and `seed: false` to the host that runs on the clone. With the defaults it applies the migrations and runs the seeders again on a database that already holds them. With `false`, the host start runs each resource's startup check instead, so a template built from other migrations fails the start, naming each pending migration. When the host also owns resources outside the database, such as broker topology, keep `setupResources: false` and provision those kinds in `configureTestServices` with `AddDeployStepsOnStartup(o => { o.Resources = ResourceStartupAction.Provision; o.ResourceKinds = [SetupMessagingRabbitMq.TopologyResourceKind]; o.Seed = false; })`.
- Seeders run only when a host starts, and `ResetDatabaseAsync` empties every table it resets. Add the seeded tables to `TablesToPreserve`, so each test starts with the template's seed data.
- Build the schema from the `connectionString` argument. `ConnectionString` and `DatabaseName` are not set while `ProvisionTemplateAsync` runs.
- The clone is a byte-for-byte copy. Do not store anything that must differ per fixture or that names the database.
- One fixture builds the template, under a server-wide lock, while fixtures in other processes and checkouts wait for it. Every later fixture start skips the build. When the build throws, the template is discarded and the next fixture start builds it again.
- The fixture ends every session left in the template after `ProvisionTemplateAsync` returns, so pooled connections need no cleanup.
- Templates are named `hftpl_` plus a hash of the key. The dead-owner sweep never drops them. A server keeps at most eight: each new build drops the oldest beyond that (skipping templates currently being built or cloned and isolating drop failures so housekeeping never fails a fixture's start), so an evicted key costs one rebuild on its next start.
- `HeadlessSqlServerFixture` has no template option, because SQL Server has no template databases. Its fixtures provision their own database.

**Verify:** the first fixture start runs `ProvisionTemplateAsync` once. Later starts with the same key do not call it, and `SELECT datname FROM pg_database WHERE datistemplate` lists the `hftpl_` template. The host on the clone starts with `setupResources: false`, which proves the template holds every migration: a pending one fails the start with `ResourceProvisioningException`, naming it.

### Shared containers

The SQL Server, PostgreSQL, and RabbitMQ fixtures (and subclasses of the six prefix-isolated fixtures — `HeadlessRedisFixture`, `HeadlessNatsFixture`, `HeadlessKafkaFixture`, `HeadlessAzuriteFixture`, `HeadlessLocalStackFixture`, and `HeadlessRustFsFixture` — that opt in with `ShareContainer => true` and isolate data via `KeyPrefix`) attach to one container per image, named `headless-testing-<kind>-<hash>` and labelled `org.headless.testing.shared=true`, and leave it running on dispose. Concurrent fixtures, test processes, and checkouts run against one server, and a rerun starts against a warm one.

- Set `HEADLESS_TESTCONTAINERS_SHARED=false` to give every fixture a fresh container that Ryuk removes when the run ends, even after a crash. Use it on a host that must leave no container behind.
- Two processes that find no shared container both try to create it. Docker refuses the second name with 409 Conflict, and the loser attaches to the winner's container.
- Override `ShareContainer => false` for a fixture that stops, pauses, or restarts its server, changes server-wide settings, creates logins or roles, or asserts on server-wide views (`pg_stat_activity`, `sys.dm_exec_sessions`).
- Do not use Testcontainers' `WithReuse`: a reused container keeps one run's schema and rows for the next. The shared fixtures already reuse the server with isolation around it.
- Every test process that uses a shared container holds a lease on it while it runs: a Docker volume labelled `org.headless.testing.shared.lease=<container name>` (`SharedTestContainers.LeaseLabel`). Ryuk removes the lease a few seconds after the process ends, even after a crash. With Ryuk disabled, the process removes its leases on a normal exit, and a killed process leaves them behind, which keeps the container.
- Ryuk leaves shared servers running. For automated local cleanup on macOS or Linux, set `HEADLESS_TESTCONTAINERS_LEASE_DIR` to a stable absolute directory shared by the test processes and cleanup job on one host. This selects a separate server namespace. Leave it unset for the original Docker-only leases. Use a local filesystem with .NET file locking enabled.
- The container's `org.headless.testing.shared.protocol` is `v2-` followed by the lowercase SHA-256 hex digest of the UTF-8 machine name, LF and directory path. A local cleanup job must match that value, hold an exclusive flock on `<directory>/<container name>/gate` throughout inspection and removal, and skip any live or uncertain Docker lease. Each process creates a session subdirectory (32 hex digits) under that lock before attachment and removes it on exit. The parent directory's modification time starts the idle interval. When no leases remain, remove orphaned empty session directories and start a fresh interval. Keep the gate inode stable. Remove only the inspected container ID after the interval expires.

**Verify:** while a suite runs, `docker volume ls --filter label=org.headless.testing.shared.lease` lists one volume per test process and shared container, and the list empties within seconds of the run's end.

### Port check after start

A desktop Docker engine (OrbStack, Docker Desktop) hands out host ports in sequence without looking at the host. When a test process already listens on that port on `127.0.0.1`, every connection to the container's published port reaches that process instead, for the container's whole run. A forward that fails outright refuses every connection instead. So every fixture checks, after the start, that each port clients dial answers with a value only its own container gives, and starts the container again on other ports while one does not.

| Fixture | What the port must answer |
| --- | --- |
| `HeadlessPostgreSqlFixture` | The server's `system_identifier`, compared with `psql` inside the container |
| `HeadlessSqlServerFixture` | `SERVERPROPERTY('MachineName')`, the container's host name, after a login |
| `HeadlessRabbitMqFixture` | An AMQP cluster name `rabbit@<container host name>` |
| `HeadlessRedisFixture` | The `INFO server` `run_id`, compared with `redis-cli` inside the container |
| `HeadlessNatsFixture` | The `server_name` the fixture started the server with (`ServerName`) |
| `HeadlessKafkaFixture` | The cluster id the broker stored in `meta.properties` inside the container |
| `HeadlessLocalStackFixture` | The `/_localstack/info` `session_id`, compared with the one read inside the container |
| `HeadlessAzuriteFixture` | An account only this container serves, on the blob, queue, and table ports |
| `HeadlessRustFsFixture` | Any reply, while the container shows the probe's connection as established on its port. On a shared container another run's connection shows too, so the probe catches a port nothing answers on but not another RustFS on the same host port. |

- Each fixture exposes the check as `PortCheck`, except Kafka. After a test stops a private container, start it with `await fixture.PortCheck.StartAsync(fixture.Container, ct)`, not `Container.StartAsync`, so a restart that lands on a held port moves on.
- A port refused for 15 seconds, or one that accepts but never answers as the container for two minutes, counts as lost too. Three starts that all lose a port fail the fixture with `InvalidOperationException` naming each port and why.
- A shared container (SQL Server, PostgreSQL, RabbitMQ, or any opt-in shared fixture with sharing on) and the Kafka fixture are never restarted. They fail at once with `InvalidOperationException`: a restart would cut every other run on the shared server, and Kafka keeps advertising the port it started on.
- For a container you build yourself, create `new PublishedPortCheck(containerPort, probe)` with a probe from `PublishedPortProbes` and start the container through `check.StartAsync(container, ct)`. Start a KRaft Kafka with `CLUSTER_ID` set from `PublishedPortProbes.NewKafkaClusterId()`, because a fixed id is the same in every broker started with it, and a NATS server with its own `--server_name`. `PublishedPortProbes.ConnectionSeenInside(hello)` suits a server with no value of its own to compare, but needs `cat` in the image and no other client on the port while it starts.
- For a container you build yourself, wait inside the container (`UntilMessageIsLogged`, `UntilCommandIsCompleted`), not with `UntilHttpRequestIsSucceeded` on a published port. Behind another listener on that port, the HTTP wait never succeeds, so the start stalls before the port check can move the container. The NATS and LocalStack fixtures replace their module's HTTP wait for this reason; an override of `Configure` that calls `WithWaitStrategy` replaces the fixture's wait, so keep it inside the container too.
- `HeadlessRedisClusterFixture` checks every node's `run_id` before the nodes announce their host ports, so a held port restarts the container onto new ports, as for the other private fixtures.

### Resource reaper start

Testcontainers starts Ryuk with the first container of a test process and waits up to 60 seconds for it; no setting changes that wait. When several test processes start containers at once, Docker can miss the window, and `ResourceReaperException` ("Initialization has been cancelled.") fails every test of the process. To avoid it, register `HeadlessResourceReaperFixture` as an assembly fixture:

```csharp
[assembly: AssemblyFixture(typeof(Headless.Testing.Testcontainers.HeadlessResourceReaperFixture))]
```

It starts Ryuk before any fixture does and starts a new Ryuk container once after a `ResourceReaperException`. A retry shows as an xUnit diagnostic message. When the second attempt fails, the run fails with an error that starts "Docker infrastructure failure, not a test failure". A cancelled run is not retried. The fixture does nothing when Ryuk is disabled or no Docker endpoint is found.

### SQL Server image override

On ARM64, `HeadlessSqlServerFixture` runs Azure SQL Edge, a different engine build: deadlock detection, catalog visibility, and error numbers can differ. To test against real SQL Server on an ARM64 host that emulates x86_64 (OrbStack, or Docker Desktop with Rosetta), set `HEADLESS_SQLSERVER_IMAGE` before the test process starts:

```bash
HEADLESS_SQLSERVER_IMAGE=mcr.microsoft.com/mssql/server:2022-latest dotnet test
```

Emulated startup is slower. The fixture still waits for the "SQL Server is now ready" log line and a successful login.

### SQL Server Query Store

Use `SqlServerQueryStore` when a test asserts what SQL Server ran: the parameter declarations a command sent, or the plan it compiled. It reads only the connection's own database, so another test process's database cannot fail the read.

```csharp
await using var connection = new SqlConnection(fixture.ConnectionString);
await connection.OpenAsync(AbortToken);

try
{
    await SqlServerQueryStore.EnableAsync(connection, AbortToken);
    await repository.FindAsync("Name", "Tenant", key, AbortToken);

    var captured = await SqlServerQueryStore.ReadAsync(connection, "[MySchema].[Values]", AbortToken);
    captured.Should().Contain(plan => plan.QueryText.Contains("@Name nvarchar(128)", StringComparison.Ordinal));
}
finally
{
    await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
}
```

- `EnableAsync` turns the database's Query Store on, capturing every statement, empties it, and clears that database's plan cache, so each statement compiles again and is captured. Call it before the code under test runs.
- A Query Store just turned on reports itself on before it records statements. `EnableAsync` returns only once the store records a probe statement, usually within 100 ms. It throws `TimeoutException` when that takes more than ten seconds, probes and reads included, and `OperationCanceledException` when your token is cancelled. Turning the store on with your own `ALTER DATABASE` loses the first statements after it now and then.
- When `EnableAsync` fails or is cancelled, it turns the store back off before it throws. If that also fails, it throws `AggregateException` holding both errors. Call it inside the `try` anyway, so the `finally` covers every later step.
- `ReadAsync(connection, textContains, ct)` returns one `SqlServerQueryStorePlan` (`QueryText`, `Plan`) per captured plan, the most recently run first. Pass `null` to read every statement. `textContains` is compared under the database's collation.
- The Query Store records a statement it has not seen before in the background. `ReadAsync` flushes the store first, so it sees a statement that ran just before it. A query of the `sys.query_store_*` views without `EXEC sys.sp_query_store_flush_db` first can miss it.
- Each statement of a batch is its own entry. A parameterized statement's text starts with its parameter declarations: `(@Name nvarchar(128))SELECT …`.
- A comment before a statement's first keyword is dropped from `QueryText`. Put a marker that tags your own probe queries after the keyword: `SELECT /* probe */ …`.
- `Plan` is the compiled showplan XML, without actual row counts. To assert rows read, run the captured statement again under `SET STATISTICS XML ON`.
- `DisableAsync` empties the store and turns it off, and does nothing when it is already off, so call it from a `finally` or the test's teardown. Its command stops after 30 seconds on its own. Pass it `CancellationToken.None` rather than the test's token, which may already be cancelled when the cleanup runs.
- Tests that share one database must not capture at the same time.

**Verify:** `ReadAsync` returns the statement the code under test ran, with its parameter declarations, and after `DisableAsync` `SELECT desired_state FROM sys.database_query_store_options` returns `0`.

### Configuration

| Environment variable | Default | Effect |
| --- | --- | --- |
| `HEADLESS_TESTCONTAINERS_SHARED` | on | `false` gives every fixture a private container. |
| `HEADLESS_SQLSERVER_IMAGE` | the architecture's image | The SQL Server image. |

### Runtime behavior

- Shared containers stay running after the run. Private containers are removed when the tests complete, or by Ryuk when the test process dies first.
- A process that uses a shared container starts Ryuk if nothing started it yet, because Ryuk owns the process's lease volumes.
- In a shared container, each fixture drops its own databases or virtual host, and the next fixture start sweeps those of a run that died.
- When an image download fails, for example because the registry answers 502, every fixture, `HeadlessResourceReaperFixture`, and `PublishedPortCheck.StartAsync` start the container again after 2 and then 4 seconds. When the third start finds no image either, it throws `DockerImageNotFoundException` ("No such image"). An image name the registry does not know fails at once.
- `StartAsync` on a container you build yourself does not repeat a failed download: Testcontainers logs the registry's error and then fails with "No such image". Start such a container through `PublishedPortCheck` (see [Port check after start](#port-check-after-start)).

## Rehearsed blocks and consumers

A test host runs as `Development` or `Test`, so it [rehearses](unit-of-work.md#rehearsal-in-development-and-test): an `IUnitOfWorkFactory.RunAsync` block that owns its transaction, and a [consumer on the transactional inbox](messaging/storage.md#rehearsal-of-a-consumer), run twice. The first pass rolls back and the second commits. This is on by default, and it is how your suite proves that a retry in production is safe.

What a test sees:

- **The database:** one set of rows, one outbox row per publish through the unit, and one inbox record. Generated keys can have gaps.
- **A fake or a substitute that the code calls:** two calls. A test that asserts one call to a fake email sender fails, and production would send that second email on its first retry. Move the call after the commit or behind `unit.Outbox`, and keep the assertion.
- **An entity the block adds but did not create:** the second pass adds it with the key of the first. SQL Server refuses an explicit key for an `IDENTITY` column. [Create it inside the block](unit-of-work.md#rehearsal-in-development-and-test).
- **An interceptor or a command recorder:** the commands of both passes.
- **`OnCompleted`:** one run. **`OnFailed`:** one run with the reason `Rehearsed`, although the call succeeds.
- **A failure in the second pass only:** the block's or the consumer's own exception, and an error in the test's log that starts with `A RunAsync block succeeded in its rehearsal` (event 15) or `Consumer '…' succeeded in its rehearsal` (event 4167).
- **`MessagingTestHarness`:** one `Consumed` record, from the second pass; see [its rules](messaging/test-harness.md#rules-and-behavior).

A host on in-memory stores, a resource-less block, and a block on your own connection run once.

Keep the rehearsal on for the suite. Turn it off only where a test must count passes, such as a test of a retry policy, and only for that host:

```csharp
services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = false);
```

To turn it off for a whole test project, add the runtime switch to its project file. A host that sets `Enabled` itself still decides for itself:

```xml
<ItemGroup>
  <RuntimeHostConfigurationOption Include="Headless.UnitOfWork.Rehearsal" Value="false" />
</ItemGroup>
```

**Verify:** in a test, run a block that increments a variable declared outside it. The variable is 2 with the rehearsal on and 1 with it off.

---

## Tenant isolation

A tenant-isolation test seeds a row as tenant A and probes it as tenant B. The kit spans two packages so `Headless.Testing` carries no EF Core dependency. The HTTP assertion needs only an `HttpClient`, so it works with `HeadlessTestServer.CreateClient()` or any other client.

| Package | Type | Proves |
| --- | --- | --- |
| `Headless.Testing` | `TenantWorld` | Nothing by itself. It supplies tenants A and B and the scopes that make one current. |
| `Headless.Testing` | `TenantIsolationHttpAssertions` | A route answers a request for A's resource exactly as it answers a missing id. |
| `Headless.EntityFramework.Testing` | `TenantIsolationDbAssertions` | Tenant B's query for A's row is empty, and B's update and delete of it throw `CrossTenantWriteException`. |

### What the kit asserts, and what the framework guarantees

The HTTP assertion checks an application convention, not a framework guarantee: answer another tenant's id with the same 404 a missing id gets, so a response never confirms the resource exists. The framework's own tenant answers are narrower:

| Situation | Framework answer |
| --- | --- |
| Tenant resolution rejects the request (unknown, disabled, or claim-mismatched identifier) | 404 `g:tenant_resolution_failed` |
| The EF write guard refuses a cross-tenant write | 409 `g:cross_tenant_write` |
| A tenant-required path runs with no tenant | 403 `g:tenant_required` |

An endpoint meets the convention when the tenant query filter hides the other tenant's row, so the handler takes its normal not-found path. A 403 `g:tenant_required` is not a leak: the request carried no tenant, which usually means the test client was not authenticated as tenant B.

The kit does not cover surfaces that have their own enforcement: catalog [mismatch enforcement](multi-tenancy/identifier-resolution.md#mismatch-enforcement) for forged tenant claims, `RejectCrossTenantEnqueue()` for [background jobs](multi-tenancy/background-work.md#background-jobs), and [strict publish tenancy](messaging/publishing.md#strict-publish-tenancy) for messaging.

### The two-tenant world

`TenantWorld` wraps the `ICurrentTenant` the code under test reads.

- `TenantWorld.Create()` builds one over a new `TestCurrentTenant`. `new TenantWorld(currentTenant)` wraps an existing one, including the application's ambient `CurrentTenant`.
- Tenant ids default to `TenantWorld.DefaultTenantA` (`tenant-a`) and `TenantWorld.DefaultTenantB` (`tenant-b`). Blank or equal ids throw.
- `AsTenantA()`, `AsTenantB()`, `AsTenant(id)`, and `AsHost()` return scopes that nest and restore the previous tenant on dispose.
- `TenantWorld.CreatePrincipal(tenantId, userId)` returns an authenticated `ClaimsPrincipal` with the `UserClaimTypes.TenantId` claim, for a test authentication handler that signs a client in as one tenant's user.

The world writes nothing to the tenant catalog. EF Core's filter and guard key on the tenant id alone. A test that also exercises HTTP resolution by identifier seeds the same ids into the catalog:

```csharp
builder.AddHeadlessTenancy(tenancy => tenancy.Catalog(catalog => catalog.UseInMemory(options =>
{
    options.Tenants.Add(new TenantInfo(TenantWorld.DefaultTenantA, "tenant-a", name: null, isEnabled: true));
    options.Tenants.Add(new TenantInfo(TenantWorld.DefaultTenantB, "tenant-b", name: null, isEnabled: true));
})));
```

### EF Core assertions

```csharp
var world = new TenantWorld(currentTenant);

Guid orderId;
using (world.AsTenantA())
await using (var db = contextFactory.CreateDbContext())
{
    var order = new Order();
    db.Add(order);
    await db.SaveChangesAsync(AbortToken);
    orderId = order.Id;
}

await TenantIsolationDbAssertions.ShouldNotSeeAcrossTenantsAsync<Order>(
    world,
    () => contextFactory.CreateDbContext(),
    orderId,
    AbortToken
);
```

- `ShouldNotReadAcrossTenantsAsync<TEntity>` fails when tenant B's untracked query finds the row, which means the entity has no tenant query filter.
- `ShouldRefuseWritesAcrossTenantsAsync<TEntity>` loads the row as tenant B with only `HeadlessQueryFilters.MultiTenancyFilter` ignored, then expects `CrossTenantWriteException` from an update and from a delete. An optional `Action<TEntity>` mutates the row before the update. It fails when either save succeeds, which means `GuardTenantWrites()` is off, and names any other exception a save throws.
- `ShouldNotSeeAcrossTenantsAsync<TEntity>` runs both.
- Every assertion first reads the row as tenant A and fails when it finds nothing, so a wrong key or a row seeded under the wrong tenant cannot pass.
- The key is the entity's single primary-key value, of the key property's CLR type. A composite key throws `ArgumentException`.
- The assertion calls the context factory inside each tenant scope and disposes each context. The factory must return a new context on each call. A factory that picks a schema or database by the current tenant gets the probing tenant's placement.
- Tenant B's probes identify tenant A's row by key and tenant, so under per-tenant placement a row tenant B owns under the same key is not mistaken for tenant A's. When tenant B's context cannot reach tenant A's row with every query filter off, the data is physically separate and the write check passes without writing. When another query filter hides the row from tenant B, the write check fails: the tenant write guard covers only entities marked `IsTenantOwned(...)` or implementing `IMultiTenant` / `IMultiTenant<TTenantId>`.

### HTTP assertion

```csharp
using var client = server.CreateClient(); // authenticated as tenant B

await TenantIsolationHttpAssertions.ShouldAnswerNotFoundAcrossTenantsAsync(
    client,
    crossTenantUri: $"/orders/{orderOwnedByTenantA}",
    missingUri: $"/orders/{Guid.NewGuid()}",
    cancellationToken: AbortToken
);
```

- The missing-id request runs first as a control and must answer 404. Otherwise the comparison proves nothing.
- Either request answering `g:tenant_required` or a tenant-resolution rejection code (`g:tenant_resolution_failed`, `g:tenant_unknown`, `g:tenant_disabled`, `g:tenant_identifier_mismatch`, `g:tenant_identifier_invalid`) fails the assertion as a test-setup problem: the request never reached the endpoint as the probing tenant. Seed the probing tenant in the catalog, and authenticate the client as that tenant.
- The cross-tenant and missing-id targets must differ (equal URIs or identical contentless requests throw `ArgumentException`).
- The cross-tenant request must answer 404 with the same content type, entity-metadata headers (`ETag`, `Last-Modified`, `Location`), and body, after `traceId`, `timestamp`, and `instance` are removed and each request's own path is replaced with a placeholder. Pass `ignoredMembers` for application-specific per-request members.
- The `Func<HttpRequestMessage>` overload sends any verb or body.
- Failure messages name the cause: a 2xx returned another tenant's resource, a bare 403 is an existence leak under the convention, and 403 `g:tenant_required` and 409 `g:cross_tenant_write` are reported as the framework answers they are.
- Run the test host as `Test`: `UseEnvironment("Test")`. The common ASP.NET Core pattern calls `UseExceptionHandler()` only outside Development, so a Development host answers framework exceptions with the developer error page instead of the ProblemDetails bodies this assertion reads.

---

## Headless.EntityFramework.Testing

`TenantIsolationDbAssertions` (see [EF Core assertions](#ef-core-assertions)) and provider-agnostic EF Core test interceptors for deterministic query-budget, race-condition, and transient-fault tests.

### Setup

```bash
dotnet add package Headless.EntityFramework.Testing
```

**Verify:** `ShouldNotSeeAcrossTenantsAsync<TEntity>` passes for a tenant-owned entity, and fails for an entity that has no tenant query filter.

### Interceptors

| Type | Purpose |
| --- | --- |
| `DbCommandRecorderInterceptor` / `RecordedDbCommand` | Counts all commands (`AllCount`) and filtered commands (`MatchingCount`) and records matching `Commands` (kind, SQL `CommandText`, and `Parameters` with indexer `this[string name]`) and `Statements` across sync and async execution; call `Clear()` to reset. |
| `SaveChangesRaceInterceptor` / `SaveChangesRaceInterceptor<TEntity>` | Runs an armed one-shot async callback (`Arm(...)`) right before a matching `SaveChangesAsync`, inside `ExecutionContext.SuppressFlow()` so the competing write never inherits ambient tenant/request state, and disarms atomically so the callback's own save never re-triggers it. |
| `DbCommandRaceInterceptor` | Runs an armed one-shot async callback (`Arm(...)`, including a per-arm `Arm(match, callback)` overload for shared hosts) either before (`DbFaultPoint.BeforeExecution`, default) or right after (`DbFaultPoint.AfterExecution`) the next matching async SQL command (`DbCommandKinds.Reads` by default), with `ExecutionContext.SuppressFlow()` and atomic disarming. On `AfterExecution`, if the callback throws after a reader command, the reader is disposed so the connection stays usable. Exposes `IsArmed`, `Fired`, and `Reset()`. |
| `SaveChangesFailureInterceptor` / `SaveChangesFailureInterceptor<TEntity>` | Throws a caller-supplied exception on matching `SaveChanges` / `SaveChangesAsync` calls after `skipMatches` (default 0) for up to `maxFailures` (default 1) failures to test retry strategies, rollback, and save-fault handling. `faultPoint: DbFaultPoint.AfterExecution` throws after the save's commands ran, so its rows exist inside the ambient transaction; the generic form then matches any tracked `TEntity` entry, because a completed save has reset entry states. Supports `armed: false` with `Arm()` / `Disarm()` / `IsArmed` and `Reset()` for shared hosts. |
| `DbCommandFailureInterceptor` | Throws a caller-supplied exception on matching commands (`DbCommandKinds.NonQuery` by default) after `skipMatches` (default 0) for up to `maxFailures` (default 1) failures to prove retry strategies and fault handling without dropping real connections. `faultPoint: DbFaultPoint.AfterExecution` throws after the database executed the command (a lost reply), disposing a matching reader first so the connection stays usable for the rollback. Supports `armed: false` with `Arm()` / `Disarm()` / `IsArmed` and `Reset()` for shared hosts. |
| `DbTransactionFailureInterceptor` | Throws a caller-supplied exception on matching `DbTransactionOperation` flags (`Begin`, `Commit`, `Rollback`, `CreateSavepoint`, `RollbackToSavepoint`, `ReleaseSavepoint`; `Commit` by default) either before or after execution (`DbFaultPoint.AfterExecution` on `Commit` models a lost commit reply). Supports `armed: false` with `Arm()` / `Disarm()`, `skipMatches`, `maxFailures`, `shouldFire`, and `Reset()`. |

### Runtime behavior

Test-only. Assertions query and save through the contexts the caller's factory returns, and dispose each one. Interceptors attach via `DbContextOptionsBuilder.AddInterceptors(...)` and carry no database-provider dependency.

---

## Messaging test harness

`Headless.Messaging.Testing` is documented in [messaging.md](messaging/test-harness.md#headlessmessagingtesting), because its delivery, unit-of-work, and observation semantics depend on the Messaging runtime.
