---
domain: Extensions
packages: Extensions, Primitives, Urls
---

# Extensions

> Base helpers for every Headless app: the result pattern, domain primitives and value objects, paging, and collection, threading, IO, reflection, and BCL extension methods.

## Orientation

Three packages make up this domain. None has DI registration or options: you construct the types and call the extension methods directly.

- **`Headless.Extensions`** is the base library that almost every `Headless.*` package references. It references `Headless.Primitives`, so every Primitives type is available through it.
- **`Headless.Primitives`** holds the value model alone: the result pattern, the built-in domain primitives, value objects, and paging. Reference it directly when a project needs only those types.
- **`Headless.Urls`** is a fluent, mutable `Url` builder and parser, derived from Flurl's `Url` API. `Headless.Extensions` does not reference it; add it when you need it.

To find a helper, search by capability, then read that entry in [Headless.Extensions](#headlessextensions). Many helpers are extension methods on BCL types and live in the `System.*` namespaces, so they appear without a `using`.

To define your own strongly-typed primitive, use the source generator in `Headless.Primitives.Generator` (see [utilities.md](utilities.md#headlessprimitivesgenerator)). The built-in primitives below come from the same generator.

## Agent Rules

- Describe every expected failure (not found, conflict, validation) with an entry in your [error catalog](utilities.md#headlessresourcesgenerator), whose method returns an `Error` of the right kind, and let the signature decide how to report it. In a method that returns `Result<T>` or `Result`, return it: `return OrderErrors.NotFound();`. In any other method, throw it: `throw OrderErrors.NotFound();`. An endpoint answers both the same way. See [Return, throw, or validate](#return-throw-or-validate).
- Give a new method a `Result<T>` return type, or `Result` when it has no value, when its caller handles the failure or is an endpoint. Otherwise return the plain value and throw.
- Never catch an exception only to turn it into a `Result<T>`. Let it reach the exception handler or the retry policy, which already know it.
- Throw .NET's own exceptions for a bug (`ArgumentException`, `InvalidOperationException`), never an `Error`: a client must not read a defect as a business answer.
- Never put the key you looked up in the code or message of a `NotFoundError`: the client reads both. Say what was missing, and put the key in the log text: `throw OrderErrors.NotFound().ToException(message: $"No order {id}.");`.
- Return the value or the error itself: `return user;`, `return UserErrors.NotFound();`, or `return Result.Success;`. A value or an `Error` converts to `Result<T>`, and an `Error` to `Result`. Never use a `default` result of either type: it is neither outcome, and reading it throws `InvalidOperationException`.
- Read a `Result<T>` with `TryGetValue(out var value, out var error)` or a `switch` over the value and the error kinds, and a `Result` with `TryGetError(out var error)`. `Match` works on both. There is no `.Value` or `.Error` property. A job and a message consumer return the error. In a hosted service, which has nobody to return it to, call `GetValueOrThrow()`, or `ThrowIfFailed()` on a `Result`.
- Never drop a result: `await orders.CancelAsync(id);` loses the failure. Read it, return it, or throw its error with `GetValueOrThrow()`, or `ThrowIfFailed()` on a `Result`. The build warns with [`HF3001`](diagnostics.md#hf3001), also for an expression body and for a `Task<Result<T>>` returned as a `Task`. A project on `Headless.NET.Sdk` sees `EPC13` beside it for the plain statement. Write `_ =` only where the failure does not matter.
- Report a failure with a catalog entry first. Derive a type of your own only to match the failure by type, to read its members back, or to answer a status no kind has. Derive it from the kind that fits, which decides its HTTP status, its retries, and its exception: `: UnavailableError(ShippingErrors.Codes.CarrierFailed, "The carrier did not answer.", ("carrier", carrier))`. Pass the code, the message, and the values the client may read to the base constructor. A property you add to the derived type never reaches the response. `Error` is `closed` and `ValidationError` is sealed, so neither can be a base. A `switch` that handles every kind needs no default arm, and your types match the arm of their kind.
- Never serialize a `Result<T>` or a `Result`, or put one in a cache, message, or response body: `System.Text.Json` throws `NotSupportedException`. Serialize the value, or convert the result to an HTTP response.
- Scale `Money` only by a `decimal`: `price * 1.15m`. `*` and `/` never take another `Money`. `+` and `-` take a `Money` and throw `InvalidOperationException` when the currency codes differ.
- Use `Money` when an amount travels with its currency code. `MoneyAmount` is a `decimal` primitive with no currency code; `GetRounded()` rounds it to 2 decimal places with banker's rounding (`MidpointRounding.ToEven`).
- Treat a `null` bound of `Range<T>` as infinity: a `null` `From` is unbounded below and a `null` `To` is unbounded above. Never use `null` as a concrete point value.
- Check the result of `KeyedAsyncLock`'s timeout overload and `TryLock` for `null`. `LockAsync(key, timeout, timeProvider, ct)` returns `null` on timeout instead of throwing, and `TryLock(key)` returns `null` while another caller holds the key. Only `LockAsync(key, ct)` never returns `null`.
- Await each `KeyedAsyncLock` `ValueTask` exactly once. Never await it twice, store it, or read `.Result` before it completes. Hold the result as a `KeyedAsyncLock.Releaser`, not as `IDisposable`, or each acquire boxes it.
- Never re-acquire a `KeyedAsyncLock` key on the same flow before you release it. The lock is not reentrant, so the second acquire deadlocks.
- Use `ForEachAsync` when order matters. `ParallelForEachAsync` does not preserve order and defaults to `Environment.ProcessorCount` degree of parallelism; pass `-1` for unlimited.
- Use `Task.WhenAllBoundedAsync(operations, maxConcurrency)` when every operation must run even if one fails. It keeps at most `maxConcurrency` in flight, returns results in input order, and surfaces the failure after all complete, like `Task.WhenAll`.
- Match untrusted input with `RegexPatterns.*` directly. Every pattern takes linear time and has no match timeout, so none throws `RegexMatchTimeoutException`. Still cap the input's length yourself.
- Register GUID generation with `AddHeadlessGuidGenerator()` from `Headless.Hosting` (see [utilities.md](utilities.md#headlesshosting)). Resolve the keyed `IGuidGenerator` for `SequentialGuidType.SqlServer` only for SQL Server clustered primary keys, and `SequentialGuidType.Version7` (the default) for byte-ordered stores. `Version7` fragments SQL Server clustered indexes.
- Use the `Headless.Validators` types (`EgyptianNationalIdValidator.IsValid`, `TryParse`, and the rest) for boolean checks. For FluentValidation rules such as `EgyptianNationalId()`, use `Headless.FluentValidation`, and for phone rules `Headless.PhoneNumbers` (see [utilities.md](utilities.md#headlessfluentvalidation)).
- Read claims with `HeadlessClaimsPrincipalExtensions` (`GetUserId()`, `GetRoles()`, `GetTenantId()`, `AddOrReplace(...)`). Claim readers inspect only authenticated identities (preferring the primary authenticated identity), returning `null` or an empty set for unauthenticated identities. `GetRoles()` never returns `null`.
- Use the `Headless.IO` stream helpers (`GetAllBytesAsync()`, `GetAllText()`) instead of hand-rolled buffers. Use `SizeLimitedReadStream` when input past a limit must fail, and `ReadSlice` when the reader should see a clean end of stream at a fixed length.
- Point `AssemblyHelper.LoadAssemblies(...)` and `InvokeAllStaticMethods(...)` only at trusted, application-owned assemblies. They load into the default load context and run public static methods by name. Never point them at a user-writable upload, cache, or temp folder.
- Write the minutes suffix of `TimeUnit.Parse` in lowercase: `"5m"`. The `m` suffix is case-sensitive, so it is never read as months.
- Pass an `onError` handler to `action.Debounce(interval, timeProvider?, onError?)` when the action can throw. The action runs on a thread-pool timer callback, so without a handler its exception is swallowed. `interval` must be positive and at most `uint.MaxValue - 1` ms (~49.71 days).

## Core Concepts

### Return, throw, or validate

One `Error` describes a failure, whether you return it or throw it. The method's signature decides which: a method that returns `Result<T>` or `Result` returns the error, and any other method throws it.

When you design a new method, return `Result<T>`, or `Result` when it has no value, if its caller handles the failure. An endpoint counts as such a caller, because it answers with the result. When every caller would only pass the failure on, return the plain value and throw.

| Situation | Do this |
| --- | --- |
| An expected failure in a method that returns `Result<T>` or `Result` | `return OrderErrors.NotFound();` |
| An expected failure in any other method, such as an entity's method, an event handler, or an interface you do not own | `throw OrderErrors.Closed();` |
| A job | Return the error, which [ends the run or retries it](jobs/failures.md#return-an-error) |
| A message consumer | Return the error, which [ends the message or retries it](messaging/retries.md#classification) |
| A hosted service | Throw, or call `GetValueOrThrow()` on a `Result<T>` or `ThrowIfFailed()` on a `Result` |
| The request itself is malformed: a missing field, a bad format, a value too long | Write a FluentValidation validator, which answers 422 before your code runs |
| A rule on a named field needs data your validator does not have | Return or throw `Error.Validation("quantity", OrderErrors.QuantityTooSmall(1))`, the same 422 |
| A bug: a bad argument, a call in the wrong state | Throw `ArgumentException` or `InvalidOperationException`, or use `Argument` |
| A database, broker, or HTTP dependency failed | Let its exception through. Wrap it only when the client should see 503 instead of 500: `throw Error.Unavailable().ToException(exception);` |

```csharp
// The signature carries a result: return the error.
public async Task<Result<OrderView>> GetAsync(Guid id, CancellationToken ct)
{
    var order = await db.Orders.FindAsync([id], ct);

    if (order is null)
    {
        return OrderErrors.NotFound();
    }

    return OrderView.From(order);
}

// The signature carries none: throw it.
public void Ship()
{
    if (Status is OrderStatus.Closed)
    {
        throw OrderErrors.Closed();
    }

    Status = OrderStatus.Shipped;
}
```

### Results and errors

`Result<T>` holds either a value or an `Error`. `Result` is the form for an operation with nothing to return: `Result.Success` or an `Error`. A result never carries an HTTP success status: the endpoint picks 200, 201, 202, or 204 when it converts the result. `Error` is a closed `record`. Every error has a machine-readable `Code`, a human `Message`, and `Params`, structured parameters captured from the message or attached as wire-only metadata (`null` when there are none). Its kind decides the HTTP status and the exception:

| Error kind | Catalog kind | Factory without a catalog | Thrown as | HTTP |
| --- | --- | --- | --- | --- |
| `NotFoundError` | `not_found` | `Error.NotFound(code, message)` | `NotFoundException` | 404 |
| `ValidationError` | `validation` | `Error.Validation(...)`: `(field, message)` pairs, a field and its broken rules, or broken rules keyed by field | `ValidationFailedException` | 422 |
| `ConflictError` | `conflict` | `Error.Conflict(message)` or `(code, message)` | `ConflictException` | 409 |
| `UnauthenticatedError` | `unauthenticated` | `Error.Unauthenticated()` or `(code, message)` | `UnauthenticatedException` | 401 |
| `ForbiddenError` | `forbidden` | `Error.Forbidden(message)` or `(code, message)` | `ForbiddenException` | 403 |
| `PreconditionFailedError` | `precondition_failed` | `Error.PreconditionFailed()` or `(code, message)` | `PreconditionFailedException` | 412 |
| `RateLimitedError` | `rate_limited` | `Error.RateLimited(retryAfter)` or `(code, message, retryAfter)` | `RateLimitedException` | 429 with `Retry-After` |
| `UnavailableError` | `unavailable` | `Error.Unavailable()` or `(code, message)` | `UnavailableException` | 503 with `Cache-Control: no-store` |
| `InvalidRequestError` | `invalid_request` | `Error.InvalidRequest()` or `(code, message)` | `InvalidRequestException` | 400 |
| Your own type, derived from a kind other than `ValidationError` | none | your constructor | the exception of its kind | The status of its kind, or the one you map with `MapError<TError>(status)` |

- **Prefer the catalog.** `OrderErrors.NotFound()` has a constant for its code and a translated message. A factory called with a literal code gets the build warning [`HRESX100`](diagnostics.md#hresx100).
- **Use `InvalidRequestError` only at the HTTP boundary,** for a request that could not be read. A value that was read and breaks a rule is a `ValidationError`, which names the field.
- **Add what a kind knows with `with`.** `Error.Unavailable() with { RetryAfter = delay }` adds a known wait, and `Error.RateLimited(delay) with { Limit = 5, WindowSeconds = 60 }` states the budget.
- **Declare the values of a catalog error.** `"@closed": { "params": { "@closedAt": "DateTimeOffset" } }` beside the entry makes the call `OrderErrors.Closed(order.ClosedAt)`, and the OpenAPI document publishes the type. See [entry metadata](utilities.md#authoring-and-behavior).
- **Add a value to any other error with `WithParam`.** `Error.Conflict("The order is closed.").WithParam("closedAt", order.ClosedAt)` returns a copy of the same kind with one more entry in `Params`. On a catalog error, a key its entry does not declare gets the build warning [`HF3008`](diagnostics.md#hf3008). The client reads it, so never add a secret or an identifier the caller is not allowed to see.
- **Compare errors by value.** Two errors are equal when their kind, code, message, and the kind's own members are. `Params` does not count.

A `ValidationError` is one broken rule, or the set of broken rules by field. A catalog method returns one rule, which names no field, so give it one before you return or throw it: `Error.Validation("quantity", OrderErrors.QuantityTooSmall(1))`. A lone rule still answers 422, but under an empty field name, and the build reports it as [`HF3007`](diagnostics.md#hf3007). `Errors` on the set maps each field to its rules.

A factory called without a code takes one from `CommonErrorCodes`: `g:conflict`, `g:unauthenticated`, `g:forbidden`, `g:precondition_failed`, `g:rate_limited`, `g:unavailable`, or `g:invalid_request`. A `(field, message)` pair and the set of broken rules take `CommonErrorCodes.ValidationFailed`.

To read the params of one code, call `error.Find(code)` after `result.TryGetError(out var error)` succeeds. It returns the error itself when its code matches, or the first broken rule with that code in a set, and `null` when nothing matches. The comparison is ordinal and case-sensitive.

`Result<T>` is a C# union, so `result switch { Order order => ..., NotFoundError missing => ..., Error error => ... }` works on it. `Result` has no value to match on and is not a union: a `switch` over error kinds does not work on the result itself. Take the error first:

```csharp
public async Task<Result> CancelAsync(Guid id, CancellationToken ct)
{
    var refund = await payments.RefundAsync(id, ct); // Result

    if (refund.TryGetError(out var error))
    {
        return error is NotFoundError ? Result.Success : error; // never paid, so nothing to refund
    }

    return Result.Success;
}
```

### Thrown errors

`throw Error.X(...)` raises the exception in the table, because an `Error` converts to it. `GetValueOrThrow()` on a `Result<T>` and `ThrowIfFailed()` on a `Result` throw the same exception for a failed result.

- **Catch by kind.** `catch (NotFoundException)` catches every thrown `NotFoundError`, and `catch (ErrorException)` every thrown error. The framework's refusals join the kind they answer with: `MissingTenantContextException` and `TenantMismatchException` are `ForbiddenException`s, `CrossTenantWriteException` and `VersionMismatchException` are `ConflictException`s, and `AttemptLimiterUnavailableException` is an `UnavailableException`. When you retry on a conflict, exclude `CrossTenantWriteException` first.
- **Read the error.** `exception.Error` is the `Error` that was thrown, with its `Code` and `Message`. `ValidationFailedException.Errors` gives the errors of each field by its name, and `RateLimitedException.RetryAfter` and `UnavailableException.RetryAfter` (`null` when not known) give the delay. Match on the kind for anything else it adds: `if (exception.Error is RateLimitedError { Limit: var limit })`.
- **Add a cause or a log message with `ToException`.** `throw OrderErrors.Closed().ToException(exception, $"Order {id} was closed by {userId}.");`. Both arguments are optional and reach only the logs. The client reads the error's own code and message. Without a log message, the exception's message is the error's code and message.
- **Derive a type only when code catches it by name,** and throw that type by its constructor. `public sealed class OrderClosedException(Guid id) : ConflictException(OrderErrors.Closed(), $"Order {id} is closed.");`. It answers as its base does, with no mapping. An exception that needs another base class implements `IHasError` instead, as `LockAcquisitionTimeoutException` does over `DistributedLockException`.
- **Carry a wait.** An exception that implements `IHasRetryAfter` (`TimeSpan? RetryAfter`) tells Messaging and Jobs how long to hold the next attempt back ([A wait the dependency asks for](reliability.md#a-wait-the-dependency-asks-for)). `RateLimitedException` and `UnavailableException` implement it. Implement it on the exception of a client whose provider sends `Retry-After`.
- **Mind the conversion.** An `Error` passed where a parameter expects an `Exception` converts to its exception too, one with no stack trace. Log the error's `Code` instead of passing the error to a logger's `exception` parameter.

### Domain primitives and value objects

Two kinds of strongly-typed values exist, and both have value equality:

- **Generated primitives** (`UserId`, `AccountId`, `MoneyAmount`, `Month`) implement `IPrimitive<T>`, wrap one value, validate it on creation, and come with JSON and `TypeConverter` support. They convert only explicitly: write `new UserId(text)` to wrap a raw value and `(string)userId` or `userId.ToString()` to unwrap it.
- **Hand-written value objects** (`Money`, `PhoneNumber`, `GeoCoordinate`, `FullGeoCoordinate`, `Range<T>`, `PreferredLocale`) validate in the constructor and throw on invalid input, so an instance that exists is valid. A `GeoCoordinate` never holds a latitude outside `[-90, 90]`.

Use them in domain signatures instead of a raw `Guid`, `decimal`, or `(double, double)`.

### GUID ordering strategy

`Guid.NewGuid()` fragments clustered indexes. `IGuidGenerator` takes the ordering from `SequentialGuidType`:

- `Version7` produces RFC 9562 UUIDv7 values that sort correctly in byte-ordered stores such as PostgreSQL. It is the default.
- `SqlServer` produces EF Core "comb" GUIDs arranged for SQL Server's `uniqueidentifier` sort order. SQL Server sorts the timestamp bytes of a `Version7` value last, so `Version7` fragments its clustered keys.

A store that persists GUIDs resolves the keyed strategy that matches it, not the unkeyed default.

### Deterministic time and time zones

Inject `TimeProvider` for every time your code reads, instead of `DateTime.UtcNow`, so tests drive it with `FakeTimeProvider`. For the `ICurrentTimeZone` abstraction, see [context.md](context.md).

- `FixedTimezoneTimeProvider` pins one `TimeZoneInfo` for local-time conversions.
- `ChangeableTimezoneTimeProvider.ChangeTimeZone(...)` changes the zone until you dispose its result. It supports one writer: nested changes restore out of order.
- `TimezoneConstants` resolves IANA zone IDs through `TimeZoneInfo.FindSystemTimeZoneById`. Linux and macOS read the system database. Windows resolves IANA IDs through ICU, so they fail in NLS or globalization-invariant mode.
- `timeProvider.Delay(...)` and `timeProvider.CreateCancellationTokenSource(...)` call the BCL's `TimeProvider` overloads of `Task.Delay` and `CancellationTokenSource`. If your project also references `Microsoft.Bcl.TimeProvider` and imports both `System` and `System.Threading.Tasks`, the call is ambiguous (CS0121). Remove that package reference.
- `NormalizeToUtc()` coerces a `DateTime` of untrusted `Kind` to UTC before it becomes a `DateTimeOffset`. External SDKs often return `Unspecified`.

---

## Headless.Extensions

The base utility library: extension methods, helpers, constants, and exceptions shared by every `Headless.*` package.

### Setup

```bash
dotnet add package Headless.Extensions
```

```csharp
using Headless.Primitives;

public async Task<Result<User>> GetUserAsync(Guid id, CancellationToken ct)
{
    var user = await _repo.FindAsync(id, ct);
    if (user is null)
        return Error.NotFound(UserErrorCodes.NotFound, "The user was not found.");

    return user;
}

// Read either outcome.
if (result.TryGetValue(out var user, out var error))
    logger.LogInformation("Hello {Name}", user.Name);
else
    logger.LogWarning("{Code}", error.Code);

// Or handle each kind you care about.
var message = result switch
{
    User u => $"Hello {u.Name}",
    NotFoundError => "No such user.",
    Error e => e.Message,
};

// Where a failure can only be a bug, turn it into an exception.
var required = result.GetValueOrThrow();
```

**Verify:** no startup signal; the package registers nothing. Prove each behavior your code relies on with a unit test assertion, such as `keyedLock.TryLock(key)` returning `null` while another caller holds `key`.

#### Bounded vs. ordered iteration

```csharp
// Unordered, bounded concurrency (default: Environment.ProcessorCount).
await users.ParallelForEachAsync(degreeOfParallelism: 5, action: async u => await ProcessAsync(u));

// Ordered, sequential, with index + cancellation.
await users.ForEachAsync(async (u, index, token) => await ProcessAsync(u, index, token), ct);
```

#### Size-limited reads

```csharp
using Headless.IO;

await using var limited = new SizeLimitedReadStream(source, maximumBytes: 1024 * 1024, leaveOpen: true);

try
{
    await limited.CopyToAsync(destination, cancellationToken);
}
catch (StreamSizeLimitExceededException)
{
    // Reject the oversized input. The stream probes at most one byte beyond the limit.
}
```

#### Keyed async locking (stampede protection)

```csharp
using Headless.Threading;

var keyedLock = new KeyedAsyncLock();

// Unbounded: never returns null.
using (await keyedLock.LockAsync(key, ct))
{
    // critical section scoped to `key`
}

// Bounded: returns null on timeout — degrade instead of blocking forever.
using var releaser = await keyedLock.LockAsync(key, TimeSpan.FromSeconds(2), TimeProvider.System, ct);
if (releaser is null)
{
    // timed out — skip work, serve stale, or return a miss
}

// Non-blocking: null when another caller holds the key. Keep the struct when ownership moves elsewhere.
if (keyedLock.TryLock(key) is { } held)
{
    _ = RefreshInBackgroundAsync(key, held); // takes a KeyedAsyncLock.Releaser and disposes it when done
}
```

#### Ambient scoped values

```csharp
using Headless.Threading;

// One instance per concept, in a static field or a singleton service.
private static readonly AmbientValue<string> _Operation = new();

using (_Operation.Push("import"))
{
    // _Operation.Current is "import" here and in every task started here.
}
// _Operation.Current is null again.
```

#### EF Core predicate composition

```csharp
using Headless.Linq;

var filter = PredicateBuilder.True<Product>()
    .And(p => p.Price > 0)
    .And(p => p.IsActive);

var products = await dbContext.Products.Where(filter).ToListAsync(ct);
```

#### Egyptian national ID

```csharp
using Headless.Validators;

if (EgyptianNationalIdValidator.IsValid("29901011234567")
    && EgyptianNationalIdValidator.TryParse("29901011234567", out var year, out var month, out var day, out var governorate))
{
    var birthDate = new DateOnly(year, month, day);
    // governorate is the Arabic governorate name
}
```

### API by namespace

- **`Headless.Collections`**: `ParallelForEachAsync` (bounded concurrency, unordered) and `ForEachAsync` (sequential and ordered, with index and cancellation overloads); `DetectChanges` (classifies items by key as added, removed, updated, or unchanged); `EquatableArray<T>` (an array with value equality; two non-empty arrays are equal only when they use equal comparers, where `null` means `EqualityComparer<T>.Default`, and any two empty or default arrays are equal with hash code `0`); `VersionedRingBuffer<T>` (a thread-safe buffer of the newest N items with a change version to wait on); `ComparerFactory`; `TypeList` and `ITypeList`. The `HeadlessEnumerableExtensions` materializers `AsList`, `AsArray`, `AsICollection`, `AsIList`, `AsIReadOnlyCollection`, `AsIReadOnlyList`, `AsISet`, `AsHashSet`, and `AsDictionary` return the source itself when it already has the requested type, and otherwise copy it.
- **`Headless.Linq`**: `PredicateBuilder` composes EF Core `Expression<Func<T, bool>>` filters: `True` and `False` seeds, `And`, `Or`, `Not`, `AndNot`, `OrNot`, and folds over an `IEnumerable`.
- **`Headless.Threading`**: `AmbientValue<T>` (a value scoped to the async flow, overridden with `Push`); `KeyedAsyncLock` (per-key async mutual exclusion); `TransientRetry.RunAsync` (bounded retry of self-contained work); `ReconnectBackoff` (the wait of a reconnect loop); `HeadlessTaskExtensions` (`Forget`, `GetResultOrDefault`, `WithAggregatedExceptions`, `DelayedAsync`, `WhenAllBoundedAsync`); `HeadlessAsyncExExtensions` (timeout and safe waits over Nito.AsyncEx primitives); `Async.RunSync` and `Async.Using`; `InterlockedExtensions.InterlockedRaiseTo` (a lock-free, raise-only maximum on a `ref long`).
- **`Headless.IO`**: `ReadOnlySequence<byte>.ToStream()`, `NonSeekableStream` (supports `DisposeAsync`, timeouts, and APM forwarding), `ActionableStream` (runs a dispose action once), `ReadSlice`, `SizeLimitedReadStream` (throws `StreamSizeLimitExceededException` past its limit), `GetAllText`, `GetAllBytes`, `WriteText` and their `Async` forms, and `CalculateMd5Async`. `IMimeTypeProvider` and `MimeTypeProvider` map file names to content types. `FileNames` sanitizes untrusted names (removing C0/DEL/C1 controls, Unicode bidi overrides/isolates, unpaired surrogates, and trailing dots/spaces, neutralizing `.`/`..` and Windows reserved device names, capping unencoded names to 255 UTF-8 bytes, and HTML-encoding display names) and builds Unicode-normalized save names from unencoded stems. `FileHelper` reads and writes with retry and saves batches without path traversal. `DirectoryHelper` validates single cross-platform directory names (rejecting blank names, `.`/`..`, trailing dots or spaces, and invalid file-name characters; Windows device names such as `CON` are not checked), compares paths the way the platform does, and checks sub-directories.
- **`Headless`** (root namespace): `IGuidGenerator`, `SequentialGuidType`, `SequentialGuidGenerator`, and `SequentialGuid`; `DisposableFactory` and `IHasIsDisposed`; `FixedTimezoneTimeProvider`, `ChangeableTimezoneTimeProvider`, and `TimezoneConstants`; `CultureHelper`, `StringHelper`, `OsHelper`, `ProcessHelper`, and `ExecutableFinder` (skips empty `PATH` entries, requires a Unix execute bit on non-Windows, and requires `PATHEXT` extensions on Windows including for dotted names); the constants `RegexPatterns`, `LanguageCodes`, `EnvironmentNames`, `EnvironmentVariables`, `HeadlessDiagnostics` (named `ActivitySource` and `Meter` factories), `SqlErrorCodes`, `StorageIdentifier`, and `StorageProvider` (SQL identifier rules per provider); `RelationalFaults`, `RelationalVersionedWrite`, `FailureFingerprint`, `SqlLikePattern`, and `LogSanitizer`.
- **`Headless.Reflection`**: `ReflectionHelper` (attribute lookup including inherited properties/events, cached generic subclass checks), `HeadlessTypeExtensions` (friendly names including nested generic chains and arrays, nullable, enum, and closed `Task<T>` unwrapping, base-class enumeration), `TypeHelper` (`GetDerivedTypes` returns only publicly visible, closed, concrete classes), `AssemblyInformation` (entry-assembly metadata; `CommitNumber` is `null` when no `+` build-metadata segment exists), `AssemblyHelper`, and `ObjectPropertiesHelper` (cached by-name property writes: `TrySetProperty` with a value factory, `TrySetPropertyValue` with a value, and `TrySetPropertyToNull`).
- **`Headless.Validators`** (boolean checks, not FluentValidation rules): `EgyptianNationalIdValidator` (`IsValid`, and `TryParse` returning the birth date and governorate), `GeoCoordinateValidator`, `EmailValidator`, `HttpTokenValidator`, and `EnumNameValidator` (`IsDefinedName` and cached `GetNames`). `MobilePhoneNumberValidator` ships in `Headless.PhoneNumbers`.
- **`Headless.Http`**: `ContentTypes`, `HttpHeaderNames`, `BasicAuthenticationValue` and `AuthenticationHeaderFactory` (both refuse a colon in the user name, because RFC 7617 ends the name at the first one; pass a preformatted value, or an empty user name, through the single-string overload), and `HeadlessHttpStatusCodeExtensions`.
- **`Headless.Security`**: `JwtClaimTypes`, `UserClaimTypes`, `AuthenticationConstants`, and `IPasswordGenerator`, `PasswordGenerator`, and `GeneratePasswordOptions`. The generator builds a password from your policy (length, required character sets, and `RequiredUniqueChars`) and uses `RandomNumberGenerator` for every pick and for the shuffle.
- **Smaller namespaces**: claims (`HeadlessClaimsPrincipalExtensions`), `Headless.Text` (`LookupNormalizer`, `IgnoreCaseStringComparer`, `FormattedStringValueExtractor`), `Headless.Network` (`IpAddressHelper`), `Headless.Xml` (`XmlHelper`: `IsValidXml`, `IsValidXmlAsync`, encode, and decode), and `Headless.UI` (`DebounceExtensions`).
- **BCL extensions** in `System.*` namespaces: `HeadlessStringExtensions`, `HeadlessDateTimeExtensions`, `HeadlessDateTimeOffsetExtensions`, `HeadlessTimeSpanExtensions`, `HeadlessNumberExtensions`, `HeadlessEnumExtensions`, `HeadlessEnumerableExtensions`, and more.
- **Processes**: `ProcessStartInfo.RunAsTaskAsync` and `ProcessHelper.RunAsTaskAsync` run to exit and return a `ProcessResult`. `ProcessStartInfo.RunAndStreamAsync` and `ProcessHelper.RunAndStreamAsync` return an `IAsyncEnumerable<ProcessStreamedOutput>` of output lines followed by the exit code. `ProcessHelper` redirects and closes standard input immediately so non-interactive child commands receive EOF instead of blocking on host stdin. `Process.TryToKill` kills a process tree on a best-effort basis.

### Configuration

None. The package has no options and no DI registration.

### Design and runtime behavior

The package registers no services, starts no hosted service, and changes no process-level state.

- **`Money`.** `*` and `/` take a `decimal` factor and round the result to 2 decimal places with `MidpointRounding.ToEven`. `+` and `-` require matching currency codes. Comparison operators accept a `Money` or a `decimal`. `Money` is a total order: a list with mixed codes sorts by code, then by amount.
- **`Range<T>`.** Range-to-range containment, overlap, and `RemoveConflictRangeParts` compare the lower and upper bounds separately. Subtracting `[m, p]` from `[null, z]` can return both `[null, predecessor(m)]` and `[successor(p), z]`. The value-level containment overloads test a single point.
- **`KeyedAsyncLock`.** Acquiring a free key completes synchronously and allocates nothing; only a wait for a held key allocates. Disposing a `Releaser` twice, disposing a copy after the lock was released (even after another caller took the key), and disposing `default(Releaser)` all do nothing. The `LockAsync` overloads report argument, disposed, and cancellation failures through the returned `ValueTask`, never as a throw from the call; finite timeouts must be positive and at most `uint.MaxValue - 1` ms (~49.71 days). `TryLock` throws them directly. The timeout overload takes a `TimeProvider`, so tests drive it with `FakeTimeProvider`. `Dispose()` releases the lock's internal resources.
- **`TransientRetry.RunAsync`.** It makes at most `TransientRetry.MaxAttempts` (3) attempts and retries only a failure your `isTransient` predicate accepts. Before retry `n` it waits `n × U(10 ms, 50 ms)` on the `TimeProvider` you pass, so colliding callers do not retry in step and tests drive it with `FakeTimeProvider`. It checks cancellation before each attempt and during each delay. A rejected failure, or the last attempt's failure, propagates as thrown, never wrapped. Each attempt must start from scratch with its own connection and transaction. Never use it inside a caller's transaction, because only the transaction's owner can retry that work. An overload takes `maxAttempts` and a `retryDelay(failedAttempt)` function for contention on a different time scale. Both overloads accept a `Func<CancellationToken, ValueTask<T>>` or a `Func<CancellationToken, ValueTask>`, with identical attempts, delays, predicate, and cancellation.
- **`ReconnectBackoff`.** `WaitAsync(token)` waits the current `Delay`, then doubles the nominal delay from `FirstDelay` (1 second) up to `Ceiling` (30 seconds). Call `Reset()` once the connection is up. Each delay is jittered within `[0.75×, 1×]` of the nominal value, never below the 1-second floor or above 30 seconds, so a fleet that loses its server does not reconnect in step. `WaitAsync` returns `false` when the token is cancelled during the wait, instead of throwing. The waits run on `TimeProvider.System` unless you pass a clock; pass one only in a test of the loop itself. An instance is not thread-safe, so give each reconnect loop its own. `ReconnectBackoff.Jitter(nominal, floor, random)` exposes the band for a caller that keeps its own nominal delay and floor.
- **`VersionedRingBuffer<T>`.** It keeps the newest `Capacity` items and drops the oldest on `Add`. Every add, and every `Remove` or `Clear` that removes an item, increments `Version`. `Add(sequence => item)` passes the new version to your factory as the item's sequence, so sequences increase strictly in insertion order: store it on the item and filter on it to read only what changed since a version you saw. The factory and every predicate run under the buffer's lock, so read a clock inside the factory to keep timestamps in sequence order, keep them short, and never call back into the buffer from them. `ToListNewestFirst(match, limit)` returns a snapshot. `WaitForChangeAsync(knownVersion, token)` returns at once when the version already differs, and otherwise completes on the next change, resuming the waiter off the writer's thread. A factory that throws leaves the buffer and its version unchanged.
- **`ParallelForEachAsync` and `ForEachAsync`.** `ParallelForEachAsync` runs through `Parallel.ForEachAsync` with no order guarantee. `ForEachAsync` runs one item at a time, in order, and checks cancellation before each item.
- **`SqlLikePattern`.** `Escape` returns user text that matches itself literally, `StartsWith` appends `%` to the escaped text, and `Contains` wraps it in `%`. Each prefixes `\`, `%`, `_`, and `[` with `\`, so the query must name `\` as the escape character: `LIKE @p ESCAPE '\'`, or `EF.Functions.Like(column, pattern, SqlLikePattern.EscapeCharacter)`. Without the escape clause, SQL Server and SQLite treat `\` as an ordinary character and the pattern stops matching. One pattern serves every provider. The column's collation (or `ILIKE`) decides case sensitivity, not the pattern. A `null` value throws `ArgumentNullException`, so check the filter before you build its pattern.
- **`LookupNormalizer`.** `NormalizeUserName`, `NormalizeEmail`, and `NormalizePhoneNumber` first call `RemoveInvisibleFormattingMarks()`, then trim, so spaces inside a pasted bidi wrapper are trimmed too. User names and emails are then NFC-normalized and upper-cased. Phone numbers lose ASCII spaces and get ASCII digits; other separators, the no-break space included, stay. Each returns `null` for `null` input and `""` for blank or marks-only input. A key stored by an earlier version from input that carried a mark no longer matches: normalize it again.
- **`RemoveInvisibleFormattingMarks()`.** A `string` extension that removes U+061C, U+200B to U+200F, U+202A to U+202E, U+2060, U+2066 to U+2069, and U+FEFF, and returns the same instance when there is none. It keeps every other character, including the rest of Unicode category `Format` (such as the soft hyphen and the Arabic number signs). Use it on identifiers and lookup keys, not on display text: it breaks emoji joined by U+200D, the U+200C spelling of Persian words, and mixed-direction ordering.
- **`LogSanitizer.Sanitize(value, maxLength)`.** Pass every untrusted string through it before it becomes a log property or part of an exception message: a request header, a correlation ID, or a value read from a message broker. It strips every control character (line breaks and tab included), U+2028 and U+2029, the bidi overrides and isolates U+202A to U+202E and U+2066 to U+2069, and every surrogate code unit U+D800 to U+DFFF, so characters outside the Basic Multilingual Plane, such as emoji, disappear too. Of an ANSI escape sequence it strips only the ESC character, so `\u001b[31m` leaves the inert text `[31m`. A value longer than `maxLength` before stripping is cut and ends in `...`, which counts toward `maxLength`, even when stripping alone would have made it fit. A `maxLength` of 3 or less turns such a value into `...` alone. To cap a field at exactly N characters with no suffix, call `Sanitize(value)` and cut the result yourself. A value that needs no change is returned as the same instance, `null` returns `null`, and a negative `maxLength` throws `ArgumentOutOfRangeException`.
- **`RelationalFaults`.** It reads a caught database exception without a driver reference. `FindDatabaseException(exception)` returns the outermost `DbException` in the inner-exception chain. `GetSqlServerErrorNumbers(dbException)` returns every error number of a SqlClient `SqlException` (`Microsoft.Data.SqlClient` or `System.Data.SqlClient`) in reported order, or an empty list for another driver. `IsUniqueViolation(exception)` takes the exception as thrown (an EF `DbUpdateException` or the `DbException`) and recognizes SQLSTATE `23505` (PostgreSQL, or any driver that reports SQLSTATE), SQL Server `2627` or `2601` in any error, and SQLite extended code `2067` or `1555`. `IsUniqueViolation(exception, out var constraintName)` also returns the violated constraint or unique index name: PostgreSQL's `ConstraintName` field (Npgsql), or SQL Server's English message for `2627` and `2601`. The name is `null` when SQL Server localizes the message for the session's language, and always on SQLite, while the result stays `true`. Match SQL Server errors with `GetSqlServerErrorNumbers`, never with `SqlException.Number`, which holds only the first error, and SQL Server does not always report the duplicate key or deadlock first. Every member throws `ArgumentNullException` for a `null` argument.
- **`RelationalFaults` constraint checks.** Each takes the exception as thrown and reads SQLSTATE or provider-specific error numbers. `IsReferenceViolation(exception, out var constraintName)` recognizes a foreign key: PostgreSQL `23503` (a missing row, or a `NO ACTION` key refusing a delete) and `23001` (a `RESTRICT` key, EF Core's `DeleteBehavior.Restrict`), SQL Server `547`, and SQLite extended code `787`, or `1811` with the message `FOREIGN KEY constraint failed` for a `RESTRICT` key. Match both PostgreSQL codes through this method, never `23503` alone, because a `RESTRICT` key raises `23001`. SQL Server reports a CHECK constraint under the same `547`, so the English message tells them apart; under a language that localizes the message, a `547` counts as a foreign key with a `null` name. `IsCheckViolation(exception, out var constraintName)` recognizes PostgreSQL `23514`, a SQL Server `547` whose English message names a CHECK constraint, and SQLite `275`. `IsExclusionViolation(exception, out var constraintName)` recognizes PostgreSQL `23P01`, raised when an `EXCLUDE` constraint refuses a row that conflicts with an existing one; SQL Server and SQLite have no exclusion constraints, so it never matches there. `IsNotNullViolation` recognizes PostgreSQL `23502`, SQL Server `515`, and SQLite `1299`. `IsMaxLengthExceeded` recognizes PostgreSQL `22001`, SQL Server `8152` or `2628`, and SQLite `SQLITE_TOOBIG` (`18`); SQLite never enforces a declared length such as `varchar(64)`. `IsNumericOverflow` recognizes PostgreSQL `22003` and SQL Server `8115` or `220`. SQLite has no mapped numeric-overflow code. SqlClient refuses a `decimal` parameter beyond its declared precision with `ArgumentException` before the server sees it, so an EF Core save of too many digits to SQL Server returns `false`: validate the range yourself. The constraint name comes from PostgreSQL's `ConstraintName` field or SQL Server's English message, and is always `null` on SQLite. SQL Server checks can find matching codes after the first error. MySQL and Oracle have no provider-specific mapping. SQLSTATE checks apply whenever a driver reports one of the listed states.
- **`RelationalFaults.IsConcurrencyConflict`.** It recognizes unique violations, PostgreSQL `40001` and `40P01`, SQL Server `1205`, `3960`, and `3961` in any error, and SQLite busy or locked results. It accepts EF wrappers. After the failed transaction is disposed, these conflicts permit a fresh read and a conditional retry, even when commit reported the error. Connection failures, timeouts, and an unclassified `DbException` return `false`. A `false` result does not establish the commit outcome. An uncertain commit needs a storage check, not blind replay.
- **`RelationalFaults.IsLockNotAvailable`.** It recognizes PostgreSQL `55P03` and SQL Server `1222` in any error: a no-wait lock met a locked row, or a statement exceeded the session's lock timeout. On PostgreSQL the transaction is aborted, so try again only in a new one.
- **`RelationalFaults.IsClientTimeout`.** It recognizes a command, commit, or connection attempt the client stopped waiting for: Npgsql's exception wrapping a `TimeoutException`, and SQL Server `-2` in any error, or in the connection attempt that SqlClient reports beneath error `0` when it cannot recover a broken idle connection. The write may have been applied, so send it again only when repeating it is safe. It returns `false` for PostgreSQL's `statement_timeout` (`57014`, the same code as a cancelled query), for an exhausted SqlClient connection pool (an `InvalidOperationException`), and for a plain `TimeoutException`.
- **`RelationalColumnLength.EnsureFits(value, maxLength, option)`.** It throws `ArgumentException` when a text value does not fit its column, and the message names the option that sizes the column, never the value. Call it before the first statement of a write, because on PostgreSQL a refused statement also ends the caller's transaction. A value whose code points fit is left to the database, because PostgreSQL counts code points and SQL Server counts UTF-16 units.
- **`RelationalVersionedWrite.ExecuteAsync(attempt, readVersion, expectedVersion, conflictMessage, cancellationToken)`.** It runs a write that may commit only while a group of rows still has the version the caller read. Use it in a custom storage provider's compare-and-write instead of your own retry loop. Each `attempt` opens its own transaction, checks the version inside it (throwing `DBConcurrencyException` on a mismatch), writes, computes the version the write leaves, calls `attempt.BeginCommit(resultVersion)`, commits, and returns that version. `readVersion` reads the group outside any transaction. On a concurrency conflict (`RelationalFaults.IsConcurrencyConflict`), even one reported by the commit, it reads again: a changed version throws `DBConcurrencyException`, and an unchanged one runs a fresh attempt, up to `MaxAttempts` (3), then throws `DBConcurrencyException` too. Any other failure after `BeginCommit` has an unknown outcome and is never replayed: it returns the current version when that equals the one the attempt meant to leave, and otherwise rethrows the original failure. Every other failure, a failed re-read, and cancellation rethrow the original failure. The version must change on every insert, update, or delete in the group, and new rows need fresh identities, or a lost reply can be confirmed wrongly. Under an EF Core execution strategy, run the strategy inside `attempt` and return its failure as a value, so the strategy never replays an uncertain commit.
- **`FailureFingerprint`.** It groups failures by cause for a dashboard. `Compute(exception)` returns `v1:` and 16 lowercase hex characters. `ForCause(cause)` returns `v1:` and a fixed cause name (`v1:lease-lapsed`) for a failure with no exception. `VersionPrefix` is `v1:`. Jobs stores the value on its run rows (see [jobs.md](jobs/operations.md#failure-fingerprint)).
  - `Compute` unwraps only `AggregateException` (its first inner exception) and `TargetInvocationException`. An exception your code wraps around another is fingerprinted as the wrapper.
  - An exception that carries an `Error` adds the error's `Code`, so two `ConflictException`s thrown by one method group apart when their codes differ.
  - It hashes the innermost exception type's full name (with its type arguments, without assembly names, so a new assembly version keeps the group) and the top three stack frames whose declaring type is outside `System.*` and `Microsoft.*`, as `Namespace.Type.Method` without line numbers. A lambda, local function, or async state-machine frame counts as its declaring method. The message never takes part, because it carries IDs that split one cause into many groups.
  - Call `Compute` where you record the failure, while the exception has its stack trace. An exception that was never thrown hashes its type alone.
  - `ForCause` accepts only lowercase ASCII letters, digits, and hyphens, and refuses a 16-character all-hex name, so a fixed cause never equals a computed value. It throws `ArgumentException` otherwise.
  - A changed algorithm gets a new version prefix, so stored `v1:` values keep their groups.
- **`RegexPatterns`.** Every pattern uses `RegexOptions.ExplicitCapture`, matches in time linear in the input, and has an infinite match timeout, as the `StorageIdentifier` patterns do. A match timeout measures wall-clock time, so a busy machine would fail short, valid input. `Url`, `FilePathUrl`, `Quotes`, `HtmlComments`, `HtmlScripts`, and `HtmlStyles` run on `RegexOptions.NonBacktracking` and are built on first use; the rest are source-generated. `MatchTimeout` and `MatchTimeoutMilliseconds` (200 ms) are for a pattern of your own whose matching time you cannot bound. Handle `RegexMatchTimeoutException` where you use them. Every whole-value pattern (email, IP, URL, file path, XML tag, slug, username, numbers, national ID, dates, and the `StorageIdentifier` patterns) ends in `\z`, so `"a@b.com\n"` does not validate. Numeric, IP, date, and URL host patterns match ASCII `[0-9]` digits only. `HtmlScripts` and `HtmlStyles` match case-insensitively with tag-name word boundaries and allow whitespace before `>` in closing tags. `EmailValidator` uses the HTML5 living-standard email pattern, which allows a domain without a dot. Pass `requireDotInDomainName` to require one.
- **`CultureHelper`.** `Use(culture, uiCulture)` temporarily sets `CultureInfo.CurrentCulture` and `CultureInfo.CurrentUICulture` and restores both on dispose, even when nested scopes are disposed out of order; `UseOverrides(culture, uiCulture)` accepts nullable overrides and returns `null` when both target references already match the active cultures. `TryGetCultureInfo(cultureCode, out culture)` and `IsValidCultureCode(cultureCode)` validate against a precomputed lookup of non-invariant runtime cultures, their short forms without a script (`zh-CN` for `zh-Hans-CN`), legacy aliases, and pseudo-locales (including ICU regions such as `ar-001` and `en-AE`). They reject blank values, invariant aliases (`"und"`), alternate sort names (`de-DE_phoneb`), Unicode extensions (`ar-SA-u-ca-gregory`), and unknown tags without populating the process-wide `CultureInfo` cache, so they are safe for untrusted input. `TryResolveTags(...)` applies the shared explicit-override and ambient-capture rules used by Messaging and Jobs. `GetBaseCultureName`, `SetCurrentThreadCulture`, and `IsRtl` remain available.
- **String comparisons, claims, and text helpers.** Claim type matching is `OrdinalIgnoreCase`. `HeadlessClaimsPrincipalExtensions` and `HeadlessIdentityClaimsExtensions` claim readers inspect only authenticated identities; `IsSignedIn` requires an authenticated identity and a non-blank scheme; `AddOrReplace` and `RemoveAll` skip external claims not owned by the identity. `GetRoles()` returns an ordinal `ImmutableHashSet<string>`, empty when there are no roles. `LookupNormalizer` returns `null` only for `null` input and returns `string.Empty` for blank strings so Identity lookups never match `NULL` rows. `FormattedStringValueExtractor` rejects adjacent placeholders without separating constant text (`FormatException`). `string.ToEnum<T>()` constrains `T` to `Enum` and accepts only defined member names (rejecting numeric strings and comma lists). `string.TryParse<T>(out T?)` uses `CultureInfo.InvariantCulture`. `string.IsIp4()` rejects leading-zero octets, matching `RegexPatterns.Ip4`. `ExtraProperties` keys use `StringComparer.Ordinal`. `DirectoryHelper` compares paths case-insensitively on Windows and macOS and case-sensitively on Linux. ID and claim parsing uses `CultureInfo.InvariantCulture`.
- **`ObjectPropertiesHelper.TrySetPropertyValue`.** It evaluates its argument whether or not the target property exists. Pass a clock read, a new GUID, or any other value with a visible side effect through `TrySetProperty(obj, name, () => value)`, whose factory runs only when the property is set. All `TrySetProperty*` overloads resolve inherited base-class `private set`/`private init` properties, reject unboxed value types (box as `object` to mutate in place) and incompatible value types with `ArgumentException`, and cache only properties that exist on the target type.
- **`AmbientValue<T>`.** `Current` is the value of the innermost open `Push` in this async flow, or `default` when none is open. Disposing a handle ends its scope in every task that inherited it, so a task that outlives the scope stops seeing the value. Handles may be disposed in any order, and disposing twice does nothing; neither throws. `Push(default)` hides an outer value, so use a nullable value type (`AmbientValue<MyStruct?>`) when "no scope" must differ from a pushed `default`. Each instance is its own slot: two instances never see each other's scopes.
- **`DisposableFactory.Create<TState>`.** Pass a `static` lambda and put what it needs in `state` (a tuple works) to avoid a closure per call. The state is copied at creation, so later changes to a caller's struct local are invisible to the callback. The callback runs at most once across repeated `Dispose` and `DisposeAsync` calls.
- **IO.** `GetAllBytesAsync` and `ReadAllBytesAsync` use the framework's async `File.*` APIs and pre-size the buffer when the stream length is known; `GetAllBytes` and `GetAllBytesAsync` return the bytes actually read if a seekable stream reaches EOF before its reported length, `GetAllBytesAsync` and `CreateMemoryStreamAsync` honor cancellation before seeking or allocating (and `CreateMemoryStream`/`CreateMemoryStreamAsync` dispose the allocated buffer if copying fails), and `WriteTextAsync` flushes with the caller's token. `FileHelper` stages each save to a temporary file in the target folder and moves it into place only after the full stream is written, so a failed or cancelled save leaves any existing file intact (the replacement is a new file with new-file permissions, and a link at that path is replaced rather than followed). Copy retries run up to three times with 100, 200, and 400 ms delays only for seekable streams and only on a plain `IOException` (not derived subtypes such as `StreamSizeLimitExceededException` or `DirectoryNotFoundException`); moving the finished file into place retries for every stream on a plain `IOException` or `UnauthorizedAccessException`. It creates missing parent directories for nested relative names after checking cancellation, rejects blank names, rooted paths, traversal sequences, and names that end with a directory separator or a `.` segment before writing, bounds batch-save concurrency to `ProcessorCount`, and returns one `OperationCanceledException` per unsaved blob when a batch is cancelled rather than throwing. `ActionableStream` runs its dispose action once across `Dispose`, `Close`, and `DisposeAsync`, and still disposes the inner stream when the action throws.
- **`RunAsTaskAsync` and `RunAndStreamAsync`.** `RunAndStreamAsync` starts the process when enumeration begins, not when you call the method. A start failure throws `InvalidOperationException` from the first `MoveNextAsync`. Standard output and error lines arrive interleaved in the order they were written. One `ProcessStreamedOutputType.ExitCode` item ends the sequence after the redirected streams drain (post-exit stdio draining stops after 2 seconds idle or 5 seconds total if a detached grandchild keeps pipes open, or immediately when the consumer exits early; heavy thread-pool starvation during drain can truncate trailing lines once that bound elapses). Leaving the loop early, throwing from its body, or cancelling the token kills the process tree and waits (bounded to 5 seconds) for it to exit. Lines buffer without a bound while the consumer is slow. In `RunAsTaskAsync`, cancellation kills the process tree and waits for termination before returning, while a token cancelled after the process has already exited does not turn a completed run into `OperationCanceledException`.
- **`string.ToSentence()`.** It splits an identifier-style name at underscores, hyphens, spaces, case changes, and letter-digit changes. Runs of two or more capitals stay as acronyms. The rest is lowercased with the first letter capitalized: `ValueWithoutAttributes` gives `Value without attributes`, `HTMLParser` gives `HTML parser`, and `snake_case` gives `Snake case`. `null` and empty input return unchanged. It is not localized, and it does not collide with Humanizer's `string.Humanize()` when both namespaces are imported.
- **`string.MaskEnd(visibleLength, mask = "***")`.** It keeps the first `visibleLength` characters and replaces the rest with `mask`: `"device-token-123".MaskEnd(8)` gives `device-t***`. A value no longer than the prefix becomes the mask alone. `null` stays `null`. The prefix never ends inside a surrogate pair. The prefix shows the real value's start, so use it only where those characters are not sensitive. `PrefixMaskRedactor` applies it to a log classification (see [logging.md](logging.md#headlessloggingredaction)).
- **`GetDisplayName()` and `GetLocale()`.** Without `[DisplayName]` or `[Display(Name)]`, `GetDisplayName()` returns `ToSentence()` of the member name. An undefined enum value returns its number unchanged (`999`, `-5`) and is not cached in static memory. `GetLocale()` matches BCP-47 locale tags case-insensitively (`OrdinalIgnoreCase`) and ignores entries whose `DisplayName` is blank so fallback and default resolution proceed.
- **Date and time helpers.** `DateOnly.AsTimezone(tz)` advances across a daylight-saving spring-forward midnight gap to the first valid local minute and picks the earlier occurrence on an ambiguous midnight. `DateTime.AsTimezone(tz)` throws `ArgumentException` for wall-clock times inside a spring-forward gap. `DateTime.ToUnixTimeSeconds()`, `ToUnixTimeMilliseconds()`, `ToUtcDateOnly()`, and `ToUtcTimeOnly()` treat `DateTimeKind.Unspecified` as UTC (matching `NormalizeToUtc()`). `Floor` and `Ceiling` on `DateTime` and `DateTimeOffset` require a positive interval (`ArgumentOutOfRangeException`).
- **`TimeUnit`.** Suffixes are `nanos`, `micros`, `ms`, `s`, `m` (minutes), `h`, and `d`. Overflow returns `false` from `TryParse` and throws from `Parse`; it never wraps.
- **`EgyptianNationalIdValidator`.** Accepts ASCII digits (`0-9`) only. The leading digit `2` means the 1900s and `3` the 2000s; any other digit fails. The year, month, and day must form a real date, so 30 February fails.
- **`XmlHelper`.** `IsValidXml` and `IsValidXmlAsync` (each with a `string` and a `Stream` overload) check well-formedness with DTD processing ignored and no XML resolver. Inline DTDs, entity expansion, and external entities are never processed. Malformed input returns `false` instead of throwing, so the check is safe on untrusted input. `XmlEncodeAsync` and `XmlEncodeAsIsAsync` accept custom `XmlWriterSettings` without requiring `Async = true` or `ConformanceLevel.Auto`, cloning the caller's settings when adjustments are needed; `XmlEncodeAsync` preserves valid UTF-16 surrogate pairs while stripping disallowed control characters.

---

## Headless.Primitives

The value model on its own: the result pattern, built-in domain primitives, value objects, and paging.

### Setup

```bash
dotnet add package Headless.Primitives
```

```csharp
using Headless.Primitives;

public async Task<Result<User>> GetUserAsync(Guid id, CancellationToken ct)
{
    var user = await _repo.FindAsync(id, ct);
    if (user is null)
        return Error.NotFound(UserErrorCodes.NotFound, "The user was not found.");

    return user;
}

var conflict = new ConflictError(UserErrorCodes.DuplicateEmail, "The email is taken.", ("email", email));

var duplicateEmail = conflict.Find(UserErrorCodes.DuplicateEmail)?.Params?.GetValueOrDefault("email");

var order = new OrderBy("CreatedAt");                    // ascending by default
var descending = new OrderBy("CreatedAt", Ascending: false);
```

#### Money and MoneyAmount

```csharp
using Headless.Primitives;

var price = new Money(100m, "USD");
var withTax = price * 1.15m;          // scalar scaling -> 115.00 USD (banker's rounding)
var total = price + new Money(20m, "USD"); // same-code addition; throws on code mismatch

var amount = new MoneyAmount(9.875m).GetRounded(); // 9.88 (MidpointRounding.ToEven)
```

**Verify:** no startup signal; the package registers nothing. Assert the behavior in a unit test: `price + new Money(1m, "EUR")` throws `InvalidOperationException`, and reading `default(Result<User>).IsSuccess` throws `InvalidOperationException`.

### API

- **Results:** `Result<T>` (`IsSuccess`, `TryGetValue`, `TryGetError`, `Match`, `Map`, and `Failure(error)`), `Result` (`Success`, `IsSuccess`, `TryGetError`, `Match`, `ThrowIfFailed`, and `Failure(error)`), `Error` with its factories, `Find`, `WithParam`, and `WithParams`, its kinds, which your own error types derive from, and `CommonErrorCodes`. `IResultFactory<TSelf>` lets generic code whose type parameter is constrained to it create a failed result with `TResult.Failure(error)`. A [mediator behavior](mediator.md#write-a-behavior) has no such constraint, so it throws the error. `IResultOutcome` (`IsSuccess`, `TryGetError`) is what both types implement, and every Minimal API result converted from one. Code that receives any value asks whether it is a failed one with `ResultOutcome.TryGetError(value, out var error)`, which allocates nothing; the pattern `value is IResultOutcome outcome` can box the struct on each call.
- **Exceptions:** `ErrorException` and one derived type per error kind ([Results and errors](#results-and-errors)), `VersionMismatchException` (a `ConflictException` for a stale optimistic-concurrency write: 412 `g:precondition_failed` when the endpoint accepted the request's `If-Match` tag, else 409), `IHasError` for an exception that carries an error over a base class of its own, and `IHasRetryAfter` for one that carries a wait. Each constructor takes the error, an optional log message, and an optional inner exception.
- **Generated primitives** (`IPrimitive<T>`): `UserId`, `AccountId`, `MoneyAmount`, and `Month` (1 to 12).
- **Value objects:** `Money`, `PhoneNumber` (country calling code and national number), `GeoCoordinate` and `FullGeoCoordinate` (range-checked latitude and longitude, Haversine distance), `Range<T>` (inclusive and exclusive containment, overlap), `PreferredLocale`, `LocalizedText` (immutable `culture -> value` map for translated entity fields), and `TimeUnit` (duration strings).
- **Paging and collections:** `IndexPageRequest` (a sealed request with required `Index` and `Size`, so JSON and model binding create it directly) and `IndexPage<T>` (offset), `ContinuationPageRequest` (a base class: derive your query from it) and `ContinuationPage<T>` (cursor), and `CollectionEnvelope<T>` (unpaged `{ "items": [...] }` wrapper with `CollectionEnvelope.Empty<T>()`, `From`, `FromArray`, `FromList`, `FromHashSet`, and `FromEnumerable` factories), each with `Select` and `Where` projection; `PageMetadata`, `OrderBy`, `IHasOrderByRequest`, and `IHasMultiOrderByRequest`.
- **Other:** `ExtraProperties` and `IHasExtraProperties`, `LocaleAttribute`, `BidiText` (Unicode LTR/RTL/auto isolate helpers for embedding dates, amounts, and codes in RTL prose), `ResourceCatalogAttribute` / `IResourceCatalog` / `GenerateErrorLocalizerAttribute`, `MessageDescriptor`, `AsyncEvent<T>`, `NameValue` and `NameValue<T>`, `StoredFile` and `StoredImage`, `TenantInformation`, and `RateLimitMetadataNames` (shared lease metadata keys for rate-limit `Limit` and `Window`).

### Configuration

None. You construct the types directly; there is no DI registration or options.

### Design and runtime behavior

- **Results.** The `Error` factories copy the error collections you pass. Reading a `default` `Result<T>` or `Result` throws `InvalidOperationException`; equality, `GetHashCode()`, and `ToString()` do not. On a `Result<T>`, a pattern tests the content, not the result: `result is User` asks whether it succeeded. `Result.Success` and reading either type with its `TryGet` methods allocate nothing.
- **`Error`.** It is immutable. The constructors and `with { Params = ... }` copy the values into a read-only bag with case-insensitive camelCase keys, and `WithParam` and `WithParams` return a new error of the same kind. So one instance is safe to share, and throwing it twice creates two exceptions. A catalog method without placeholders or `@<key>` wire-only params returns the same instance for each culture, so returning it as a failed `Result` allocates nothing.
- **`MessageDescriptor`.** Construct with an explicit machine-readable `Code` and localized `Description` (or generate via `Headless.Resources.Generator`).
- **`BidiText`.** Wrap LTR tokens (dates, negative amounts, hyphenated codes) with `BidiText.IsolateLtrIfRtl(value, uiCulture)` when interpolating into `text` catalog entries, entries with `"isolate": false`, or hand-built Arabic/RTL prose (avoid wrapping values passed to `errors` or `messages` catalog entries with default isolation on, which would nest isolates); it is a no-op for LTR cultures and empty strings. Use `BidiText.IsolateLtr(value)` to wrap unconditionally.
- **`LocalizedText`.** Immutable `IReadOnlyDictionary<string, string>` with value equality for one translated field (`LocalizedText.Create(("ar", "القاهرة"), ("en", "Cairo"))`, `FromSingle`, `With`, `Without`, `Merge`). Culture keys normalize to canonical BCP-47 tags case-insensitively (`"ar-eg"` becomes `"ar-EG"`; underscore-separated tags are rejected), and blank or whitespace-only values are omitted on write and treated as missing. JSON serialization uses a flat object (`{"ar":"القاهرة","en":"Cairo"}`) with deterministic alphabetical key order. Always pass an explicit culture to `Pick(culture, defaultCulture = null, fallbackToAny = true)` (or `text.Pick(currentLocale, ...)` from `Headless.Context.Abstractions`): there is no ambient zero-argument overload. Fallback walks `CultureInfo.Parent` from `culture` (for example `ar-EG` to `ar`), then `defaultCulture` and its parent chain, then the alphabetically first key when `fallbackToAny` is `true`, returning `null` when nothing matches. `ToSearchText()` joins all distinct values in deterministic key order for cross-language indexing. For EF Core mapping and queries see [orm.md](orm.md#headlessentityframeworkprimitives); for PostgreSQL generated search keys see [search.md](search.md); for FluentValidation rules see [utilities.md](utilities.md#headlessfluentvalidation).
- **`CollectionEnvelope<T>`.** Use it instead of a raw `T[]` or `List<T>` response when an unpaged endpoint must serialize as `{ "items": [...] }`. `Items` is never `null`: passing `null` to the constructor, an implicit conversion, or a factory returns an empty envelope. `CollectionEnvelope.From(collection)` wraps an `IReadOnlyCollection<T>` without copying; `CollectionEnvelope.FromEnumerable(items)` materializes once to an array.
- **`OrderBy(string Property, bool Ascending = true)`** sorts ascending by default.
- **`PhoneNumber`.** It stores the national number as canonical ASCII digits only (converting Unicode decimal digits and stripping formatting characters, and requiring at least one digit), so `"555-1234"` and Arabic-Indic digits equal `"5551234"`, and construction requires a positive country code. `ToString()` returns the raw `+{CountryCode} {Number}`, not a formatted number. Formatting, normalization, region lookup, and parsing from international format are extension members in `Headless.PhoneNumbers` (see [utilities.md](utilities.md#headlessphonenumbers)).
- **`GetProperty<T>(name)` on `IHasExtraProperties`.** It reads the value as `T` whatever CLR type the bag holds, because a bag loaded from JSON holds only what JSON can express. It converts strings (date, time, `Guid`, `TimeSpan`, and number text, including integer JSON numbers in exponent notation), `long`, `decimal`, `double`, and scalar `JsonElement` values from a bag that plain `System.Text.Json` deserialized, all with the invariant culture. A `double` or `float` read as `decimal` gives what its text spells, `0.1m` for `0.1`, before and after the bag is stored. A `DateTime` string keeps its kind, and an in-memory `DateTime` with `DateTimeKind.Unspecified` reads as UTC when converted to `DateTimeOffset`, matching a stored `DateTimeOffset` string without an offset. An enum reads from its `[JsonStringEnumMemberName]` (taking precedence over case-insensitive C# names), its member name in any casing, or its snake_case or kebab-case form, so the naming that stored it does not matter. A JSON `null` returns the default value. Use the non-generic `GetProperty(name)` only to get the stored object as it is.

---

## Headless.Urls

A fluent, mutable `Url` builder and parser, derived from Flurl's `Url` API, for projects that need URL building without the base library.

### Setup

```bash
dotnet add package Headless.Urls
```

```csharp
using Headless.Urls;

var url = Url.Parse("https://api.example.com")
    .AppendPathSegment("v1")
    .AppendPathSegments("users", "42")
    .SetQueryParam("include", "profile");

string result = url.ToString();
// https://api.example.com/v1/users/42?include=profile
```

**Verify:** no startup signal; the package registers nothing. Assert `url.ToString()` equals the expected URL in a unit test.

### API

- `Url` with `Scheme`, `Host`, `Path`, `Query`, and `Fragment` accessors.
- Parsing: `Url.Parse`, `Url.ParseQueryParams`, and `Url.ParsePathSegments`.
- Building: `AppendPathSegment`, `AppendPathSegments`, `SetQueryParam`, `AppendQueryParam`, and `RemoveQueryParam`, with `NullValueHandling` to control `null` values.
- `QueryParamCollection`: an ordered query-parameter store that keeps duplicates.

### Configuration

None. You construct `Url` directly; there is no DI registration or options.

### Design and runtime behavior

- `SetQueryParam` removes the parameter when the value is `null`, because its `nullValueHandling` defaults to `NullValueHandling.Remove`.
- `NullValueHandling` has fixed numeric values: `NameOnly = 0`, `Remove = 1`, `Ignore = 2`.
