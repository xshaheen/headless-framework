---
domain: Logging
packages: Logging, Logging.Redaction, Logging.Redaction.AspNetCore
---

# Logging

> Host logging on Microsoft.Extensions.Logging with Headless defaults and enrichment, and classification-based redaction of logs, enrichment, HTTP logging, OpenTelemetry spans, and propagated baggage.

## Orientation

Three packages:

- **`Headless.Logging`** gives a host its logging profile in one call. `builder.AddHeadlessLogging()` adds an environment-aware console, Microsoft's log enrichment with the process, application, and host facts on every entry, trace correlation, levels from `Logging:LogLevel` that reload at run time, and the Headless redaction. `HeadlessBootstrapLogger.Create()` logs the crash that happens before the host exists.
- **`Headless.Logging.Redaction`** holds the data-classification taxonomy (`[SecretData]`, `[PrivateData]`, `[IdentifierData]`) and `AddHeadlessRedaction`, which decides what any log entry may carry, whichever logger factory and provider the host uses. It also ships the two OpenTelemetry span processors, `AddHeadlessTextRedaction()` and `AddHeadlessLogPathRedaction()`, so a worker host redacts spans without ASP.NET Core.
- **`Headless.Logging.Redaction.AspNetCore`** applies the same rules to ASP.NET Core HTTP logging and the request span.

The default path for an API host:

```csharp
// Program.cs
using var bootstrap = HeadlessBootstrapLogger.Create(); // logs a crash before the host exists

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.AddHeadless(); // AddHeadlessLogging, request enrichment, redaction, OpenTelemetry
    await builder.Build().RunAsync();
}
catch (Exception exception)
{
    bootstrap.CreateLogger("Startup").LogCritical(exception, "The host terminated unexpectedly");
    throw;
}
```

`AddHeadless()` (`Headless.Api.ServiceDefaults`) calls `AddHeadlessLogging()`, adds the request fields to every entry written during a request, and calls `AddHeadlessRedaction()` and `AddHeadlessRequestLogRedaction()`. It also adds both span processors. A worker host calls `builder.AddHeadlessLogging()` itself. Call `AddHeadlessRedaction(setup => ...)` yourself only to add an HMAC key, text patterns, or name classifications.

## Agent Rules

- Give a worker host its profile with `builder.AddHeadlessLogging()`. On an API host `AddHeadless()` already calls it: do not call it again. Pass options through `HeadlessServiceDefaultsOptions.Logging` instead.
- Do not add `AddJsonConsole()` or `AddSimpleConsole()` yourself. `AddHeadlessLogging` configures the console the default host already registered. Pin the format with `HeadlessLoggingOptions.ConsoleFormat`, or `HeadlessServiceDefaultsOptions.Logging` under `AddHeadless()`.
- Set log levels in the `Logging:LogLevel` configuration section. They reload at run time. `Serilog:MinimumLevel` is not read.
- Add a field to every entry with your own `ILogEnricher` (`services.AddLogEnricher<T>()`), or `IStaticLogEnricher` (`services.AddStaticLogEnricher<T>()`) for a value fixed per process. Do not push it with `BeginScope` in middleware. Enricher values pass through `ClassifyProperty` names like any property.
- To find the consumer and job entries a request caused, query its trace id in `CausationTraceId` as well as in `TraceId`. A job runs in a trace of its own, and a consumer's own trace is not always the publisher's, so `TraceId` alone misses them. Do not add a consume or job middleware that opens a `BeginScope` with the trace id: `AddHeadlessLogging()` already adds the field.
- Wrap `Build()` and `RunAsync()` in a `try` with `HeadlessBootstrapLogger.Create()` in a `using`, so a configuration or DI failure is logged. Dispose it before the process exits: disposing flushes the console.
- To keep personal data and secrets out of logs, mark members with `[SecretData]`, `[PrivateData]`, or `[IdentifierData]`. For a value logged through a plain `{Email}` hole, set by an enricher, or written by a library, use `ClassifyProperty("Email", ...)`.
- To read an object's members in the log, capture it with `{@Value}` or log a `record`. Classified members show redacted. Without `@`, a class prints its `ToString()`, and a class that has a classified member prints only its type name, so a `ToString()` override cannot print a member.
- On a hot path, log an object with a classified member through a `[LoggerMessage]` method with a `[LogProperties]` parameter, not `LogInformation("{@Customer}", customer)`. `{@Value}` is walked by reflection on every call and costs about twice as much. `[LogProperties]` gives each member its own property (`customer.Email`, `customer.Tier`) and puts no object text in the message.
- A span tag is redacted only by name: classify the tag key (`ClassifyProperty("enduser.email", ...)`). On a tracer you build yourself, such as a worker's, add `.AddHeadlessLogPathRedaction().AddHeadlessTextRedaction()` (package `Headless.Logging.Redaction`, no ASP.NET Core reference) before the exporter.
- Register `AddHeadlessRedaction()` with your classified names before anything builds an `HttpClient` handler, and assign a custom propagator before `AddHeadlessRedaction()` (runtime) or before the tracer is built (OpenTelemetry). Otherwise classified baggage keys leave the process.
- To keep a Serilog sink, add it as a provider (`builder.Logging.AddSerilog(logger)` from `Serilog.Extensions.Logging`), never as the logger factory (`UseSerilog`, or `services.AddSerilog` from `Serilog.Extensions.Hosting`). As a provider it receives entries already redacted. As the factory it replaces the redacting one, and the host logs `LogRedactionFactoryReplaced` (Warning). Properties pushed with Serilog's `LogContext.PushProperty` bypass redaction either way.

---

## Headless.Logging

The Headless logging profile for API and worker hosts, on Microsoft.Extensions.Logging.

### Setup

```bash
dotnet add package Headless.Logging
```

```csharp
// Program.cs (worker host)
using var bootstrap = HeadlessBootstrapLogger.Create();

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.AddHeadlessLogging();
    builder.Services.AddHeadlessRedaction(setup => setup
        .ClassifyProperty("enduser.email", HeadlessDataClassifications.Private));

    builder.Logging.AddOpenTelemetry(logging => logging.AddOtlpExporter());
    builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing
        .AddSource("MyApp.*")
        .AddHeadlessLogPathRedaction() // before the exporter
        .AddHeadlessTextRedaction()    // classified and pattern-shaped span tags, and baggage
        .AddOtlpExporter());

    builder.Services.AddHostedService<Worker>();
    await builder.Build().RunAsync();
}
catch (Exception exception)
{
    bootstrap.CreateLogger("Startup").LogCritical(exception, "The host terminated unexpectedly");
    throw;
}
```

**Verify:** run the host outside Development. Each console line is one JSON object with a `Timestamp` ending in `Z` and a `State` that carries `service.name`, `deployment.environment`, `process.pid`, and `MachineName`. An entry written inside a span carries `TraceId` and `SpanId` in `Scopes`. A span tagged `enduser.email` exports the tag with an empty value.

### Configuration

`builder.AddHeadlessLogging(options?)` on any `IHostApplicationBuilder`. When `options` is omitted, `AddHeadlessLogging()` binds `HeadlessLoggingOptions` from `Headless:Logging` (`HeadlessLoggingOptions.SectionPath`) if present, while log levels continue to bind from the standard `Logging` section (`Logging:LogLevel`). `Headless.Logging` ships a generated `ConfigurationSchema.json` for `Headless:Logging`; see [Configuration schemas and IDE completion](utilities.md#configuration-schemas-and-ide-completion). `HeadlessLoggingOptions`:

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `ConsoleFormat` | `HeadlessConsoleFormat?` | `null` | `null` writes `Text` in Development and `Json` everywhere else. |
| `MaxHeaderLength` | `int` | `512` | The length request headers are cut to when an API host adds them to entries. Zero or negative throws `ArgumentOutOfRangeException`. |

`HeadlessConsoleFormat` is `Text` (Microsoft's simple console, one line per entry) or `Json` (Microsoft's JSON console). Both write UTC timestamps (`yyyy-MM-ddTHH:mm:ss.fffZ`) and scopes.

Levels come from configuration:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning",
      "Microsoft.Hosting.Lifetime": "Information"
    }
  }
}
```

`HeadlessBootstrapLogger.Create(options?)` returns an `ILoggerFactory` the caller owns. It writes the same console format, chosen from `ASPNETCORE_ENVIRONMENT`, then `DOTNET_ENVIRONMENT` (unset means Production), logs `Information` and above, and reads no configuration. An environment given only on the command line (`--environment`) does not reach it: pin `ConsoleFormat` in that case.

### Design and runtime behavior

Fields on every entry:

| Field | Source |
| --- | --- |
| `service.name` | `IHostEnvironment.ApplicationName`, unless the app sets Microsoft's `ApplicationMetadata.ApplicationName` |
| `deployment.environment` | `IHostEnvironment.EnvironmentName`, unless the app sets `ApplicationMetadata.EnvironmentName` |
| `service.version` | The entry assembly's informational version, unless the app sets `ApplicationMetadata.BuildVersion` |
| `process.pid`, `thread.id` | The current process and thread |
| `MachineName`, `ProcessName`, `CommitHash` | The host, and the entry assembly's commit |
| `TraceId`, `SpanId` | The current `Activity`, as a scope |

Every entry written while a tenant is ambient gets `TenantId` once, on every provider, also when its template already has a `{TenantId}` hole. A message consumer and a job attempt run under their tenant, so their entries carry it on a console-only host. `TenantTelemetryOptions` renames it or turns it off. The tenant adds no allocation to a `[LoggerMessage]`, `LoggerMessage.Define`, or message-template call site. An entry a log buffer holds (`AddGlobalBuffer`) is enriched when it is buffered and keeps one `TenantId` when the buffer flushes. See [multi-tenancy observability](multi-tenancy/observability.md#observability).

An API host under `AddHeadless()` also gets `UserId`, `AccountId`, `CorrelationId`, `ClientIp`, `UserAgent`, and `XClientVersion` on every entry written during a request. Like `TenantId`, each of these keys is added once: when the template already has a hole with the same name, such as `"Reset {UserId}"`, the entry keeps the template's value and gets no second key. The names do not change, so log queries and redaction rules that match them keep working. See [api.md](api.md#headlessapiservicedefaults).

Every entry written while a message consumer or a job runs gets `CausationTraceId`: the 32-hex trace id of the span that published the message or scheduled the job, read from the stored `traceparent` and carried on `CausalScope.CausationTraceId`. A worker loop of your own that opens `CausalScope.Begin(correlationId, causationId, causationTraceId)` gets the field the same way. To follow one request into the consumer and job lines it caused, query `TraceId = <id> OR CausationTraceId = <id>`. A message or job that stored no trace context gets no field. See [messaging observability](messaging/observability.md#log-correlation) and [jobs trace linking](jobs/operations.md#trace-linking).

Field names an earlier Serilog profile wrote, and where each value is now:

| Serilog property | Field |
| --- | --- |
| `Application` | `service.name` |
| `Version` | `service.version` |
| `EnvironmentName` | `deployment.environment` |
| `ProcessId` | `process.pid` |
| `ThreadId` | `thread.id` |
| `UtcTimestamp` | the console's `Timestamp` |
| `@tr`, `@sp` | `TraceId`, `SpanId` in `Scopes` |
| `MachineName`, `ProcessName`, `CommitHash`, and the request fields | unchanged |

Behavior:

- **Enrichment runs after redaction, and is redacted anyway.** Every enricher, Microsoft's, the Headless ones, and yours, is wrapped so its values pass through the `ClassifyProperty` names, whenever it was registered. A classified field keeps its name with the redactor's output.
- **Microsoft's `EnableEnrichment()` and `EnableRedaction()` stay safe to call later.** The redacting factory still wraps the factory they register.
- **No log files.** The console and OpenTelemetry are the outputs. Ship container output to a log store, or export logs through OTLP.
- **One console provider.** `AddHeadlessLogging` sets the format of the console the default host registered. `ClearProviders()` before it is not needed, and after it removes the console and OpenTelemetry providers too.

---

## Headless.Logging.Redaction

The data-classification taxonomy and the redaction applied to every `ILogger` entry, under any logger factory.

### Setup

```bash
dotnet add package Headless.Logging.Redaction
```

```csharp
// Program.cs: pseudonyms keyed from configuration (keep the key in a secret store)
builder.AddHeadless();

builder.Services.AddHeadlessRedaction(setup => setup
    .UseHmac(builder.Configuration.GetSection("Redaction:Hmac"))
    .MaskText(@"\b\d{14}\b", scope: scope => scope.MinimumLevel = LogLevel.Information));

public sealed record Customer(
    [property: PrivateData] string Email,
    [property: IdentifierData] string AccountNumber,
    [property: SecretData] string ApiKey,
    string Tier
);
```

**Verify:** the host starts without a `LogRedactionFactoryReplaced` warning, and logging a `Customer` with `{@Customer}` prints `Customer { Email = …, AccountNumber = …, ApiKey = , Tier = gold }` with `Email` and `AccountNumber` as pseudonyms (or empty without a key). In a test, resolve `LogTextMasker` and assert `Mask("id 29001011234567")` returns the masked text.

### Configuration

`services.AddHeadlessRedaction(setup?)` is the one service registration. It registers Microsoft's redaction (`IRedactorProvider`) with all three classifications erased, and wraps the registered `ILoggerFactory`, so providers receive every entry already redacted. Call it from the app and from libraries, in any order: each call adds only what its own `setup` asks for, and a factory is never wrapped twice. `AddHeadless()` and `AddHeadlessLogging()` call it.

`HeadlessRedactionSetupBuilder` (the `setup` argument):

| Member | Effect |
| --- | --- |
| `UseHmac(hmacSection)`, `UseHmac(configureHmac)` | `Private` and `Identifier` become HMAC pseudonyms keyed by Microsoft's `HmacRedactorOptions`: a Base64 `Key` of at least 44 characters, and a `KeyId`. `Secret` stays erased. |
| `MaskText(pattern, replacement = "***", scope?)` | Masks value shapes no classification reaches, such as a 14-digit national ID or a card number. The `string` overload compiles the pattern culture-invariant with a 200 ms match timeout. The `Regex` overload uses your options. `MaskText(ILogTextRedactor, scope?)` takes your own redactor. |
| `MaskText(scanners, replacement = "***", scope?)` | Masks with a group of `ILogTextScanner`s that all read the original text. Overlapping matches become one replacement. See [Overlapping patterns](#overlapping-patterns). |
| `scope` (`LogTextRedactionScope`) | Limits a pattern to `Categories` (prefixes, ordinal, ignoring case, as logging filters match them) and a `MinimumLevel` (default `Trace`). |
| `ConfigureRedaction(configure)` | Microsoft's `IRedactionBuilder`, applied after the defaults. Map your own classifications or replace a default. |
| `ClassifyProperty(name, classification)` | Redacts a value by its name, ignoring case, as if it carried `classification`: a structured log property in every entry and scope, an `Exception.Data` entry with a string key on a logged exception, an enrichment value, and a span tag (on a tracer with `AddHeadlessTextRedaction`), element by element for a collection, with the same pseudonym. The rendered message carries the redacted value. The name is also dropped from outgoing baggage. |

On a `TracerProviderBuilder`, for any host:

- `tracing.AddHeadlessLogPathRedaction()` applies every registered `ILogPathRedactor` to the `url.path`, `http.target`, and `url.full` tags of every span when it ends, server and client alike, so an outgoing `HttpClient` call to a credential URL is covered too. A matching value loses its query and fragment, because a credential URL can carry the same secret there. It also replaces every value in a `url.query` tag, for every path.
- `tracing.AddHeadlessTextRedaction()` redacts every span when it ends: each tag whose name is classified with `ClassifyProperty`, whatever its value's type, and the text of strings and `char[]` buffers (alone or inside a collection or dictionary), collections with a custom `ToString()`, and the status description through the app's text redactors. A numeric tag (alone or in a collection) keeps its type, and only the matching shape changes. It does nothing without a classified name or a text redactor. Building the tracer also filters classified keys out of OpenTelemetry's default propagator. `AddHeadless()` adds it after `AddHeadlessLogPathRedaction()`.
- Add both processors before any exporter. Processors run in the order they are added, and an exporter added first exports the raw value.

Other public types:

- `HeadlessDataClassifications`: the taxonomy (`TaxonomyName` = `"Headless"`). `Secret` is credentials and keys. `Private` is personal data about a person. `Identifier` is IDs operators correlate on that must not appear raw.
- `[SecretData]`, `[PrivateData]`, `[IdentifierData]`: `DataClassificationAttribute`s for properties, fields, parameters, and types.
- `PrefixMaskRedactor`: keeps the first characters (8 by default) and appends `***`, for device tokens and similar. Map it to a classification with `ConfigureRedaction`.
- `ILogTextRedactor`: a text redactor of your own. A library can register one directly as an `ILogTextRedactor` singleton, without the builder; it then scans every entry.
- `ILogTextScanner`, `RegexLogTextScanner`: find matches without replacing them, for a `MaskText(scanners)` group.
- `LogTextMasker`: applies every registered text redactor outside the logger factory. `Mask(string)`, `MaskValue(object?)`, and `Mask(Exception)` each return the argument unchanged when nothing matched. `Mask(string)` and `MaskValue` return `<type> (redaction failed: <exception type>)` for a value whose text or a redactor throws. `AddHeadlessRedaction` also registers it as `ILogTextMasker` (package `Headless.Hosting`), which a library resolves without referencing this package. `IsEnabled` is `true` when any text redactor is registered. Resolve it to mask a channel the framework does not write, such as an error tracker's before-send hook (Sentry's `SetBeforeSend`, an Application Insights telemetry processor). Every redactor applies through it, whatever its scope, because these channels have no category or level.
- `ILogPathRedactor`: declares request paths that carry a credential (`bool TryRedact(string path, out string? redacted)`). Register implementations as `ILogPathRedactor` singletons. `UseSignedUrlEndpoint` registers one for signed blob URLs. `ILogPathRedactor.TryRedactAny(redactors, path, out redacted)` and `ILogPathRedactor.RedactAny(redactors, path)` apply the first matching redactor, for paths your own code logs.
- `RedactedException`: see exception masking below.

#### Overlapping patterns

Separate `MaskText` calls run one after another, and each reads the previous result. When one value matches two patterns that overlap, the first replacement hides the second match and part of the value stays visible: `MaskText("ABCD").MaskText("CDEF")` turns `ABCDEF` into `***EF`, and the other order leaves `AB***`. Put patterns that can overlap in one group:

```csharp
builder.Services.AddHeadlessRedaction(setup => setup.MaskText([
    new RegexLogTextScanner(new Regex("ABCD", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))),
    new RegexLogTextScanner(new Regex("CDEF", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))),
]));
```

**Verify:** in a test, resolve `LogTextMasker` and assert `Mask("ABCDEF")` returns `***`, with the scanners in either order.

- **Choose:** use `MaskText(pattern)` for one pattern, or for patterns that cannot match the same characters. Use a group when they can, or when you are not sure.
- **Order:** the order of scanners inside a group does not matter. A group is one step among the other text redactors: `ILogTextRedactor` singletons from the container run first, then `MaskText` calls in registration order. Only scanners of the same group are merged, so an earlier redactor can still hide part of a group's match. Two groups do not merge with each other.
- **Ranges:** overlapping, nested, identical, and chained ranges become one replacement, and text between separate matches is kept. Ranges that touch without overlapping are replaced separately, so `ABC` and `DEF` turn `ABCDEF` into `******`. An empty range masks nothing. One pattern does not report matches that overlap each other: add a second scanner for the overlapping shape.
- **Replacement:** it is literal text. `$1` is a substitution in `MaskText(Regex, replacement)`, not here.
- **Failure:** the original text never passes. A pattern that exceeds its match timeout replaces the whole text with `replacement`. A scanner that throws, returns `null`, or returns a range outside the text replaces the whole text with `System.String (redaction failed: <exception type>)`. The entry is still logged. Only running out of memory propagates, and then nothing is logged.
- **Your own scanner:** implement `IReadOnlyList<Range> Scan(ReadOnlySpan<char> text)`. Return `[]` when nothing matches, because it allocates nothing. The group calls it from several threads at once, and can call it twice for one value.

### Design and runtime behavior

Classification:

- **Secrets are always erased.** HMAC applies only to private data and identifiers. Every `AddHeadlessRedaction` call maps `Secret` to erasing again.
- **Without a key, everything classified is erased.** An erased member keeps its name with an empty value. Add a key when operators need "same person" or "same ID" across events.
- **A library's bare call never undoes the app's key.** Only `UseHmac` maps `Private` and `Identifier`, so `AddHeadlessRedaction()` from a library, before or after the app's keyed call, leaves the pseudonyms in place.
- **Unmapped classifications fail closed.** A classification with no redactor, or a combination such as `[PrivateData][IdentifierData]` on one member, uses Microsoft's erasing fallback.
- **A pseudonym is still personal data** when it identifies a person. It is not anonymization. Rotating the key breaks correlation across the rotation.
- **A name-classified property is redacted like an attribute-classified one:** same redactor, same pseudonym, same element-by-element collections (capped at 100 elements with `...`, and non-materialized sequences print as their type name without enumerating). A value printed with a format that changes its text (`{Amount:N2}`) is redacted in the property but can keep its formatted text in the message: classify it, or add a `MaskText` pattern. Members of a logged object are not matched by name: mark them with an attribute.
- **Attribute names avoid ASP.NET Core Identity's `[PersonalData]`.** `Microsoft.Extensions.Compliance.Testing` declares its own `PrivateDataAttribute`, so a test file that imports it and `Headless.Logging` must qualify one.

Logged objects:

- **An object with a classified member is replaced before any provider sees it**, whether it is logged as `{@Value}`, `{Value}`, a scope value, the scope itself (`BeginScope(customer)`), an `ILogger.Log` state itself, an `Exception.Data` entry on a logged exception, or a `[LoggerMessage]` parameter declared as a base type, and when the classified member sits in a nested object, a collection, or a member declared as `object` or an interface. When an object with a classified member is passed directly as the `ILogger.Log` state, the projected text replaces the state and replaces the state's `ToString()` in the formatted message; text a custom formatter writes directly from a single member stays, as in any interpolated message. A classified property, public field, positional record parameter (`record Customer([PrivateData] string Email)`), interface, or interface property all count; a type with a classified member that cannot be shown (an indexer, a non-public property or field, or an explicit or default interface member) is always projected, printing its type name for `{Value}` and its public members for `{@Value}` without running its `ToString()`.
- **The walk is bounded and fails closed.** It reads at most 100 elements of a collection (the rest print as `...`) and 8 levels of nesting (a deeper object prints as its type name), visits each instance once (a back-reference prints as its type name), and reads each collection and runs each getter once per entry. One entry looks at no more than 4,096 values and prints no more than 32,768 characters per logged object: past either budget, a value prints as its type name and the text ends in `...`. A collection or graph cut this way reaches providers as text, not as the instance. A collection such as a `List<T>`, a `HashSet<T>`, or an array with no classified element reaches providers as the same instance. A collection or sequence type of your own is also checked by the members it adds: when one of them holds a classified value, a collection prints its elements, any other sequence prints its type name, and a record prints its members.
- **A sequence that is not a collection is never enumerated by redaction.** A LINQ query, an iterator, an `IQueryable`, or an EF Core `DbSet<T>` prints as its type name whenever its element type does not prove it safe, logged directly or reached inside another object. To log its elements, materialize it first (`ToList()`) and log the list. A sequence whose element type is safe (`IEnumerable<int>`, a query of sealed records with no classified member) reaches providers as the same instance, and the provider enumerates it as it would without redaction: Microsoft's message formatter runs a logged `IQueryable<int>` to render the text. Never log an `IQueryable` you do not want executed.
- **Some types are never read, because their getters have effects.** A `Task` or `ValueTask` (its `Result` blocks), a `Lazy<T>` (its `Value` runs the factory), a delegate, a `Stream`, a `CancellationTokenSource`, a `WaitHandle`, a `Thread`, an `IServiceProvider`, EF Core's `DbContext`, `DatabaseFacade`, `ChangeTracker`, `EntityEntry`, property and navigation entries, and model, ASP.NET Core's `HttpContext`, `HttpRequest`, `HttpResponse`, and `ConnectionInfo`, and a lazy-loading entity print as their type name. A lazy-loading entity is an EF Core or Castle proxy, an NHibernate proxy or collection, or an entity that holds EF Core's `ILazyLoader` or `lazyLoader` delegate. Reading such an entity's navigation would run its query. Log the values you need instead of the object.
- **An exception logged as a template value prints through its own `ToString()`.** A plain hole such as EF Core's `{error}` passes the exception through without walking its members. In a captured hole such as `{@Error}`, a provider such as Serilog receives rendered text. This also applies when the captured value contains an exception in an object or collection. Keep classified data out of exception text. To mask a known shape in that text, register `MaskText` or an `ILogTextRedactor`.
- **A record, or a value captured as `{@Value}`, prints its members:** `Customer { Email = , Tier = gold }`, and a captured class nested in it prints its members too. A captured type that overrides `ToString()` (a value object such as `Money`, or `IPAddress`) and has no classified member keeps its own text. A value logged as `{Value}` that is not a record prints its type name when it has a classified member, and its own `ToString()` otherwise.
- **A type classified as a whole** (`[PrivateData]` on the type, or a data-classification attribute on an interface it implements) prints as one redacted value.
- **An object with no classified member reaches providers as the same instance,** unless it was captured as `{@Value}` and printed by its members, which reach providers as text. Its shape is cached per type, so it costs one lookup after the first time. A throwing getter or collection enumerator prints a message naming the exception type and does not fail the log call; when a throwing getter prevents the walk from checking a member, that value is projected rather than passed through to providers as the same instance. If anything else throws while a logged object, a name-classified value, a scanned value, a message, or a request path is redacted (its `ToString()`, a formatter, a redactor, reading its type's metadata), the value, message, or path becomes `<type> (redaction failed: <exception type>)` and the entry is still logged. Running out of memory is the one failure that propagates.
- **`[LoggerMessage]` rejects a parameter whose declared type has a classified member** (`LOGGEN035`). Pass the classified members as their own classified parameters, or use `[LogProperties]`.

Logger factory:

- **A later logger factory replaces the wrapper.** After any factory registered after `AddHeadlessRedaction`, such as a third-party logging library's, or `AddGlobalBuffer` / `AddPerIncomingRequestBuffer` on a plain `AddLogging()` where Microsoft's extended logger factory was not registered yet, call `AddHeadlessRedaction()` again. Until then the host logs `LogRedactionFactoryReplaced` (Warning) at startup.
- **Raw classified values never reach a provider.** Without a log buffer registered, a level no provider listens to is dropped before redaction and costs nothing. With a log buffer registered (`AddGlobalBuffer`, `AddPerIncomingRequestBuffer`), an entry below every provider's level is redacted before the buffer takes it, so such a level is not free.
- **Only ASP.NET Core's hosting category is rewritten for the request.** Its request scope (`RequestPath`) and request lines (`Path`) get a declared credential path redacted. Each query value in the request lines (`QueryString`) becomes `Redacted`, keeping the parameter names: `?email=Redacted&page=Redacted`. A parameter with no `=`, such as a bare token, becomes `Redacted` whole. A logger with nothing to redact is returned unwrapped.

Text masking:

- **Text redaction is a net, not the control.** It runs on every string of every entry in its scope, and a pattern can match an unrelated value of the same shape. Classify first. Add a pattern only for shapes that reach logs as free text, such as an interpolated message, and scope it to the categories and levels where they appear.
- **A timed-out match replaces the whole text**, so a slow match never lets a value through. An `ILogTextRedactor` of your own that throws replaces the text or value with `<type> (redaction failed: <exception type>)` and stops asking later redactors, and the entry is still logged; only running out of memory propagates. Text masking runs after classification and path redaction.
- **What is scanned.** Each entry's rendered text, property values, scope values and rendered scope text, and exception messages and `Exception.Data` values. Integers are scanned, because a 14-digit ID held as a `long` renders as that ID. A `char[]` buffer is scanned as text (`byte[]` is not). A materialized collection with a `ToString()` of its own, such as a `JsonObject` or `StringValues`, is scanned as that text first; without a match, it falls through to its elements. Materialized collections are scanned element by element (nested up to 8 levels; deeper or self-referential collections become their type name), and dictionaries and key-value pair collections scan keys and values separately. A sequence that is not a collection is never enumerated by text scanning. Only its own `ToString()` is scanned, so a provider that enumerates such a sequence writes its elements unscanned; materialize it first. Booleans, GUIDs, enums, and date and time values are not scanned. A non-string scalar that matches is replaced by its masked text, so a template-rendering provider prints the masked form. Members of a logged object are not scanned: classify them. An entry with nothing to mask reaches providers unchanged.

Exception masking:

- **The logged exception is never changed.** On a logged exception and each of its inner and `AggregateException` exceptions, classification redacts any `Exception.Data` entry whose string key matches `ClassifyProperty` or whose value carries a classified member, and a text redactor in scope scans the `Message` and each `Data` value. A `Data` value is scanned the way a property value is, so an ID held as a `long` is found. With no match, providers receive the same object. With a match, they receive a copy of the same type with masked messages, masked inner exceptions, and, when a `Data` value changed, a new `Data` dictionary with the same keys and redacted or masked values. The copy keeps the original's stack frames, `TargetSite`, `HResult`, and `GetType()`, so error trackers group and symbolicate it as before. Its `StackTrace` text is masked too when a text pattern matched, so a value in a rethrown or deserialized exception's remote trace is caught; a type that overrides `StackTrace` takes the fallback. The original's `Data` is not changed.
- **`RedactedException` is the fallback.** When a matching exception cannot be masked in a copy of its own type (a subclass that builds `Message` from its own fields, or one that overrides `Data` and has a matching value, for example), providers receive a `RedactedException`. Its `ToString()` is the original's full text, masked. `Message` and `StackTrace` are the original's, masked. `OriginalTypeName` names the original type. `InnerException` and `InnerExceptions` hold the original's inner exceptions. `Data` holds the original's entries with masked values. `TargetSite` is `null`. A provider that reports `GetType()` reports `RedactedException`: read `OriginalTypeName`.
- **Not masked in logs:** text only in a stack trace when no message or `Data` value of the chain matched, and text only in a `ToString()` override. The stack trace is scanned only once something else matched, because rendering every logged exception's trace costs a full format each time. Keep classified data out of a `ToString()` override. Classification does not apply to exception text.
- **Exception text the framework stores or returns is masked with the same redactors** when `AddHeadlessRedaction()` registers `ILogTextMasker`; without it, the raw text is kept. That covers a problem-details body written for an exception (title, detail, and every string in an extension, so the developer exception page's JSON body too), Messaging's stored `ExceptionInfo`, a request-reply fault's `Detail`, Jobs' stored failure text and the node's host exception, and the failure messages the Jobs and Messaging dashboards return. A problem-details body your code writes without an exception is not changed. ASP.NET Core's HTML developer exception page is not masked: serve it only in development.
- **Span exception events.** An event another library or your code records on a span (`Activity.AddException`, an instrumentation's `RecordException`) cannot be rewritten afterwards. Record it with `masker.RecordException(activity, exception)` on `ILogTextMasker` instead of `activity.AddException(masker.Mask(exception))`. It masks the event's `exception.message`, and its `exception.stacktrace` from the exception's full `ToString()` text, so a value only in a stack frame or a `ToString()` override is masked too. On a span that is not recording (`Activity.IsAllDataRequested` is `false`), it records nothing and masks nothing. If you implement `ILogTextMasker` yourself, return from `Mask(Exception)` an exception whose `Message` is masked: `RecordException` records that message as `exception.message`. The framework records its own span exception events this way: the request span and every messaging span.
- **Every channel masks the same way.** Logs, the spans `AddHeadless` records, and span tags use the same redactors and the same exception copy, so a value is masked identically wherever it appears and nothing else in the record changes.

Baggage:

- **A classified name never leaves the process as baggage.** Every name classified with `ClassifyProperty`, by any host in the process, is dropped from the baggage the runtime propagator (`DistributedContextPropagator.Current`, which `HttpClient` uses) and OpenTelemetry's default propagator inject. Trace context and the other entries still travel. Incoming baggage is not changed.
- **The runtime propagator is filtered from the `AddHeadlessRedaction()` call on.** An `HttpClient` handler copies the propagator when it is built, so a handler built earlier keeps the unfiltered one.
- **OpenTelemetry's default propagator is filtered when a tracer with `AddHeadlessTextRedaction()` is built.** A propagator you assign afterwards (`Sdk.SetDefaultTextMapPropagator`) is not filtered, and the host logs `BaggageFilterReplaced` (Warning) on its next start. A propagator assigned before keeps its own fields, and is filtered.
- **A propagator that reads `Baggage.Current` instead of the context it is given is not filtered.**

### Channel coverage

| Channel | What redacts it |
| --- | --- |
| A logged object (`{@Value}`, `{Value}`, a scope value, a `[LoggerMessage]` object) with a classified member | `AddHeadlessRedaction()` under any logger factory |
| A classified `[LoggerMessage]` or `[LogProperties]` parameter | `AddHeadlessRedaction()` under any logger factory |
| ASP.NET Core's request scope and request lines | `AddHeadlessRedaction()`: query values always, a path through an `ILogPathRedactor` (the signed-URL endpoint registers one) |
| A plain `{Value}` hole, an interpolated message | `ClassifyProperty(name, classification)` for a known property name, the value's `ToString()`, and `MaskText` for known shapes |
| Enrichment values (Microsoft's, the Headless ones, yours) | `ClassifyProperty(name, classification)` |
| HTTP logging (`UseHttpLogging`) | `AddHeadlessHttpLoggingRedaction()` (credential headers erased, route parameters you classify), and `AddHeadlessRequestLogRedaction()` for a declared credential path |
| Span path tags (`url.path`, `http.target`, `url.full`) | `AddHeadlessRequestLogRedaction()` for the request span; `AddHeadlessLogPathRedaction()` on the tracer provider for every span, outgoing calls included (`AddHeadless()` adds it) |
| Span query tag (`url.query`) | the same two registrations: query values always, whatever the path |
| Any other span tag | `AddHeadlessTextRedaction()` on the tracer provider: a classified tag name, and `MaskText` patterns on strings and `char[]` buffers, alone or inside a collection or dictionary, as well as collections with a custom `ToString()` (`AddHeadless()` adds it). ASP.NET Core instrumentation writes the `User-Agent` as `user_agent.original`: classify that name to redact it |
| A span's status description | `AddHeadlessTextRedaction()` with a text redactor |
| Baggage on outgoing calls and messages | `ClassifyProperty(name, classification)`, through both propagators (see Baggage above) |
| Outgoing `HttpClient` logging | Microsoft's `AddExtendedHttpClientLogging` (package `Microsoft.Extensions.Http.Diagnostics`), with the same classifications. It replaces the default `HttpClient` logger rather than adding beside it. |
| Exported OTLP logs and spans | everything above, plus the [collector backstop](#collector-backstop) |
| Exception messages, inner-exception messages, and `Exception.Data` values logged through `ILogger` | `MaskText` and any `ILogTextRedactor` for messages and `Data` values, and `ClassifyProperty` and classified members for `Data` values, through a masked copy of the same type, or a `RedactedException` |
| Exception text in a response or a store: a problem-details body written for an exception, Messaging's `ExceptionInfo` and request-reply fault `Detail`, Jobs' stored failure text and host exception, dashboard failure messages | `AddHeadlessRedaction()` with a text redactor; each feature resolves `ILogTextMasker` when it is registered and keeps the raw text otherwise |
| The request span's exception event | `AddHeadless()` records it through `ILogTextMasker.RecordException` when `OpenTelemetry.RecordException` is on; events other code records are not rewritten |
| Messaging span exception events (publish, persist, consume, subscriber invoke) | `AddHeadlessRedaction()` with a text redactor; Messaging resolves `ILogTextMasker` when it is registered and records the raw exception otherwise |
| A Serilog sink attached as a provider | everything above, because it receives entries already redacted; properties from Serilog's `LogContext` are not |

### Collector backstop

Redact in the app first: a value that reaches the collector has already crossed the network, and console logs never reach it. For exported telemetry, add the OpenTelemetry Collector's `redaction` processor as a second line:

- List the attribute keys the backend may receive in `allowed_keys`, so anything else is dropped.
- Add `blocked_values` regexes for shapes that must never pass. They check the values of allowed attribute keys and map-shaped log bodies, not a plain-text body.
- Set `hash_function` so blocked values are hashed rather than erased, which keeps "same value" searchable. Use a keyed hash (`hmac-sha256` with `hmac_key`): guesses cannot be hashed to reverse it. The processor also accepts `md5`, `sha1`, `sha3`, and `hmac-sha512`.

```yaml
processors:
  redaction:
    allow_all_keys: false
    allowed_keys: [http.request.method, http.response.status_code, url.path, service.name]
    blocked_values: ["\\b\\d{14}\\b"]
    hash_function: hmac-sha256
    hmac_key: "${env:REDACTION_HMAC_KEY}"
    summary: info
```

---

## Headless.Logging.Redaction.AspNetCore

Applies redaction to ASP.NET Core HTTP logging and the request span.

### Setup

```bash
dotnet add package Headless.Logging.Redaction.AspNetCore
```

```csharp
builder.Services.AddHeadlessRedaction(setup => setup
    .UseHmac(builder.Configuration.GetSection("Redaction:Hmac"))
    .ClassifyProperty("enduser.email", HeadlessDataClassifications.Private));
builder.Services.AddHeadlessHttpLoggingRedaction(options =>
    options.RouteParameters["userId"] = HeadlessDataClassifications.Identifier);
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing
    .AddAspNetCoreInstrumentation()
    .AddHttpClientInstrumentation()
    .AddHeadlessLogPathRedaction() // before the exporter
    .AddHeadlessTextRedaction()
    .AddOtlpExporter());

var app = builder.Build();
app.UseHttpLogging();
```

With `AddHeadless()`, skip the tracing block: it already adds both processors ahead of its exporter.

**Verify:** request a route with a `userId` and an `Authorization` header. The HTTP logging record shows `Authorization` with an empty value and `userId` as a pseudonym. A request to a signed URL shows the redacted path in the request log's `Path` and in the exported span's `url.path`. A span tagged `enduser.email` exports the tag with an empty value.

### Configuration

- `services.AddHeadlessHttpLoggingRedaction(configure?)` adds Microsoft's classification-based HTTP logging redaction plus `AddHeadlessRequestLogRedaction()`. It registers HTTP logging itself; the pipeline still needs `app.UseHttpLogging()`. A second call adds only its `configure`, after the earlier ones. Microsoft marks its own API experimental (`EXTEXP0013`); this method raises no diagnostic for callers.
- `HttpLoggingRedactionOptions`: `RequestHeaders`, `ResponseHeaders`, and `RouteParameters` (name to `DataClassification`), `ExcludePathStartsWith`, and `IncludeUnmatchedRoutes`. `RequestHeaders` starts with `Authorization`, `Proxy-Authorization`, and `Cookie`, and `ResponseHeaders` with `Set-Cookie`, all `HeadlessDataClassifications.Secret` (logged by name, value erased).
- `services.AddHeadlessRequestLogRedaction()` applies every registered `ILogPathRedactor` wherever ASP.NET Core writes the request path: the request scope and request lines, the `Path` field of the HTTP logging record, and the request span's `url.path`, `http.target`, and `url.full` tags (dropping the query and fragment of a matching value). It also replaces every value in the request span's `url.query` tag, for every path. It is idempotent and safe to call from libraries. `AddHeadless()` and `UseSignedUrlEndpoint` call it.
- `tracing.AddHeadlessLogPathRedaction()` and `tracing.AddHeadlessTextRedaction()` cover every other span. They come from [`Headless.Logging.Redaction`](#headlessloggingredaction), which this package references.

### Design and runtime behavior

- **Add both span processors before any exporter.** Processors run in the order they are added, and an exporter added first exports the raw value.
- **The request span is redacted when the first middleware runs.** Exporters receive the redacted value. A sampler, or a processor's `OnStart`, runs earlier and still sees the raw path.
- **Query values leave the request span with the path.** ASP.NET Core sets `url.query` itself and hides only a few well-known names, so without either registration `?api_key=...` reaches the exporter. The redacted tag keeps each parameter's name: `api_key=Redacted&page=Redacted`. This holds even when the OpenTelemetry instrumentation's own query redaction is turned off.
- **Span events are not rewritten.** An event's tags are read-only once recorded. Record span exception events with `ILogTextMasker.RecordException(activity, exception)`, as `AddHeadless()` does for the request span.
- **HTTP logging writes no header you do not list.** A listed header is logged by name with its value through its classification's redactor. An unlisted header is left out entirely.
