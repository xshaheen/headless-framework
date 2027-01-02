---
domain: Utilities
packages: Docs, FluentValidation, Hosting, Http.Resilience, NetTopologySuite, PhoneNumbers, Primitives.Generator, Primitives.Generator.Abstractions, Redis, Resources.Generator, Sitemaps, Slugs
---

# Utilities

> Independent utility packages: validation rules, strongly-typed primitives, host verbs and deploy steps, outbound HTTP resilience, geometry, phone numbers, Redis Lua scripts, sitemaps, and slugs.

## Orientation

Install each package only when the task needs it. They do not depend on each other, except that `Headless.Primitives.Generator` needs `Headless.Primitives.Generator.Abstractions`.

| Task | Package | Entry point |
| --- | --- | --- |
| Validate request models with ready-made rules and stable error codes | `Headless.FluentValidation` | Rules on `IRuleBuilder` (`UniqueElements()`, `Latitude()`, `HttpsOrLoopbackHttpUrl()`, ...), `WithError`, `ToValidationFailure`, `ToValidationErrors` |
| Declare a strongly-typed ID or value type | `Headless.Primitives.Generator` + `Headless.Primitives.Generator.Abstractions` | A `partial` type that implements `IPrimitive<T>` |
| Generate localized error, message, and text catalogs from JSON | `Headless.Resources.Generator` | `*.res.json` files (`errors`, `messages`, `text`), `[GenerateErrorLocalizer]` |
| Run a host with deploy verbs, health checks, seeders, and warm-ups | `Headless.Hosting` | `RunHeadlessAsync(args)`, `AddSeeder<T>()`, `AddWarmup<T>()`, `AddHostCommand<T>()`, `AddHeadlessHealthCheck`, `IResourceProvisioner` |
| Give an outbound `HttpClient` a retry policy that matches its side effects | `Headless.Http.Resilience` | `AddEffectResilienceHandler(OutboundEffect)` |
| Work with geometry for SQL Server geography | `Headless.NetTopologySuite` | `SanitizeForSqlGeography()`, `AddHeadlessNetTopologySuite()` |
| Format, normalize, and validate phone numbers | `Headless.PhoneNumbers` | `GetInternationalFormat()`, `Normalize()`, `InternationalPhoneNumber()` |
| Run Lua scripts on Redis | `Headless.Redis` | `HeadlessRedisScriptsLoader.EvaluateAsync` |
| Write XML sitemaps | `Headless.Sitemaps` | `WriteToAsync`, `WriteAsync(onShard)` |
| Make URL slugs | `Headless.Slugs` | `Slug.Create(text, options)` |

CAPTCHA verification is its own domain: see [captcha.md](captcha.md).

## Agent Rules

- To declare a strongly-typed primitive, install both `Headless.Primitives.Generator` and `Headless.Primitives.Generator.Abstractions`, and declare a `partial` type directly in a namespace that implements `IPrimitive<T>` with a static `Validate` method. Do not hand-write equality, conversions, or converters.
- To declare a string ID, put `[IdPrefix("ord-")]` on it and create values with `OrderId.New(guid)`. Do not hand-write a `Prefix` constant or a `New` method: a hand-written pair does not refuse another type's ID.
- Convert a primitive only where typed code meets raw data (a request, a database row, a third-party call), and write the conversion out: `new OrderId(text)` or `OrderId.TryCreate(...)` in, `(string)orderId` out. When a call does not compile because it expects another primitive or a raw value, change the parameter or property to the right primitive instead of adding a cast.
- Define application errors, success messages, and localized text in paired `*.res.json` files with `Headless.Resources.Generator` instead of `.resx` files plus hand-written `*ErrorCodes`/`*ErrorDescriber` classes. A generated method returns an `Error` of the kind the entry is filed under, so the same call is returned, thrown, or, under `validation`, attached to a rule. Never pass a raw error-code string literal to an error constructor or an `Error` factory (`HRESX100`).
- Set the `Primitive*` MSBuild property to `true` for every converter kind you need besides JSON. Only `PrimitiveJsonConverters` defaults to `true`, so a primitive has no EF Core converter until you turn that one on.
- Use the `Headless.FluentValidation` rules (`UniqueElements()`, `Latitude()`, `PageSize()`, `Id()`, ...) instead of writing custom predicates for the same checks. Branch on the error code (`FluentValidatorErrors.Codes` for the Headless rules, `FluentValidatorErrorCodes` for FluentValidation's built-in rules), never on the localized message. In a 422 response, FluentValidation's built-in rules report Headless codes too (`NotEmpty()` reports `FluentValidatorErrorCodes.MustBeNotEmpty`, `g:must_be_not_empty`), through `HeadlessFluentValidationErrorCodeMapper`.
- Pass `WithError` a lambda that calls the catalog, `() => OrderErrors.QuantityTooSmall(1)`, not an error captured in the validator's constructor. A captured message answers every request in the language of the first one.
- To add a failure by hand, such as `context.AddFailure(...)` inside `Custom`, pass `OrderErrors.TooManyItems(max).ToValidationFailure(context.PropertyPath)`, not `new ValidationFailure(...)`. A hand-built failure has no params, so the 422 error loses them.
- Use `Headless.PhoneNumbers` for phone validation and formatting. `PhoneNumber.ToString()` returns the raw `+{CountryCode} {Number}`. Call `GetInternationalFormat()` for display.
- End `Program.cs` with `return await app.RunHeadlessAsync(args);` instead of `app.Run()`. It adds the `describe`, `check`, `resources`, `seed`, and `deploy` verbs that deployments and verification steps run.
- Run `dotnet <App>.dll deploy` (or `resources provision`, then `seed`) on every release. A starting host never creates tables, queues, or containers, and never runs seeders.
- Use `AddDeployStepsOnStartup()` only in `Development` and `Test` hosts. A host in any other environment, `Staging` included, fails to start when it calls it. See [Development-only rules](#development-only-rules).
- Do not allow a development-only rule to make a deployed host start. Replace the provider instead, and allow a rule only for a deliberate single-instance or demo deployment, in that environment's configuration.
- Set `EnvironmentName` to `Development` or `Test` on every test host you build with `Host.CreateApplicationBuilder` or `WebApplication.CreateBuilder`. A host with no environment runs as `Production`, and a name such as `Testing` is neither, so either one fails when it registers an in-memory or development provider.
- Set `DisableHealthChecks = true` on every Aspire client integration (`AddNpgsqlDataSource`, `AddRedisClient`, `AddNatsClient`, and the rest) whose dependency a Headless provider already checks, and add no `AspNetCore.HealthChecks.*` check for it either. Each one probes the same dependency again under another name, because only Headless checks collapse into one per dependency. See [Health checks](#health-checks).
- Put a misconfiguration that must stop the host in an `IHeadlessStartupValidator`, not in a hosted service. Keep it to in-memory checks.
- Put first-request preparation (cache loads, script loads) in an `IWarmup`, not in a startup validator or a hosted service's `StartAsync`. Make `WarmUpAsync` safe to repeat: a failed warm-up retries.
- Register options with `Configure<TOptions, TValidator>(...)` or `AddOptions<TOptions, TValidator>()` from `Headless.Hosting`. Both validate with FluentValidation when the host starts.
- To put the isolation prefix on a name your application writes to a shared store, such as its own Redis channel or a SignalR backplane prefix, call `services.AddHeadlessPrefix()`, resolve `IOptions<HeadlessPrefixOptions>`, and call `Apply(name, separator)`. Do not read `configuration["Headless:Prefix"]` and format `{prefix}:{name}` yourself: that misses a `ConfigureHeadlessPrefix` call, skips validation, and writes `:{name}` when the prefix is empty. Use `HeadlessPrefixOptions.ConfigurationKey` and `HeadlessPrefixOptions.MaxLength` instead of the key and the limit as literals. See [Prefix your own names](#prefix-your-own-names).
- Use `HeadlessRedisScriptsLoader` only for Lua scripts, not for general Redis calls. Reuse each script definition's single `Instance`.
- Use `GeoConstants.GoogleMapsSrid` (4326) as the SRID for geography data. Call `SanitizeForSqlGeography()` before you save a polygon to a SQL Server `geography` column.
- For a sitemap of more than 50,000 URLs or 50 MB, call `WriteAsync(onShard)` and write each shard inside the callback, not `WriteToAsync`, which throws `ArgumentException` for input past either limit. A shard is invalid after the callback returns.

---

## Headless.Docs

These guides as files on disk, for a coding agent to read offline. The copy matches the installed version, which the copy on GitHub may be ahead of.

### Setup

`Headless.Checks` depends on this package, so a project that references most Headless packages already has it. Install it directly when the property below is empty:

```bash
dotnet add package Headless.Docs
```

Restore, then ask the project where the guides are:

```bash
dotnet msbuild <project> -getProperty:HeadlessDocsPath
```

A project that lists several target frameworks prints nothing until you add `-p:TargetFramework=net11.0`. Start at `index.md` in that folder. For a build error or warning from Headless, search `diagnostics.md` for its ID. Tell your agent once, in your application's `AGENTS.md`:

```text
Headless guides: run `dotnet msbuild <project> -getProperty:HeadlessDocsPath` and start at `index.md` in that folder.
```

**Verify:** the command prints a folder that contains `index.md`.

### Design and runtime behavior

The package holds files and one MSBuild property. It has no assembly and no target, adds nothing to your output, and writes nothing into your project.

---

## Headless.FluentValidation

Extra FluentValidation rules with stable `g:` error codes, rules that report your catalog's errors, and English, formal Arabic, and Egyptian Arabic messages.

### Setup

```bash
dotnet add package Headless.FluentValidation
```

The rules and extension methods are in the `FluentValidation` namespace, so `using FluentValidation;` is enough.

```csharp
using FluentValidation;

public sealed class UserValidator : AbstractValidator<User>
{
    public UserValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Roles).MinimumElements(1).UniqueElements();
        RuleFor(x => x.ApiEndpoint).HttpsOrLoopbackHttpUrl(); // HTTPS externally; HTTP only on loopback; no userinfo
    }
}
```

**Verify:** no startup signal. In a unit test, validate a model with duplicate roles and assert that `result.Errors` contains an error whose `ErrorCode` is `FluentValidatorErrors.Codes.UniqueElements` (`g:unique_elements`, namespace `Headless.FluentValidation`).

### Validators

| Category | Rules |
| --- | --- |
| National ID | `EgyptianNationalId` (with checksum) |
| Collection | `MaximumElements`, `MinimumElements`, `UniqueElements` |
| Geo | `Latitude`, `Longitude` (string overloads parse decimal numbers with optional sign and dot only; no commas or whitespace) |
| Pagination | `PageIndex`, `PageSize`, `SearchQuery` |
| URL | `Url`, `HttpUrl`, `HttpsOnlyUrl`, `HttpsOrLoopbackHttpUrl`, `FileUrl`, `FtpUrl`, `MailtoUrl`, `CorsOrigin` |
| Network | `Ipv4` (canonical decimal dotted-quad only), `Ipv6` (bare address without brackets or port), `IpAddress` |
| String | `OnlyIntegers`, `OnlyDecimals`, `Slug`, `Username`, `ZipCode`, `HexColor`, `Base64`, `Trimmed`, `Culture` (known non-invariant runtime cultures via `CultureHelper.IsValidCultureCode`) |
| Localized text | `HasAnyTranslation`, `HasTranslation(culture)`, `HasRequiredCultures(cultures)`, `MinTranslationLength(min)`, `MaxTranslationLength(max)`, `AllowedCultures(cultures)`, `ValidCultures` (for `LocalizedText`; `null` passes each rule so pair with `NotNull()` when required) |
| Date and time | `InThePast`, `InTheFuture`, `NotInThePast`, `NotInTheFuture`, `MinimumAge`, for `DateTime`, `DateTimeOffset`, `DateOnly`, and their nullable forms. "Now" comes from an injectable `TimeProvider`. |
| Enum | `EnumName(typeof(TEnum))` |
| Safe text | `NoScripts` (rejects `<script>` elements and unclosed opening tags) |
| Storage identifier | `IsValidIdentifierFor(StorageProvider)` for a known dialect, `IsValidCrossProviderIdentifier` when the dialect is known only at run time |
| ID | `Id` (non-empty `Guid`, positive `int` or `long`) |

- The phone rules ship in [`Headless.PhoneNumbers`](#headlessphonenumbers). Their error codes (`g:invalid_phone_number`, `g:invalid_country_code`, `g:local_phone_number`, `g:invalid_mobile_number`) are in `FluentValidatorErrors`.
- The `IFormFile` rules (`FileNotEmpty`, `GreaterThanOrEqualTo`, `LessThanOrEqualTo`, `ContentTypes`, `HaveSignatures`) ship in `Headless.Api.FluentValidation`. Their codes and messages live here (`FluentValidatorErrors.File*` and `FluentValidatorErrors.Codes.File*`). A content-type check compares only the parsed media type case-insensitively (ignoring optional RFC 9110 parameters such as `charset=utf-8`), and a failure reports `g:file_unexpected_content_type` with the accepted types in `{ContentTypes}`. A signature failure reports `g:file_unexpected_signature`. A null file passes every file rule. The size and content-type rules implement `IFileSizeValidator` and `IFileContentTypeValidator`, which Headless.OpenApi reads to document the limits (see [api.md](api.md#headlessapifluentvalidation)).
- Property paths in the results are camelCase.

### Report your own errors

```csharp
// "validation": { "total_invalid": "Total must be positive." } in the order catalog.
RuleFor(x => x.Total).GreaterThan(0).WithError(() => OrderErrors.TotalInvalid());
```

- `WithError` accepts only a `ValidationError`, so an entry filed under another kind does not compile.
- `WithError` reads the code once, when the rule is built. It calls the factory again for every failure, so the message follows the culture of the request.
- `WithError` carries the error's params to the 422 response, beside the rule's own placeholder values, such as `PropertyName`. A param replaces a placeholder value of the same name. A `WithMessage` call after `WithError` replaces the message and drops the error's params.
- A `ValidationError` has no severity: every failure `ToValidationErrors()` returns is an error, whatever its FluentValidation `Severity`. Filter `result.Errors` first when a rule only warns.

An endpoint validator and an MVC action answer 422 without your help. When you run a validator yourself, turn its result into an error with `ToValidationErrors()`:

```csharp
var result = await validator.ValidateAsync(command, ct);

if (!result.IsValid)
{
    return Error.Validation(result.Errors.ToValidationErrors());
}
```

- Each error's params hold only scalar values: strings, characters, booleans, numbers, dates and times, GUIDs, enums, and `null`. `ToValidationErrors()` always drops `PropertyValue`, so a 422 response never echoes the value the caller submitted. It also drops a non-scalar value, such as a nested object or a collection, from a placeholder or an error's params. The message is formatted before the drop, so `{PropertyValue}` in a message still renders. To send a list in params, join it into a string first.
- The built-in rules publish their params in OpenAPI `x-headless-error-codes`, so a generated client can type them. Every rule sends `propertyPath`, `propertyName` (null for a rule on the whole object), and, inside a collection, `collectionIndex`. In addition:
  - Length rules send `minLength`, `maxLength`, and `totalLength`. `maxLength` is `-1` for `MinimumLength`, which has no upper limit.
  - Comparison and equality rules send `comparisonValue` and `comparisonProperty`, and range rules send `from` and `to`. `comparisonValue`, `from`, and `to` have the type of the validated property, so their schema has no type.
  - `PrecisionScale` sends `expectedPrecision`, `expectedScale`, `digits`, and `actualScale`, and `Matches` sends `regularExpression`.

#### Add a failure from a custom rule

When a rule adds its failure by hand, build the failure from the error with `ToValidationFailure`, so the error's params reach the 422 response:

```csharp
// "validation": { "too_many_items": "An order holds at most {@max} items.", "@too_many_items": { "params": { "@max": "int" } } } in the order catalog.
RuleFor(x => x.Items)
    .Custom(
        (items, context) =>
        {
            if (items.Count > MaxItems)
            {
                context.AddFailure(
                    OrderErrors.TooManyItems(MaxItems).ToValidationFailure(context.PropertyPath, items.Count)
                );
            }
        }
    );
```

- `ToValidationFailure` copies the error's code, message, and params onto the failure. The params go in `FormattedMessagePlaceholderValues`, which `ToValidationErrors()` and the framework's 422 responses read, so the error for `items` carries `"params": { "max": 5 }` when `MaxItems` is 5.
- An error without params produces a failure without params, and the 422 error has no `params` member.
- The error's message becomes the failure's message as it is, because FluentValidation formats no message for a failure added by hand. Format a templated message first, such as a `FluentValidatorErrors` message with `{PropertyValue}`, or attach that error to a rule with `WithError` instead.
- The optional `attemptedValue` argument sets `ValidationFailure.AttemptedValue`. It does not appear in the 422 response.

**Verify:** in a unit test, validate a model that breaks the rule, call `result.Errors.ToValidationErrors()`, and assert that the error's `Params` contains `max` with the expected value.

### Regional Arabic

Every package that ships Arabic messages ships them twice: formal Arabic under `ar` and Egyptian Arabic under `ar-EG`. .NET resource fallback runs from the region to `ar`, then to English. So an `ar-EG` request reads Egyptian Arabic, and `ar` or any other `ar-*` region (`ar-SA`, `ar-AE`) reads formal Arabic.

| Culture | Register | Example (`g:rate_limited`) |
| --- | --- | --- |
| `ar` | Formal Arabic, in the plain register regional products use | `عدد الطلبات كبير جداً. حاول مرة أخرى بعد قليل.` |
| `ar-EG` | Professional Egyptian Arabic | `عدد الطلبات كتير. جرّب تاني بعد شوية.` |

Formal Arabic uses vocabulary every region reads (رقم الهاتف، رقم الهوية الوطنية، البريد الإلكتروني، كلمة المرور). Egypt-only services, such as the Paymob wallet messages, keep Egyptian terms (الرقم القومي) under `ar` too.

FluentValidation's built-in messages (`NotEmpty`, `EmailAddress`, `Length`, and the rest) come from its `LanguageManager`. `AddHeadless()` from `Headless.Api.ServiceDefaults` replaces the library's `ar` wording with the Headless formal Arabic and adds `ar-EG` wording. An application without `Headless.Api.ServiceDefaults` calls the two methods once at startup:

```csharp
using FluentValidation;
using FluentValidation.Resources;

if (ValidatorOptions.Global.LanguageManager is LanguageManager languageManager)
{
    languageManager.AddHeadlessArabicTranslations();
    languageManager.AddHeadlessEgyptianArabicTranslations();
}
```

- The Arabic built-in messages leave out `{PropertyName}`, because it resolves to the property's English name. Show the message next to its field. English keeps the library's text, property name included.
- In Arabic messages, both the built-in ones and the Headless validators', every value filled in at validation time is wrapped in the invisible isolate marks `U+2068`/`U+2069`, so numbers, dates, and Latin values keep their order. In a test that asserts Arabic text, include the marks around the value; in your own Arabic `WithMessage` or `AddTranslation` text, write them around each token (`\u2068{PropertyValue}\u2069`).
- Each call overwrites the text for its culture and key. Add your own `ar` or `ar-EG` translations after `AddHeadless()` or after the calls above. A translation added before is replaced.
- An application that assigns its own `ILanguageManager` that does not derive from `LanguageManager` gets no Headless built-in translations.
- List `ar-EG` in the request localization's `SupportedUICultures`. With only `ar` listed, an `ar-EG` request resolves to `ar` and reads formal Arabic.
- Framework error and validation messages compile directly into each assembly via `Headless.Resources.Generator`, so no satellite assemblies or `SatelliteResourceLanguages` entries are required for `ar` or `ar-EG`.

---

## Headless.Primitives.Generator

A Roslyn source generator that turns a `partial` type implementing `IPrimitive<T>` into a validated value type with equality, explicit conversions, a JSON converter, and opt-in converters for other stores and formats.

### Setup

```bash
dotnet add package Headless.Primitives.Generator
dotnet add package Headless.Primitives.Generator.Abstractions
```

The JSON converter is on by default. Turn on each other converter kind you need in the project that declares the primitives:

```xml
<PropertyGroup>
  <PrimitiveTypeConverters>true</PrimitiveTypeConverters>
  <PrimitiveEntityFrameworkValueConverters>true</PrimitiveEntityFrameworkValueConverters>
</PropertyGroup>
```

```csharp
using System.Text.Json;
using Headless.Primitives.Generator;

[PrimitiveLength(1, 50)]
public sealed partial class Email : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value)
    {
        if (!value.Contains('@'))
            return PrimitiveValidationResult.Error("Invalid email format");

        return PrimitiveValidationResult.Ok;
    }
}

var email = new Email("user@example.com"); // throws InvalidPrimitiveValueException when Validate fails
string value = (string)email; // conversions are explicit in both directions
var json = JsonSerializer.Serialize(email); // "user@example.com"
```

For a string ID, declare the prefix and let the generator write the rest:

```csharp
using Headless.Primitives.Generator;

[IdPrefix("ord-")]
public sealed partial class OrderId : IPrimitive<string>;

var id = OrderId.New(Guid.CreateVersion7()); // "ord-" and 32 hexadecimal digits
OrderId.TryCreate("inv-42", out var none, out var error); // false: Must start with 'ord-' followed by a value.
```

To map every primitive of the assembly in EF Core, call the generated helper from `ConfigureConventions`. It lives in `<AssemblyName>.Converters.Extensions`:

```csharp no-compile
using MyApp.Converters.Extensions; // the declaring assembly's name

protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
{
    configurationBuilder.AddPrimitivePropertyConversions();
}
```

To map one property, use the generated converter instead: `modelBuilder.Entity<User>().Property(u => u.Email).HasConversion<EmailValueConverter>();`.

**Verify:** the build reports no `HF1xxx` diagnostic. In a unit test, assert that `new Email("bad")` throws `InvalidPrimitiveValueException`, and that `JsonSerializer.Serialize(email)` returns the underlying value as a JSON string, not `{}`. For an ID with a prefix, assert that `OrderId.TryCreate("inv-42", out _)` returns `false`.

### Configuration

Set these MSBuild properties in the project that declares the primitives.

| Property | Default | Generates |
| --- | --- | --- |
| `PrimitiveJsonConverters` | `true` | A System.Text.Json converter that reads and writes the underlying value. With `false`, a primitive serializes as an object of its public properties, such as `{}`. |
| `PrimitiveTypeConverters` | `false` | A `TypeConverter`, for model binding from route and query values |
| `PrimitiveEntityFrameworkValueConverters` | `false` | `{Name}ValueConverter` and the assembly's `AddPrimitivePropertyConversions()` helper |
| `PrimitiveDapperConverters` | `false` | A Dapper type handler per primitive and the assembly's `AddPrimitivesDapperTypeHandlers()` helper |
| `PrimitiveXmlConverters` | `false` | XML serialization support |
| `PrimitiveMessagePackFormatters` | `false` | `{Name}MessagePackFormatter` and a `[MessagePackFormatter]` attribute on the primitive. The project must reference `MessagePack`. |

### Design and runtime behavior

- The generator handles only a non-generic type (`class`, `struct`, `record`, or `record struct`) declared directly in a namespace (the global namespace included). A nested or generic primitive gets nothing generated (`HF1004`, `HF1005`).
- Converters go in `<Namespace>.Converters` beside the primitive, or `Converters` for a primitive in the global namespace, with the same accessibility (`public` or `internal`) as the primitive. The EF Core and Dapper registration helpers go in `<AssemblyName>.Converters.Extensions`, with the assembly name turned into a valid namespace (`My-App` gives `My_App.Converters.Extensions`). Two primitives may share a simple name in different namespaces.
- Generated members include the validating constructor, `TryCreate(...)` (which does not throw), `IEquatable<T>`, `IComparable<T>`, and explicit conversions to and from the underlying type. String primitives compare with `StringComparison.Ordinal` in `Equals`, `GetHashCode`, and `CompareTo`; `TryParse` accepts an empty string when `Validate` allows it, and `Parse(string, IFormatProvider?)` throws `ArgumentNullException` on `null`.
- A numeric, `Guid`, date, or time primitive implements `ISpanFormattable`, so an interpolated string formats it in place, with the format and culture you give. A numeric primitive that declares its own `ToString(value)` does not, so an interpolated string writes the text it declares.
- No conversion is implicit. A raw value where a primitive is expected, a primitive where a raw value is expected, and `==` between two different primitives, or between a primitive and a raw value, do not compile. Two values of the same primitive compare with `==`. In an EF Core query, compare with a primitive: `x.CustomerId == new CustomerId(text)`.
- `[IdPrefix]` generates `const string Prefix` and `static New(Guid)`, which returns the prefix followed by the GUID in `N` format. The constructor, `TryCreate`, `Parse`, and every converter refuse a value that does not start with the prefix (ordinal, case-sensitive) or that has nothing after it. What follows the prefix can be any text, so add a `Validate` method to restrict it. A declared `Validate` runs after the prefix check and never checks the prefix itself, so test a raw value with `TryCreate`, not `Validate`. Declare it as a public static method: an explicit interface implementation does not compile (`CS0103`). Without one, the generated `Validate` checks the prefix.
- Adding or changing a prefix rejects stored values that lack it: an EF Core query that reads such a row throws `InvalidPrimitiveValueException`.
- A primitive may wrap another primitive (`Price : IPrimitive<Amount>` where `Amount : IPrimitive<decimal>`), to any depth. It stores and serializes the innermost value: JSON, TypeConverter, XML, EF Core (`ValueConverter<Price, decimal>`), Dapper, and MessagePack read and write a `decimal`, and `GetUnderlyingPrimitiveType()` returns `typeof(decimal)`. `Validate`, `TryCreate`, `Parse`, and `GetUnderlyingPrimitiveValue()` take or return the wrapped `Amount`. Every value is validated as `Amount`, then as `Price`, so a value either one rejects fails the read. Explicit conversions go both ways to the innermost type, and from `Amount` to `Price`.
- `[SerializationFormat]` applies to `Parse`, `TryParse`, JSON values and dictionary keys, the `TypeConverter`, and XML. `ToString()`, EF Core, Dapper, and MessagePack ignore it. `Parse` and `TryParse` use the culture you pass, while JSON and XML always use the invariant culture. JSON text in another format throws `JsonException`, as it does for a primitive without a format. A `DateTime` keeps the kind its text states, so include `K` in the format to read a UTC value back as UTC. Declare the attribute on a primitive that wraps a formatted one too: without it, `Parse` and `TryParse` use the wrapped format while JSON, the `TypeConverter`, and XML use the default one.
- A type may be named after a C# keyword (`@event`). Its converters are named without the escape, such as `eventJsonConverter`.
- Reading the value of a `default` struct primitive throws `InvalidPrimitiveValueException` ("The domain value has not been initialized").
- Declaring your own parameterless or value constructor conflicts with the generated one and fails with `CS0111`.
- A primitive implements `IConvertible` only when its underlying type does, so `Guid`, `DateTimeOffset`, and `TimeSpan` primitives do not.
- The Dapper handler binds the underlying value. Its `Parse` accepts a wider integer or floating-point type that a provider returns (for example `short` for a `byte` primitive on PostgreSQL, or `TimeSpan` for a `TimeOnly` primitive on SQL Server) when the value fits, parses round-trip `"o"` `DateTime` and `DateTimeOffset` strings with `DateTimeStyles.RoundtripKind`, and throws `InvalidCastException` otherwise.
- When `PrimitiveXmlConverters` is enabled, `IXmlSerializable.ReadXml` is implemented explicitly and throws `InvalidOperationException` if called on an already-initialized instance. Without `[SerializationFormat]`, `DateTime` and `TimeOnly` serialize in round-trip `"O"` format (preserving sub-second precision and `DateTimeKind`), and `TimeSpan` uses ISO 8601 duration (`XmlConvert`).
- The MessagePack formatter writes the underlying value and reads it back through the validating constructor, so an invalid payload fails the read. A `class` primitive writes and reads nil as `null`. MessagePack's standard and contractless resolvers honor `[MessagePackFormatter]`, so `MessagePackBinarySerializer` picks the formatter up with no resolver to compose. With the property off, a primitive serializes as an empty map and reads back uninitialized.
- No OpenAPI mapping is generated. `Headless.OpenApi` documents every `IPrimitive<T>` as its underlying JSON type (the innermost type for a primitive that wraps another), with a string primitive's `[PrimitiveLength]` bounds as `minLength` and `maxLength`.
- The generator adds no runtime dependency.
- Upgrade this package together with `Headless.Primitives.Generator.Abstractions`, and keep both on one version. The generator skips an attribute it does not know without a diagnostic. A release that does not match builds without errors and can drop the `[PrimitiveLength]` check. **Verify:** `TryCreate` returns `false` for a value longer than the declared maximum.

### Diagnostics

The primitives generator reports `HF1000`–`HF1016`, on the primitive's type name or on the offending attribute. `#pragma warning disable` and `.editorconfig` severity settings apply to them. [Headless diagnostics](diagnostics.md#hf1000) explains each one.

---

## Headless.Primitives.Generator.Abstractions

The contracts and attributes the primitives generator reads: `IPrimitive<T>`, `PrimitiveValidationResult`, `InvalidPrimitiveValueException`, and the configuration attributes.

### Setup

Install it with `Headless.Primitives.Generator` (see [its setup](#headlessprimitivesgenerator)). The types are in the `Headless.Primitives.Generator` namespace.

| Attribute | Effect |
| --- | --- |
| `IdPrefixAttribute` | The prefix every value of a string ID starts with. Generates `Prefix`, `New(Guid)`, and the check that refuses another type's ID. |
| `PrimitiveLengthAttribute` | Minimum and maximum length of a string primitive. A value out of range throws `InvalidPrimitiveValueException`. |
| `SupportedOperationsAttribute` | Turns on arithmetic operators for a numeric primitive (`Addition`, `Subtraction`, ...) |
| `SerializationFormatAttribute` | The format string a date or time primitive serializes with |
| `UnderlyingPrimitiveTypeAttribute` | Names the underlying type explicitly |

```csharp
using Headless.Primitives.Generator;

[SupportedOperations(Addition = true, Subtraction = true)]
public readonly partial struct Quantity : IPrimitive<int>
{
    public static PrimitiveValidationResult Validate(int value)
    {
        return value >= 0
            ? PrimitiveValidationResult.Ok
            : PrimitiveValidationResult.Error("Quantity cannot be negative");
    }
}
```

**Verify:** the build reports no `HF1xxx` diagnostic, and a unit test asserts that `new Quantity(2) + new Quantity(3)` equals `new Quantity(5)` and that `new Quantity(-1)` throws `InvalidPrimitiveValueException`.

The package also ships `DateOnly` and XML helper extensions. It has no configuration and no runtime registration.

---

## Headless.Resources.Generator

JSON-first Roslyn incremental source generator and analyzer for strongly-typed localized `*Errors`, `*Messages`, and `*Text` catalogs. Compiles locale switches directly into C# with zero `ResourceManager`, zero satellite assemblies, zero `string.Format`, zero boxing, and zero-reflection wire-contract registration.

### Setup

```bash
dotnet add package Headless.Resources.Generator
```

Add one pair of `.res.json` files per slice (for example `Orders/Resources/Orders.en.res.json` and `Orders/Resources/Orders.ar.res.json`, plus optional sparse regional overrides such as `Orders.ar-EG.res.json`). The package's `buildTransitive` targets auto-include `**/*.res.json` as `AdditionalFiles` without touching `AdditionalFileItemNames`.

```json
// Orders/Resources/Orders.en.res.json
{
  "name": "Order",
  "prefix": "order",
  "errors": {
    "conflict": {
      "already_cancelled": "Order is already cancelled."
    },
    "payment": {
      "rate_limited": {
        "retry_limit_exceeded": "Too many attempts ({@maxAttempts}). Try again in {wait}.",
        "@retry_limit_exceeded": {
          "params": { "@maxAttempts": "int" }
        }
      }
    }
  },
  "messages": {
    "cancelled": "Order cancelled."
  },
  "text": {
    "receipt_sms": "Order {orderNumber} confirmed for {amount:N2}.",
    "items_count": {
      "$plural": "count",
      "zero": "No items.",
      "one": "1 item.",
      "other": "{count} items."
    }
  }
}
```

```json
// Orders/Resources/Orders.ar.res.json
{
  "errors": {
    "already_cancelled": "الطلب ملغى بالفعل.",
    "payment": {
      "retry_limit_exceeded": "تجاوزت الحد المسموح ({@maxAttempts}). حاول مرة أخرى بعد {wait}."
    }
  },
  "messages": {
    "cancelled": "تم إلغاء الطلب."
  },
  "text": {
    "receipt_sms": "تم تأكيد الطلب {orderNumber} بمبلغ {amount:N2}.",
    "items_count": {
      "$plural": "count",
      "zero": "لا عناصر.",
      "one": "عنصر واحد.",
      "two": "عنصران.",
      "few": "{count} عناصر.",
      "many": "{count} عنصراً.",
      "other": "{count} عنصر."
    }
  }
}
```

**Verify:** the build reports no `HRESX*` diagnostic, `OrderErrors.AlreadyCancelled()` returns a cached immutable `ConflictError` with code `OrderErrors.Codes.AlreadyCancelled` (`order:already_cancelled`), and `HeadlessWireContract.ReadErrorCodes([typeof(OrderErrors).Assembly])` returns every generated error code without exported-type reflection.

### Authoring and behavior

- **Sections:** `errors` emits `<Name>Errors` (methods returning the error type of the entry's kind + `Codes` constants), `messages` emits `<Name>Messages` (methods returning `MessageDescriptor` + `Codes` constants), and `text` emits `<Name>Text` (methods returning `string`). A `text`-only project needs no reference to `Headless.Primitives`.
- **Error kinds:** Put every `errors` entry in the neutral file directly under its kind: `errors.<kind>.<name>`, or `errors.<group>.<kind>.<name>` with groups. The kinds are `invalid_request`, `validation`, `unauthenticated`, `forbidden`, `not_found`, `conflict`, `precondition_failed`, `rate_limited`, and `unavailable`. The kind is not part of the wire code or the generated member, so `errors.payment.rate_limited.retry_limit_exceeded` has the code `order:payment:retry_limit_exceeded` and changing an entry's kind keeps its code. A translation file has no kind level: it uses `errors.payment.retry_limit_exceeded`. A kind name cannot name a group in `errors`, but an entry may use one. The kind is recorded on `ResourceCatalogEntry.ErrorKind`, and it gives the code its HTTP status in the OpenAPI document when an endpoint declares it with [`ProducesErrorCodes`](openapi.md#client-semantics-extensions).
- **What a method returns:** the kind picks the return type: `OrderErrors.NotFound()` returns a `NotFoundError` and `OrderErrors.AlreadyCancelled()` a `ConflictError`. Return it from a method with a `Result`, `throw` it anywhere else, or pass a `ValidationError` to `WithError`. See [Return, throw, or validate](extensions.md#return-throw-or-validate) for the status of each kind.
- **Rate limits need their wait.** An entry under `rate_limited` generates a method with a required `TimeSpan retryAfter` after its placeholders, which becomes the `Retry-After` header: `OrderErrors.Payment.RetryLimitExceeded(maxAttempts, wait, retryAfter)`. The message does not show it: add a placeholder of your own, such as `{wait}`, for the text.
- **Not-found text names no key.** Write `"not_found": "The order was not found."`, never `"Order {@id} was not found."`: the client reads the message and the params.
- **Calls without arguments allocate nothing.** A method without placeholders or `@<key>` wire-only params returns one cached instance per culture, so do not keep it in a field of your own, which would also freeze its language.
- **Placeholders:** Use named placeholders (`{wait}`, `{amount:N2}`, `{value,10}`). Positional placeholders (`{0}`), underscore-only names (`{_}`), distinct placeholders normalizing to the same camelCase parameter (`{Name}` and `{name}`), and fractional or scaling format specifiers on a `$plural` count (`{count:N1}`, `{count:0.0}`, `{count:P}`) are rejected (`HRESX006`). Use integer formats such as `{count:N0}` or `{count:D}` on plural counts. In `errors`, prefix `{@name}` to both format the value into the message and capture `("name", value)` in `Error.Params`. Escape literal braces as `{{` and `}}`.
- **Entry metadata (`@<key>`) — typed error params, descriptions, and bidi isolation:** Add a sibling `"@<key>"` metadata object beside an entry in the neutral catalog (`errors` inside the error kind object, or directly beside an entry in `messages` and `text`; translation files omit `@<key>` blocks):
  - **`params` (`errors` only):** Every value captured into `Error.Params` — both `{@name}` placeholders and wire-only values — must declare its type in `"params": { "@name": "<type>" }` (`"$plural": "@count"` is always `long` and needs no entry). The generated method takes each one as an argument. A literal key added with `WithParam` or `WithParams` that the entry does not declare gets the build warning [`HF3008`](diagnostics.md#hf3008). Plain `{name}` placeholders stay generic and undeclared in every section. Allowed types are `string`, `bool`, `int`, `long`, `decimal`, `double`, `Guid`, `DateOnly`, `DateTimeOffset`, `TimeSpan`, and `any` (explicit generic escape hatch). Wire-only non-`any` types may end with `?` to emit an optional `= null` parameter placed after `retryAfter` and before `CultureInfo?` (an omitted nullable argument is still recorded in `Error.Params` with a `null` value); template placeholders cannot be nullable. Every key in `params` starts with `@`, normalizes to camelCase, and cannot duplicate or collide case-insensitively with another `params` entry, a non-captured placeholder, or a `$plural` parameter (`HRESX019`). A wire-only entry with no template placeholders omits `formatCulture`, and `[GenerateErrorLocalizer]` formats through an internal `__Format` helper so concrete types and wire-only params require no casts or wire-only values in `error.Params`. Declared parameter names, scalar types, and nullability are recorded on `ResourceCatalogEntry.Params` (`Headless.Primitives`) and published as a JSON Schema `params` object on each generated entry in `Headless.OpenApi`'s `x-headless-error-codes` table. Values in `params` go to the client in `ProblemDetails`, so never pass secrets or identifiers the caller is not allowed to see.
  - **`description` (`errors`, `messages`, `text`, optional):** A non-empty string emitted into the generated C# XML `<summary>` docs and, for `errors` and `messages`, recorded on `ResourceCatalogEntry.Description` and published as `"description"` in OpenAPI `x-headless-error-codes` and `x-headless-message-codes`.
  - **RTL bidi isolation (`isolate`, optional at catalog root or per `@<key>`):** In right-to-left templates (such as `ar`, `ar-EG`, `he`, `fa`, `ur`, `ku-Arab`, `pa-PK`), the generator wraps non-plural-count placeholders at compile time in Unicode First Strong Isolate marks (`U+2068`/`U+2069`) — keeping `Error.Params` raw and leaving LTR templates untouched. Defaults are split by section: **on** (`true`) for `errors` and `messages`, and **off** (`false`) for `text` (which may feed SMS, PDFs, filenames, or headers). Override for a whole file with root `"isolate": true|false` or per entry with `"@<key>": { "isolate": true|false }` (entry overrides file). Plural counts are never wrapped, placeholders already surrounded by Unicode isolate marks in the template are not double-wrapped, empty or `null` arguments render as `U+2068 U+2069`, and escaped literal tokens such as `{{PropertyValue}}` (interpolated later by another library) are not generator placeholders and are not isolated automatically; write the marks around them in the RTL file, as in `\u2068{{PropertyValue}}\u2069`.
- **CLDR plurals:** Define an object with `"$plural": "count"` (or `"$plural": "@count"` in `errors`) and CLDR categories (`zero`, `one`, `two`, `few`, `many`, `other`; `other` is required, and `zero` is supported on every locale as an exact-`0` override). Built-in Unicode CLDR 48 integer cardinal rules cover every CLDR language inline with zero allocations; locales without a CLDR cardinal plural rule and categories unsupported by the locale's rule report `HRESX009`. Omitting an expected category for the locale warns with `HRESX020` (exempting exact-`0` `zero` forms and millions-only `many` forms in French, Portuguese, Spanish, Italian, Catalan, Breton, Ladin, Sicilian, and Venetian; Latvian `zero` is checked because it covers `10`–`20`, `30`, `100`, and similar counts). Keys starting with `$` outside `$schema` (at root) and `$plural` (in a plural object) are reserved and report `HRESX001` (or `HRESX019` inside `@<key>` metadata blocks).
- **Locale file naming and culture fallback:** File suffixes matching a known two- or three-letter ISO-639 BCP-47 language tag (such as `ar`, `ar-EG`, `fil`, `ckb`, `zh-Hans-CN`, `es-419`) are grouped as localized siblings of their stem; unrecognized dotted stems (such as `Order.UI.res.json`) remain standalone bare catalogs. Every generated method takes optional trailing `CultureInfo? uiCulture = null` (defaulting to `CultureInfo.CurrentUICulture`) and, when it has template placeholders or `$plural`, `CultureInfo? formatCulture = null` (defaulting to `uiCulture ?? CultureInfo.CurrentCulture`, so passing an explicit `uiCulture` formats numbers and dates in that culture unless `formatCulture` overrides it). Regional overrides (`ar-EG`, `en-GB`) may omit keys that match their parent language (`ar`, `en`) and fall back along `CultureInfo.Parent` (`ar-EG` -> `ar` -> neutral). When the neutral catalog itself uses a regional culture (such as `en-US`) alongside its parent language (`en`), exact matches prefer the neutral catalog before falling back to the parent sibling.
- **Partial override hook:** To add typed wrappers, Humanizer formatting, `BidiText.IsolateLtrIfRtl` (for `text`, `"isolate": false` entries, or forced-LTR tokens), or a declared param whose value you compute, write a `public static` method with the same name in a `partial class` beside the JSON files. The generator automatically renames the generated overloads to `private static _<MethodName>` so call sites see only your typed wrapper.
- **Opt-in `IErrorDescriptionLocalizer`:** For secondary edge localization (such as overriding external error codes in HTTP `ProblemDetails`), mark a top-level `partial class` with `[GenerateErrorLocalizer]` (or `[GenerateErrorLocalizer(typeof(OrderErrors))]`) from `Headless.Primitives`. Qualified `typeof(Ns.OrderErrors)` arguments match only that namespace, and unqualified `typeof(OrderErrors)` arguments resolve in lexical namespace and `using` scope order before falling back to simple-name matching. Requires `Headless.Api.Abstractions`.

### Configuration

| MSBuild property / item metadata | Default | Effect |
| --- | --- | --- |
| `HeadlessResourcesAutoInclude` | `true` | Auto-include `**/*.res.json` as `AdditionalFiles`. Set `false` to opt in manually. |
| `HeadlessResourcesNeutralCulture` / `NeutralCulture` | `en` | Culture code treated as neutral when no bare `<Stem>.res.json` exists, and the CLDR plural rule locale used for bare `<Stem>.res.json` files. |
| `HeadlessResourcesCodeSeparator` / `CodeSeparator` | `:` | Separator joining prefix, nested objects, and entry keys into wire codes (also overridable via JSON `"separator"`). |
| `HeadlessResourcesVisibility` / `Visibility` | `public` | Generated catalog class visibility (`public` or `internal`; also overridable via JSON `"visibility"`). Any other value reports `HRESX001`. |
| `HeadlessResource="true"` (on `AdditionalFiles`) | `false` | Opt in plain `*.en.json` / `*.ar.json` files outside the `*.res.json` suffix. |
| `SkipFile="true"` (on `AdditionalFiles`) | `false` | Exclude a specific `.res.json` file from generation. |
| `Namespace`, `ClassName`, `Prefix`, `Link` (on `AdditionalFiles`) | derived | Override namespace, base class name, wire-code prefix, or linked folder path per file (JSON `"namespace"`, `"name"`, `"prefix"` take precedence). |

### Diagnostics

The catalog generator reports `HRESX001`–`HRESX020`, and its analyzers report `HRESX100` for a string literal used as an error code and `HRESX101` for a validation message of a request that is not in a catalog with two or more languages. `Headless.Checks` reports [`HF3008`](diagnostics.md#hf3008) for an undeclared param. [Headless diagnostics](diagnostics.md#hresx001) explains each one.

---

## Headless.Hosting

The host's deploy verbs, health checks, startup validation, seeders, resource provisioning, warm-ups, and service-registration helpers.

| Capability | Entry point | Section |
| --- | --- | --- |
| Host verbs for deploy and verification | `RunHeadlessAsync(args)` | [Host verbs](#host-verbs) |
| Environments that share one Redis or message broker | `Headless:Prefix`, `ConfigureHeadlessPrefix`, `HeadlessPrefixOptions.Apply` | [Isolation prefix](#isolation-prefix) |
| Readiness checks for dependencies | `AddHeadlessHealthCheck`, `ConfigureHeadlessHealthCheck`, `RemoveHealthChecks` | [Health checks](#health-checks) |
| Pre-rollout dependency check | the `check` verb | [Health check command](#health-check-command) |
| What the host registered, without starting it | the `describe` verb | [Host manifest](#host-manifest) |
| Tables, queues, and containers a feature needs | the `resources` verb, `IResourceProvisioner` | [Resource provisioning](#resource-provisioning) |
| Data the code declares | the `seed` verb, `ISeeder` | [Database seeders](#database-seeders) |
| Work that prepares the first requests | `IWarmup` | [Warm-up](#warm-up) |
| Refuse to start on a misconfiguration | `IHeadlessStartupValidator` | [Startup validators](#startup-validators) |
| Test that a host composes, without starting it | `HostCompositionValidator` | [Validating composition](#validating-composition-without-starting) |
| How long the host takes to start and become ready | `AddHostingInstrumentation()`, `HostingDiagnostics.MeterName` | [Startup metrics](#startup-metrics) |
| Fail at start when a provider package is missing | `RequireRegisteredService<T>` | [Required services](#required-services) |
| Validated options | `Configure<TOptions, TValidator>` | [Options with validation](#options-with-validation) |
| Conditional, replacing, and decorating registrations | `AddIf`, `AddOrReplace*`, `TryDecorateWith` | [Service registration helpers](#service-registration-helpers) |
| Sequential GUIDs | `AddHeadlessGuidGenerator()` | Registers keyed `IGuidGenerator` strategies for `SequentialGuidType.Version7` and `SequentialGuidType.SqlServer`, plus an unkeyed default. The contracts are in [extensions.md](extensions.md). |
| Structured logging scopes | `LogState`, `HeadlessLoggerExtensions` | A scope builder with fluent property and tag methods, and level-gated `Log*` overloads that build the scope inline |
| Mask text and exceptions without referencing the redaction package | `ILogTextMasker`, `RecordException(activity, exception)` | `AddHeadlessRedaction` registers it. Resolve it with `GetService` as optional and write the raw value when it is `null`. `RecordException` records a span exception event with its message and rendered text masked. See [logging.md](logging.md#headlessloggingredaction) |
| Relational schema steps | `AddHeadlessSchemaContribution` | [SQL](sql.md#schema-runner-apply-verify-and-deploy-time-scripts), including [its observability](sql.md#schema-runner-observability) |

### Setup

```bash
dotnet add package Headless.Hosting
```

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<MyOptions, MyOptionsValidator>(builder.Configuration.GetSection("MySection"));
builder.Services.AddSeeder<UserSeeder>();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddDeployStepsOnStartup(); // provision resources and seed as the host starts
}

var app = builder.Build();
// ... middleware and endpoints ...

return await app.RunHeadlessAsync(args);
```

**Verify:** `dotnet MyApp.dll describe` exits 0 and prints a JSON manifest, which proves the host builds and passes startup validation without reaching any dependency. `dotnet MyApp.dll check` exits 0 when every dependency the host registered answers.

### Host verbs

`RunHeadlessAsync(args)` (namespace `Microsoft.Extensions.Hosting`) reads the first argument:

| First argument | What it does | Starts the host |
| --- | --- | --- |
| `describe` | Prints the [host manifest](#host-manifest) as JSON | No |
| `check` | Runs the health checks once ([Health check command](#health-check-command)) | No |
| `resources <subcommand>` | Provisions, verifies, purges, deletes, lists, or reports resources ([Resource provisioning](#resource-provisioning)) | No |
| `seed [verify\|list]` | Runs or verifies the seeders ([Database seeders](#database-seeders)) | No |
| `deploy` | Runs `resources provision`, then `seed`, and stops at the first that fails. Takes no arguments; run the two verbs separately for filters or a timeout. | No |
| `retention <run\|list>` | Lists registered [operational retention](#operational-retention) targets or runs one or all enabled targets once (`--target <name>`, `--timeout <seconds>`) | No |
| A verb registered with `AddHostCommand` | Runs that `IHostCommand`, such as `keys` from `Headless.Encryption` ([Add a verb](#add-a-verb)) | No |
| Anything else | Runs the host as `RunAsync` does | Yes |

- **Arguments are checked first.** Every verb parses its arguments before anything else runs. An unknown subcommand or option, an option the subcommand does not take, a repeated option, or a missing value prints the error and the usage to standard error and exits `2`. A value that starts with `-` counts as missing. `describe`, `check`, and `deploy` take no arguments, so `check extra` exits `2`. `<verb> --help` prints the usage to standard output and exits `0`, even when the configuration does not validate.
- **Every verb validates like a start.** It runs options marked `ValidateOnStart`, then every `IHeadlessStartupValidator`, in the order a real start does. A verb never starts a hosted service, so it opens no broker connection and claims no job. The resource [startup checks](#what-a-starting-host-checks) are skipped, so `resources provision` can create what a start would reject.
- **Verbs run only `IAsyncStartupValidator` registrations from `Microsoft.Extensions.Options`.** A validator you register only as the obsolete `IStartupValidator` runs on a real start but not during `check`, `describe`, `resources`, `seed`, or `deploy`, so a verb passes a configuration the start rejects. Implement `IHeadlessStartupValidator` for your own checks, or `IAsyncStartupValidator` when you replace the options validator. **Verify:** run `check` with the configuration your validator rejects. The command must exit non-zero with your validator's message.
- **Run verbs from the host's own entry point.** Only the entry point sees the host's real configuration sources.
- **Console logging goes to standard error** during a verb, for hosts built with `HostApplicationBuilder` or `WebApplicationBuilder`. A host built with the legacy `Host.CreateDefaultBuilder` can still write Microsoft console logger lines to standard output. `describe` then writes a warning to standard error first. Filter the log lines out, or turn console logging off for the command.
- **A normal run validates options before it builds hosted services**, as `RunAsync` does. An invalid `ValidateOnStart` option throws its `OptionsValidationException`, even when a hosted service constructor would fail first. `IHeadlessStartupValidator` checks run later, after the hosted services are built and before any of them starts.
- **A normal run exits 1 after a background fault.** When the host runs normally, `RunHeadlessAsync` returns 0, or 1 when a `BackgroundService` had faulted by the time the host began stopping. It then writes `Host stopped: {service} failed: {message}` to standard error. A fault the stop causes, such as a disposed client during shutdown, does not count. Orchestrators see the exit code.
- **A failure prints one line.** When validation fails or a verb throws, standard error gets `<verb> failed: <message>`, such as `check failed: …` or `resources failed: …`, without a stack trace, and the exit code is `1`.
- The host is disposed in every mode.

#### Add a verb

When an operator step must run against the host's services and configuration without starting the host, add it as a verb instead of a separate console app. A verb parses, validates, and reports exactly like the built-in ones:

```csharp
public sealed class ReindexCommand(AppDbContext db) : IHostCommand
{
    public static HostCommandSyntax Syntax { get; } =
        new("reindex", "Usage: reindex <run|status> [--table <name>]... [--timeout <seconds>]")
        {
            Subcommands = ["run", "status"],
            RequiresSubcommand = true,
            Options = [new("table", "-t", "--table") { AllowsRepeat = true }, HostCommandOption.Timeout],
        };

    public async Task<int> RunAsync(HostCommandContext context, CancellationToken ct)
    {
        var tables = context.Arguments.ValuesOf("table");

        if (tables.Count == 0 && context.Arguments.Subcommand == "run")
        {
            return await context.UsageErrorAsync("reindex run needs at least one --table.", ct);
        }

        // ... do the work with db, then report one aligned line per row:
        await context.WriteOutputAsync(HostCommandTable.Format([new(["orders", "Ok"])]), ct);

        return HostCommandExitCodes.Success;
    }
}

services.AddHostCommand<ReindexCommand>();
```

1. Implement `IHostCommand`. The static `Syntax` names the verb, its usage text, its subcommands, and its options. `RunAsync` receives `context.Arguments`, already parsed.
2. Declare each option with `HostCommandOption`: `IsSwitch` for a flag with no value, `AllowsRepeat` to keep every value, `Subcommands` to limit it to some subcommands, and `Accepts` with `ValueDescription` to check its value. Use `HostCommandOption.Timeout` for `--timeout <seconds>` (1 to 4,294,967 seconds) and read it with `context.Arguments.Timeout`.
3. Write the result with `context.WriteOutputAsync` and diagnostics with `context.WriteErrorAsync`. For an argument error the syntax cannot express, such as two options that exclude each other, return `context.UsageErrorAsync(message, ct)`. Return a `HostCommandExitCodes` value: `Success` (0), `Failure` (1), or `Usage` (2).
4. For an operation that deletes data, call `context.GetDestructiveRefusal(operation, remedy)`. It returns a refusal outside `ResourceProvisioningOptions.DestructiveEnvironments` (Development and Test by default). Print it and return `Usage` unless the operator passed your confirmation switch, as `resources purge --force` does.
5. Register it with `services.AddHostCommand<TCommand>()`.

- **Names.** The verb matches the first argument exactly and case-sensitively. `HostCommandSyntax` throws `ArgumentException` for an empty verb, one with white space, or one starting with `-`. `AddHostCommand` throws `InvalidOperationException` for a built-in verb or when another type already holds the verb. Registering the same type again does nothing.
- **Run.** The arguments are parsed and `--help` is answered first. Then the verb validates like a start and resolves the command from a new scope, so it may take scoped services. A normal start never constructs a registered command.
- **Static abstract member.** `IHostCommand` has a static abstract `Syntax`, so it cannot be a generic type argument. Resolve a command by its own type, never as `IEnumerable<IHostCommand>`.

**Verify:** `dotnet app.dll <verb> --help` prints your usage and exits `0`, `dotnet app.dll <verb>` runs your command and exits with the code it returns, and a host started with no arguments runs as before.

**Test:** call `serviceProvider.RunHostCommandAsync<TCommand>(args, output, error, ct)` with two `StringWriter`s. It parses, validates, scopes, and reports exactly as `RunHeadlessAsync` does, without a host, and returns the exit code.

### Isolation prefix

Give each host its own prefix when several environments share one Redis or one message broker, such as worktrees, preview stacks, or sandboxes. Set it once, with no code:

```json
{ "Headless": { "Prefix": "wt1" } }
```

You can also set the environment variable `Headless__Prefix=wt1`, or call `services.ConfigureHeadlessPrefix("wt1")`. The code call wins over configuration, whether you call it before or after the features are registered.

- **Shape.** Empty (the default), or 1 to 20 lowercase letters, digits, and `-`, not starting or ending with `-`. Any other value fails the start with `OptionsValidationException` naming `Headless:Prefix`. The allowed characters include no store separator (`:`, `.`, `_`, `/`) and no pattern character, so a prefix cannot reach another environment's names or widen a pattern delete.
- **Position.** The prefix goes in front of each feature's own key prefix, joined with `:`. A lock on `orders` uses `wt1:distributed-lock:orders`, and a cache with `KeyPrefix = "app:"` writes `wt1:app:{key}`. An empty prefix leaves every name unchanged.
- **What it isolates.** Redis and in-memory cache keys and the Redis hybrid invalidation channel ([Caching](caching.md)); mutex, semaphore, and reader-writer lock resources and the Redis lock release channel ([Distributed Locks](distributed-locks.md)); Redis coordination keys ([Coordination](coordination.md)). Features that write through `ICache` or `IDistributedLock` inherit it: idempotency, rate limiting, the cache-factory lock, TUS file locks, tenant-scoped caching, Features, Settings, Permissions, and Jobs. Messaging transports put it in front of every broker name they derive: NATS subjects, streams, and durables; Redis stream keys; RabbitMQ exchanges and queues; Kafka topics and consumer groups; AWS topics and queues; Azure Service Bus topics and queues ([Host prefix](messaging/transports.md#host-prefix)). Messaging retry locks inherit it through `IDistributedLock`. InMemory messaging is per process and ignores it.
- **What it does not isolate.** Messaging storage (outbox and inbox tables), message names, and dashboards; hosts that share one messaging database and schema are one environment and need the same prefix. Database-backed locks (PostgreSQL advisory locks and SQL Server app locks, including the static `SqlServerDistributedLock` helpers), relational coordination (separated by cluster name), relational storage tables, and blob containers, `Headless.Blobs.Redis` included. Environments that share one Redis must give that blob provider distinct container names. Use a separate database, schema, or bucket for the rest.
- **One prefix per shared relational store.** Hosts that share one Jobs or other relational store are one environment. Give them the same prefix, or distinct `CoordinationOptions.ClusterName` values. Otherwise a host treats the other prefix's live nodes as dead and reclaims their in-flight rows. For the same reason, adding or changing the prefix on a running fleet that shares such a store needs a full stop and restart, not a rolling deploy.
- **Redis lock keys.** Lock storage hex-encodes the resource inside a hash tag, so a lock key does not start with the prefix and `SCAN wt1:*` does not find it. Cache and coordination keys do start with it.
- **Not a security boundary.** The prefix separates names. Credentials still decide who can reach a store.

A provider package applies the prefix to its own options with `services.ApplyHeadlessPrefix<TOptions>((options, prefix) => ...)`. The options factory applies it after every `Configure`, `PostConfigure`, and validation step, once per named instance, so a later consumer `PostConfigure` cannot remove it.

**Verify:** at start the host logs `Headless names in shared stores start with the prefix '{Prefix}'`, and `dotnet MyApp.dll describe` shows the prefix as `host.prefix`.

#### Prefix your own names

The prefix covers only the names Headless features write. When your application writes its own names to a shared store, such as a Redis pub/sub channel or the SignalR Redis backplane, apply the same prefix to them, or two environments hear each other's messages.

1. Call `services.AddHeadlessPrefix()`. It registers `HeadlessPrefixOptions`, binds it from `HeadlessPrefixOptions.ConfigurationKey` (`Headless:Prefix`), and validates it at start. Every Headless feature that writes shared names already calls it, and a repeated call adds nothing. Without it, a host that registers no such feature resolves an empty prefix and ignores the configured value.
2. Resolve `IOptions<HeadlessPrefixOptions>` and call `Apply(name, separator)`. It returns `name` unchanged when the prefix is empty, and `{prefix}{separator}{name}` otherwise. Use `:` for Redis names, so `SCAN wt1:*` finds them next to the cache and coordination keys.

```csharp
using Headless.Hosting;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

builder.Services.AddHeadlessPrefix();

// A Redis channel the application publishes to and subscribes on.
builder.Services.AddSingleton(provider =>
{
    var prefix = provider.GetRequiredService<IOptions<HeadlessPrefixOptions>>().Value;

    return new OrderEventsChannel(RedisChannel.Literal(prefix.Apply("app:order-events", ":")));
});

// The SignalR backplane channels. Configure the options through DI so the prefix comes from the host.
builder.Services.AddSignalR().AddStackExchangeRedis(builder.Configuration.GetConnectionString("Redis")!);
builder.Services
    .AddOptions<RedisOptions>()
    .Configure<IOptions<HeadlessPrefixOptions>>(
        (options, prefix) => options.Configuration.ChannelPrefix = RedisChannel.Literal(prefix.Value.Apply("signalr:", ":"))
    );

public sealed record OrderEventsChannel(RedisChannel Channel);
```

- **Length budget.** When a store limits the length of your names, subtract `HeadlessPrefixOptions.MaxLength` plus the separator length from that limit. Do not repeat `20` as a literal.
- **Registration-time values.** `Apply` needs the resolved options. When an API takes the name only while you register services, configure that API's options with `Configure<IOptions<HeadlessPrefixOptions>>(...)` as above, instead of reading configuration.

**Verify:** with `Headless__Prefix=wt1`, run `redis-cli PUBSUB CHANNELS 'wt1:*'` while the host is subscribed and confirm that your channels are listed with the prefix. A unit test can resolve `IOptions<HeadlessPrefixOptions>` from a `ServiceCollection` with `ConfigureHeadlessPrefix("wt1")` and assert that `Apply("app:order-events", ":")` returns `wt1:app:order-events`.

### Health checks

A provider package that talks to an external dependency contributes a readiness health check when you register it. Nothing connects at registration: each check probes its dependency only when a health check runs. Messaging and Jobs also contribute checks that read their own host state without I/O. A `Degraded` status in the Probe column is that check's default failure status.

| Registered by | Check name | Dependency tag | Probe |
| --- | --- | --- | --- |
| `AddPostgreSqlSql` | `sql-postgresql` | `database` | `SELECT 1`, or the configured `TestCommand`, on a new connection |
| `AddSqlServerSql` | `sql-sqlserver` | `database` | `SELECT 1`, or the configured `TestCommand`, on a new connection |
| `AddHeadlessDbContext<T>`, `AddHeadlessDbContextPool<T>` | `dbcontext-{T full name}` | `database` | Microsoft's `AddDbContextCheck<T>`: `Database.CanConnectAsync`, or the configured `TestCommand` |
| Caching `UseRedis` / `AddRedisTier` | `cache-redis` (named cache: `cache-redis-{name}`) | `redis` | `PING` to every configured endpoint, and `CLUSTER INFO` reporting `cluster_state:ok` on cluster nodes |
| Distributed locks `UseRedis` | `distributed-locks-redis` | `redis` | The same endpoint probe through the registered `IConnectionMultiplexer` |
| Messaging `UseNats` | `messaging-nats` | `messaging` | Reads the JetStream account info on a pooled connection, with a 5-second default timeout |
| Blobs `UseAzure` | `blobs-azure` (named store: `blobs-azure-{name}`) | `blobs` | Reads one page of the account's container list, or the properties of `AzureStorageOptions.HealthCheckContainerName` when set |
| Blobs `UseS3`, `UseS3Compatible` | `blobs-s3` (named store: `blobs-s3-{name}`) | `blobs` | `ListBuckets` for one bucket on the store's own client, or `ListObjectsV2` for one key of `HealthCheckContainerName` when set |
| `AddHeadlessMessaging` | `messaging` | `messaging`, `host-state` | `Unhealthy` before the Messaging host starts and once shutdown begins |
| `AddHeadlessMessaging` | `messaging-broker` | `messaging`, `host-state` | `Unhealthy` while the broker is unreachable, judged from receive and send outcomes ([Messaging](messaging/operations.md#broker-reachability)) |
| `AddHeadlessMessaging` | `messaging-consumers` | `messaging`, `host-state` | `Degraded` while any consumer circuit is `Open`, including an operator pause |
| `AddHeadlessMessaging` with `AddOutbox(name)` | `messaging-outboxes` | `messaging`, `host-state` | `Degraded` while an additional outbox is not initialized |
| Messaging PostgreSQL or SQL Server storage | `messaging-storage-postgresql-default`, `messaging-storage-sqlserver-default`; per additional outbox `messaging-storage-postgresql-outbox-{name}`, `messaging-storage-sqlserver-outbox-{name}` | `messaging`, `database` | `SELECT 1` on a new connection from that store's options |
| `AddHeadlessJobs` with background services | `jobs` | `jobs`, `host-state` | `Unhealthy` until Jobs activation completes and once shutdown begins |
| `AddHeadlessJobs` with background services | `jobs-scheduler` | `jobs`, `host-state` | `Degraded` while the scheduler is stopped by an operator or by manual start mode |
| Jobs `UsePostgreSql`, `UseSqlServer`, `UseSqlite` | `jobs-storage-postgresql`, `jobs-storage-sqlserver`, `jobs-storage-sqlite` | `jobs`, `database` | `SELECT 1` on a new connection from the store's options |
| The first `AddWarmup` call | `warmup` | `host-state` | `Unhealthy` until every gating warm-up finishes ([Warm-up](#warm-up)) |

**Tags.** Every contributed check carries `ready` (`HeadlessHealthCheckTags.Ready`), `headless` (`HeadlessHealthCheckTags.Headless`), and its dependency tag. A check that reads a running host's own state also carries `host-state` (`HeadlessHealthCheckTags.HostState`), and the [`check` verb](#health-check-command) skips it. No contributed check carries the liveness tag, so `MapHeadlessEndpoints()` shows them on `/health` and keeps them off `/alive`: a database outage never makes an orchestrator restart a healthy process. To serve readiness on its own path, map it by tag:

```csharp
app.MapHealthChecks("/ready", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains(HeadlessHealthCheckTags.Ready),
});
```

**Turn one off.** Set `Headless:HealthChecks:{name}:Enabled` to `false` in configuration, or `options.Enabled = false` in `ConfigureHeadlessHealthCheck(name, ...)`. The check is then registered on no endpoint. Configuration drops a check for one deployment without a code change:

```json
{ "Headless": { "HealthChecks": { "cache-redis": { "Enabled": false } } } }
```

**Remove checks in code.** `RemoveHealthChecks(predicate)` removes matching registrations after every other configuration runs, so its position in `Program.cs` does not matter. Use it for a check Headless did not contribute, or to remove a group by tag:

```csharp
// Drop one contributed check.
builder.Services.RemoveHealthChecks(registration => registration.Name == "messaging-nats");

// Drop every check Headless contributed, for example to use your own checks instead.
builder.Services.RemoveHealthChecks(registration => registration.Tags.Contains(HeadlessHealthCheckTags.Headless));
```

**Configure one.** `ConfigureHeadlessHealthCheck(name, options => ...)` changes a contributed check through `HeadlessHealthCheckOptions`. Its position relative to the provider registration does not matter. The same settings bind from `Headless:HealthChecks:{name}`. Code wins over configuration. A value that does not parse fails at startup with the key named.

```csharp
builder.Services.ConfigureHeadlessHealthCheck("cache-redis", options =>
{
    options.FailureStatus = HealthStatus.Degraded; // a cache outage degrades, it does not fail readiness
    options.Timeout = TimeSpan.FromSeconds(2);
    options.Tags.Add("cache");
});
builder.Services.ConfigureHeadlessHealthCheck("sql-postgresql", options =>
    options.TestCommand = "SELECT 1 FROM orders LIMIT 1"); // prove the schema, not just the server
```

| Option | Default | Effect |
| --- | --- | --- |
| `Enabled` | `true` | `false` registers the check on no endpoint |
| `FailureStatus` | `Unhealthy` | The status of a failed or timed-out probe. `Healthy` is rejected. |
| `Timeout` | none | Bounds the probe. On timeout the check reports `FailureStatus` with `A timeout occurred while running check.`. Without one, a probe runs until its driver gives up or the request is cancelled. Configuration format: `hh:mm:ss`. |
| `Tags` | none | Adds tags |
| `TestCommand` | none | Replaces the query of the SQL and DbContext checks. Other checks ignore it. The Azure blob check takes a container through `AzureStorageOptions.HealthCheckContainerName` instead. |

For anything else, change the registration in `services.PostConfigure<HealthCheckServiceOptions>(...)`.

**Observed behavior.**

- A probe that throws reports the failure status with the fixed description `The '{name}' dependency probe failed.` and the exception attached for the health-check log. The driver's message stays out of the description, because health endpoints are usually anonymous. The entry's `Duration` is the probe latency. Checks add no result data. Wrapped third-party checks strip `Healthy` descriptions and failure `Data`, and preserve `Degraded` without escalating it to `Unhealthy`.
- A cancelled health request cancels the probe and reports nothing, instead of reporting the dependency as down.
- One name gives one check. A second contribution with the same name adds its tags to the first one.
- One dependency gives one check. Checks that reach the same database (same provider, host, port, and database) or the same Redis deployment (same endpoints) collapse into one. The owner's check (`sql-*`, `dbcontext-*`) keeps its name, failure status, and timeout and takes the others' tags. So `jobs-storage-postgresql` folds into `sql-postgresql` or `dbcontext-{T}`, a Messaging store on the application's database folds into `sql-postgresql`, and `distributed-locks-redis` folds into `cache-redis` when both use one deployment. A store on its own database keeps its own check. Turning the owner off leaves the next check probing the dependency.
- Two connection pools to one database with different users share one probe. A credential that breaks for one of them shows up in its queries, not in readiness.

**Not covered.** A storage feature configured with its own connection string, instead of the shared `AddPostgreSqlSql` or `AddSqlServerSql` connection or a `HeadlessDbContext`, contributes no check. Add one with `AddHeadlessHealthCheck`. Jobs storage (PostgreSQL, SQL Server, and SQLite) and Messaging PostgreSQL and SQL Server storage are the exceptions: each probes its store's own connection. Other SQLite providers and in-memory providers contribute no check. Blobs `UseFileSystem`, `UseRedis`, and `UseSsh` contribute no check either, and Cloudflare R2 contributes one only when `HealthCheckContainerName` is set. The data-protection key-ring check (`AddDataProtectionKeyRing()`, see [api.md](api/data-protection.md#headlessdataprotectionblobs)) and the PostgreSQL search readiness check (`AddPostgreSqlSearch()`, see [search.md](search.md#headlesssearchpostgresql)) are opt-in because each adds an extra round trip on every probe.

**Add your own check.** `AddHeadlessHealthCheck(name, probe, tags)` contributes a check with the same tags, naming, and failure reporting. The probe receives the check scope's services and a cancellation token. Completing means healthy. Throwing means unhealthy.

```csharp
builder.Services.AddHeadlessHealthCheck(
    "search-elastic",
    static async (provider, cancellationToken) =>
        await provider.GetRequiredService<ISearchClient>().PingAsync(cancellationToken),
    "search"
);
```

- To collapse your check with others on the same dependency, pass a resource: `AddHeadlessHealthCheck(name, HeadlessHealthCheckResource.Shared(sp => key), probe, tags)`.
- To wrap a check another package registers on `IHealthChecksBuilder`, call `AddHeadlessHealthCheck(name, (builder, name, tags) => builder.AddXxxCheck(name, failureStatus: null, tags), dependencyTag)`.
- To give a check a different default, such as `Degraded`, call `ConfigureHeadlessHealthCheckDefault(name, options => ...)`. Configuration and `ConfigureHeadlessHealthCheck` still override it.
- Tag a check with `host-state` when it reads state only a started host has.

**Choose a community check instead** (the Xabaril `AspNetCore.HealthChecks.*` packages) when you need health decided from a query's result (for example replication lag), a dependency no Headless provider owns, or a connection string the application does not otherwise use. Register it under another name next to the contributed checks, or drop the contributed one with `RemoveHealthChecks`.

**Aspire client integrations add their own checks.** `AddNpgsqlDataSource`, `AddRedisClient`, `AddNatsClient`, and the other Aspire client integrations each register a health check by default (`PostgreSql`, `StackExchange.Redis`, `NATS`). Headless cannot tell that such a check reaches the same dependency as its own, so `/health` lists the dependency twice and probes it twice on every request. When a Headless provider already checks the dependency, turn the Aspire check off. Hand the Aspire client to the provider, so the Headless check probes the connection the application uses:

```csharp
builder.AddRedisClient("redis", configureSettings: static settings => settings.DisableHealthChecks = true);
builder.AddNatsClient("nats", configureSettings: static settings => settings.DisableHealthChecks = true);

builder.Services.AddHeadlessCaching(setup =>
    setup.UseRedis((options, provider) =>
        options.ConnectionMultiplexer = provider.GetRequiredService<IConnectionMultiplexer>()));
```

For NATS, pass the Aspire connection to Messaging the same way: `UseNats(options => options.UseConnection(provider => provider.GetRequiredService<INatsConnection>()))`. Keep the Aspire check only for a dependency no Headless provider checks. **Verify:** `/health` lists one entry per dependency, such as `cache-redis` and no `StackExchange.Redis`.

### Health check monitor

`AddHeadlessHealthCheckMonitor()` registers `IHealthCheckMonitor`, which lists the host's health checks, runs them when a caller asks, and keeps each check's last 30 results in memory. Use it to back an operator view of check history. It is opt-in.

```csharp
builder.Services.AddHeadlessHealthCheckMonitor(); // aliveTag defaults to "live", the tag /alive filters on
```

If your `/alive` endpoint filters on another tag, pass that tag (`AddHeadlessHealthCheckMonitor("liveness")`), so `HealthCheckDescriptor.IsLiveness` matches what `/alive` runs. A second call adds nothing and keeps the first call's tag.

| Member | Cost | Use it for |
| --- | --- | --- |
| `GetChecks()` | Memory read | Each current registration: `Name`, `Tags`, `FailureStatus`, `Timeout` (`null` when the registration has none), and `IsLiveness`. |
| `GetSnapshot()` | Memory read | Each current registration with its `Results` (newest last, at most 30), and the overall `Status`. |
| `ProbeAllAsync(ct)` | Runs every check against its dependency | An operator's "run all checks now" action. Returns the run's `HealthReport`. |
| `ProbeAsync(name, ct)` | Runs one check against its dependency | An operator's "run this check" action. Matches the name case-insensitively and returns `null` for a name no registration has. |

Display code reads `GetSnapshot()`. Do not call a probe method on every page refresh: each probe reaches the real dependency, and some checks write to their store, such as the data-protection key-ring check registered with `KeyRingProbeStyle.WriteProbe`, which uploads and deletes a sentinel blob.

To show this history to operators, add the dashboard's Cluster module (`AddCluster()`, [Headless.Cluster.Dashboard](coordination.md#headlessclusterdashboard)). Register your health checks before `AddCluster()` and it registers the monitor for you; register them after, and call `AddHeadlessHealthCheckMonitor()` yourself, or its Health view names this call as the missing step.

Observed behavior:

- The monitor runs no check on its own. It adds no publisher, no startup probe, and no hosted service beyond the inert one `AddHealthChecks()` registers. History fills only from `ProbeAllAsync` and `ProbeAsync`, so its spacing follows when callers probe, and a node nobody probes has none.
- A request to `/health` or `/alive`, or the [`check` verb](#health-check-command), runs the checks without feeding the history.
- `Status` is the worst latest status among the registrations with at least one result, and `null` before any probe. A registration never probed does not count.
- A check removed with `RemoveHealthChecks` or turned off in configuration is neither listed nor probed, and its earlier history is not returned.
- Each result keeps `Status`, `Duration`, `Description`, and `CompletedAt` (from the registered `TimeProvider`). It keeps no exception and no data. A check that throws is stored with the description `The '{name}' health check failed.`, so a driver message never reaches the history.
- Concurrent `ProbeAllAsync` calls share one run. A caller that cancels stops only its own wait. When every caller has cancelled, the run is cancelled and records nothing, so a hung check does not block later probes.
- A run that started before the latest recorded result of a check does not overwrite it: a slow bulk run that finishes after a newer single-check probe keeps the newer result.

**Verify:** call `ProbeAllAsync`, then assert `GetSnapshot().Checks[n].Results` holds one result per check.

### Health check command

`dotnet MyApp.dll check` runs the host's health checks once, prints one line per check, and exits non-zero when any check is `Unhealthy`. It does not start the host. Run it as a deploy step or an init container to stop a rollout whose database, Redis, or broker the new configuration cannot reach.

```bash
dotnet MyApp.dll check
```

```text
messaging-nats       Healthy     3ms
sql-postgresql       Unhealthy  41ms  The 'sql-postgresql' dependency probe failed. Connection refused
messaging            Skipped       -  Reports the state of a running host; not run before start.
messaging-broker     Skipped       -  Reports the state of a running host; not run before start.
messaging-consumers  Skipped       -  Reports the state of a running host; not run before start.
```

- **Which checks run.** Every registered check, with each registration's timeout and failure status, except those tagged `host-state`. Those print as `Skipped`. A check removed with `RemoveHealthChecks` or turned off in configuration is absent.
- **Output.** One line per check on standard output, ordered by name with skipped checks last: name, status (`Healthy`, `Degraded`, `Unhealthy`, or `Skipped`), duration in milliseconds, and description. A failed probe's line adds the exception message, which the health endpoints withhold. Treat the output as operator-only.
- **Exit code.** `1` when any check is `Unhealthy` or startup validation fails. Otherwise `0`. `Degraded` does not fail the command, which matches readiness.
- **Validation failure.** Standard error gets `check failed: {message}`, standard output stays empty, no check runs, and the exit code is `1`.
- **No checks.** Standard error gets `No health checks are registered.` and the exit code is `0`.

### Host manifest

The host manifest is a JSON document of what each feature registered in the host, such as Messaging consumers and Jobs functions with their effective settings. It answers "what does this deployed host consume and run?" without starting it. For a committed list of what the code declares, which a review can read, use the [app map](core.md#app-map).

```bash
dotnet MyApp.dll describe | jq '.sections.jobs.functions[].name'
```

```json
{
  "schemaVersion": 1,
  "sections": {
    "healthChecks": [
      { "name": "messaging", "tags": ["headless", "messaging", "ready"], "failureStatus": "unhealthy" }
    ],
    "host": {
      "applicationName": "Orders.Api",
      "environment": "Production",
      "applicationVersion": "2.4.0+9f2c1e7",
      "headlessVersion": "0.9.0+c56441b",
      "runtime": ".NET 11.0.0"
    },
    "jobs": { "functions": [] },
    "messaging": { "consumers": [], "messages": [], "outboxes": [], "transports": {} }
  }
}
```

- **Needs no infrastructure.** No section opens a connection, so `describe` succeeds when the broker and databases are unreachable, for example in CI. Configuration must still be valid: a missing RabbitMQ password, or two outboxes on one database, fails the command as it would fail a start.
- **Output.** On success, standard output carries only the JSON document and the exit code is `0`. On any failure, standard output stays empty, standard error gets `describe failed: {message}`, and the exit code is `1`.
- `schemaVersion` is `HostManifest.SchemaVersion`. It changes only when a change would break a reader of the old shape.
- **`host`** is always written: the application and environment names, the entry assembly's and Headless's informational versions, and the .NET runtime, plus `prefix` when the host has an [isolation prefix](#isolation-prefix). It names no machine and no address.
- **`healthChecks`** is always written: every registered check ordered by name, with its sorted tags, its `failureStatus` (`unhealthy` or `degraded`), and `timeoutSeconds` when it has a timeout. No probe runs.
- The other sections are sorted by name, one per registered feature. The [Messaging](messaging/operations.md#host-manifest) and [Jobs](jobs/operations.md#host-manifest) guides document theirs.
- The manifest never carries connection strings, broker addresses, credentials, or runtime state.

`MapHeadlessHostManifest(pattern, authorizationPolicy)` in `Headless.Api.ServiceDefaults` serves the same document over HTTP, behind authorization by default (see [API & Web](api.md#host-manifest-endpoint)). `HostManifest.WriteAsync(services, stream, cancellationToken)` writes it to any stream.

**Add a section.** Implement `IHostManifestSection` and register it as a singleton with `TryAddEnumerable`:

```csharp
internal sealed class SearchHostManifestSection(SearchIndexRegistry registry) : IHostManifestSection
{
    public string Name => "search";

    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("indexes");
        foreach (var index in registry.Indexes.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            writer.WriteStringValue(index.Name);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}

services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostManifestSection, SearchHostManifestSection>());
```

- `Write` writes exactly one complete JSON value, normally an object.
- Read only state that exists once the host is built. Never start a hosted service, open a connection, or call a broker.
- Write entries in a stable order, and omit a setting that does not apply instead of writing `null`, so two manifests of one configuration diff cleanly.
- Two sections with the same `Name`, or a section named `host` or `healthChecks`, fail the manifest. A section that throws fails it with a message that carries the section's error text, so never show that message to an untrusted caller.

### Resource provisioning

A provisioned resource is external state a feature needs before it runs: database tables, broker queues, a storage container. A deployment creates them with the `resources` verb, from the same entry point and configuration as the host:

```bash
dotnet MyApp.dll resources provision            # create what is missing
dotnet MyApp.dll resources verify -k Schema      # verify without writing
dotnet MyApp.dll resources list
dotnet MyApp.dll resources status -n PostgreSql/headless/Sequences
```

**Verify:** `resources provision` prints `Ok` on every line and exits `0`. Then `resources verify` exits `0`.

| Subcommand | Effect |
| --- | --- |
| `provision` | Creates whatever is missing. Idempotent: run it on every release. |
| `verify` | Checks each resource without writing |
| `purge` | Removes data and keeps the structure, in reverse dependency order. [Guarded](#destructive-subcommands). |
| `delete` | Deletes what `provision` created, in reverse dependency order. [Guarded](#destructive-subcommands). |
| `status` | Prints each resource's status values, indented under it |
| `list` | Lists the resources, noting any that cannot purge or delete. Runs nothing. |

- **A subcommand is required.** A bare `resources` exits `2` with the usage, so a deploy script never changes state by omission.
- **Filters.** `-k|--kind <kind>` and `-n|--name <name>` match exactly, ignoring case. Repeat a flag to match any of its values. When you pass both flags, a resource must match both.
- **Timeout.** `--timeout <seconds>` (1 to 4,294,967 seconds; not accepted on `list`) bounds the whole run. The resource running when it elapses, and every resource not yet reached, report `TimedOut`. Without it, each resource's own timeouts apply, such as the schema runner's 2-minute lock wait and 10-minute DDL command timeout. `--force` is accepted only on `purge` and `delete`.
- **Output.** One aligned line per resource on standard output: kind, name, status (`Ok`, `Failed`, `Unsupported`, or `TimedOut`), duration, and the failure message.
- **Every resource runs.** A failure does not stop the run, so the report names every resource. Resources run one at a time, in dependency order.

| Exit code | When |
| --- | --- |
| `0` | Every resource is `Ok` or `Unsupported`, or no resource is registered |
| `1` | Any resource fails or times out, or startup validation fails |
| `2` | A missing or unknown subcommand or option, a missing or invalid value, filters that match no resource, or `purge` or `delete` outside the allowed environments without `--force` |

#### Destructive subcommands

`purge` and `delete` run without a flag only in the environments listed in `ResourceProvisioningOptions.DestructiveEnvironments` (default `Development` and `Test`, compared ignoring case). Every other environment, whatever its name, refuses them and exits `2` unless you pass `--force`: `dotnet MyApp.dll resources delete --force`. To allow another environment, call `services.ConfigureResourceProvisioning(o => o.DestructiveEnvironments.Add("QA"))`.

#### What a starting host checks

The host never creates a resource. It verifies each one, as the provisioner's `StartupCheck` (`ResourceStartupCheck`) says:

| `StartupCheck` | When the resource is missing or changed | Default for |
| --- | --- | --- |
| `FailStart` | The host start fails before any hosted service starts, naming every such resource and `resources provision`. | `Schema` (every contribution that is not export-only), `EntityFramework` |
| `GateReadiness` | The host starts. The `warmup` readiness check stays `Unhealthy`, naming the resource, until it appears. | `RabbitMQ` and any transport topology, `AzureBlob`, `S3Bucket`, `BlobS3Bucket`, `TusDirectory`, and a custom provisioner that does not override it |
| `None` | Nothing at startup. Only `resources verify` checks it. | `MaxMind`, export-only schema contributions |

To change a kind's check, call `services.ConfigureResourceProvisioning(o => o.StartupChecks["RabbitMQ"] = ResourceStartupCheck.None)`. To disable every resource startup check without listing internal kind names (such as in a database-free host test), call `services.DisableResourceStartupChecks()`, which sets `ResourceProvisioningOptions.DefaultStartupCheck = ResourceStartupCheck.None`, clears earlier per-kind overrides, and short-circuits before resolving any provisioners or sources; later `ConfigureResourceProvisioning` calls can still opt individual kinds back in. The schema checks read each schema's history once per host. A history row this host does not register logs `SchemaRunnerUnknownStep`.

#### Resource kinds

Each kind has a public constant on the type that registers it. Compare `Kind` with the constant, never a copied string: the value is what an operator passes to `-k`, and the constant keeps the two in step.

| Kind | Constant | Registered by | Name | Provision | Verify | Purge | Delete |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `Schema` | `SchemaRunner.ResourceKind` | Every relational storage feature, one per schema contribution | `{dialect}/{schema}/{feature}`. When one feature and schema live in two databases (an additional outbox on its own database), each name ends in `@` and a short hash of its database, so `-n` can pick one. | Applies the missing steps, export-only contributions included | Fails on a missing step or a changed checksum | Deletes the rows of its tables, keeping host-state tables, sequences, and history | Drops its tables and sequences and deletes its history rows, so the next `provision` recreates them. A contribution that declares no objects supports neither. |
| `EntityFramework` | `HeadlessDbContextMigrationsServiceCollectionExtensions.MigrationsResourceKind` | `AddDbContextMigrations<TContext>()` | The context type name | Applies the pending migrations, after every `Schema` resource | Fails naming each pending migration | Unsupported | Unsupported |
| `Kafka` | `SetupMessagingKafka.TopologyResourceKind` | `UseKafka` | `topology` | Creates one topic per message a Queue consumer subscribes to and per registered Queue-lane message, with `TopicOptions`. Keeps a topic that already exists | Reads every topic's metadata in one request and checks that each exists | Deletes the records of the topics this host consumes, up to each partition's end | Deletes the topics this host consumes. Keeps the consumer groups. See [Kafka topics](messaging/kafka.md#topics). |
| `RabbitMQ` (any transport with topology) | `SetupMessagingRabbitMq.TopologyResourceKind` | `UseRabbitMq` | `topology` | Declares the lane exchanges, one queue per competing consumer subscription and registered Queue-lane message, and the bindings. With dead-lettering enabled, also declares the `.dlx` exchanges and `headless_dlq.` queues those live queues use | Passively declares the lane exchanges and checks that the live queues and any configured dead-letter queues exist | Purges the queues this host consumes and their configured dead-letter queues | Deletes the queues this host consumes and their configured dead-letter queues. Keeps the exchanges. See [RabbitMQ topology](messaging/rabbitmq.md#names-and-topology). |
| `RedisStreams` | `SetupMessagingRedis.TopologyResourceKind` | `UseRedis` | `topology` | Creates one consumer group, with its stream, per stream a competing consumer subscription reads and per registered Queue-lane message (`XGROUP CREATE ... MKSTREAM`). A group that exists counts as created | Reads each stream's groups (`XINFO GROUPS`, one batch) and fails naming the first missing group | Re-creates each group this host consumes at the stream's end, dropping its backlog and pending entries, and trims a Queue-lane stream. Other identities' groups on a shared Bus stream keep their entries | Deletes the groups this host consumes, and a Queue-lane stream once no group reads it. Keeps Bus streams, which every-instance consumers read without a group. Fails on any refusal other than a missing stream, such as an ACL denial. See [Redis topology](messaging/redis.md#names-and-topology). |
| `AmazonSqs` | `SetupMessagingAws.TopologyResourceKind` | `UseAws` | `topology` | Creates the Bus SNS topics, one SQS queue per competing Bus consumer identity and per registered Queue-lane message, each identity queue's policy for its topics, and the raw-delivery subscriptions | Checks the topics, queues, policy grants, and raw subscriptions without writing, and names every missing one | Purges the queues this host consumes | Unsubscribes and deletes the queues this host consumes. Keeps the topics. See [AWS topology](messaging/aws.md#names-and-topology). |
| `NatsJetStream` | `SetupMessagingNats.TopologyResourceKind` | `UseNats` | `topology` | Creates or updates the owned streams (derived, or declared with `Own`) every registered message and competing subscription lives on, then one durable per competing subscription, and removes the per-message Bus durables of older releases. Checks `Bind` streams | Lists the streams once and the consumers once per stream, and fails on a missing or divergent stream or durable | Removes the messages of each Queue subject this host consumes from its owned stream, and starts this host's Bus durables over at new messages | Deletes only this host's durables. Keeps every stream, owned or `Bind`, and the messages stored on it. See [NATS topology](messaging/nats.md#subjects-streams-and-durables). |
| `AzureServiceBus` | `SetupMessagingAzureServiceBus.TopologyResourceKind` | `UseAzureServiceBus` | `topology` | Creates the Bus topic and custom producer topics, one subscription per competing consumer identity with one rule per message it consumes, and one queue per registered Queue-lane message | Lists the topics and queues, reads each Bus subscription's rules, and fails naming every missing entity or rule mismatch, writing nothing | Receives and deletes the messages of the subscriptions and queues this host consumes and of their dead-letter subqueues | Deletes those subscriptions and queues. Keeps the topics. See [Azure Service Bus topology](messaging/azure-service-bus.md#topology). |
| `AzureBlob` | `SetupTusAzure.ContainerResourceKind` | `UseAzure` in `AddHeadlessTus` | The container name | Creates the container with `ContainerPublicAccessType` | Fails when the container does not exist | Deletes the blobs under `BlobPrefix`, every tenant's uploads included, keeping the container | Deletes the blobs under `BlobPrefix`, then the container only when nothing else is left in it (see [Tus](tus.md#headlesstusazure)) |
| `S3Bucket` | `SetupTusS3.BucketResourceKind` | `UseS3` or `UseCloudflareR2` in `AddHeadlessTus` | The bucket name | Creates the bucket on AWS and S3-compatible servers (a bucket the account already owns counts as created). On Cloudflare R2 (`UseCloudflareR2` or `Provider = R2`), verifies the bucket exists without calling `PutBucket` (buckets are created out of band). | Fails when the bucket does not exist (and maps R2 `403` to an actionable `ResourceProvisioningException`) | Deletes the store's objects under `Prefix`, every tenant's uploads included, keeping the bucket and every other object | Deletes the same objects, then the bucket only when nothing else is left in it; on Cloudflare R2, skips `DeleteBucket` (see [Tus](tus.md#headlesstuscloudflarer2) and [Tus S3](tus.md#headlesstuss3)) |
| `TusDirectory` | `SetupTusFileSystem.DirectoryResourceKind` | `UseFileSystem` in `AddHeadlessTus` | The folder's path | Creates the folder, mode `0700` on Unix unless `RestrictDirectoryAccess` is off, and narrows an existing folder's mode | Fails when the folder does not exist or the host cannot create a file in it. The probe file is deleted as it closes | Deletes everything in the folder, every tenant's uploads included, keeping the folder | Deletes the folder and everything in it (see [Tus](tus.md#headlesstusfilesystem)) |

These kinds belong to one package each, and its guide describes the operations:

| Kind | Constant | Registered by |
| --- | --- | --- |
| `BlobS3Bucket` | `SetupS3Blob.BucketResourceKind` | `AddS3BucketProvisioner` in `AddHeadlessBlobs` ([S3 and R2 buckets](blobs.md#share-an-s3-client-and-provision-buckets)) |
| `EncryptionKeys` | `SetupEncryption.KeysResourceKind` | `AddHeadlessEncryption` ([Encryption](encryption.md)) |
| `DataProtectionKeys` | `BlobStorageDataProtectionOptions.KeysResourceKind` | `PersistKeysToBlobStorage` ([Data protection](api/data-protection.md#headlessdataprotectionblobs)) |
| `MaxMind` | `SetupMaxMind.DatabasesResourceKind` | `UseMaxMind` ([IP geolocation](ip-geolocation.md)) |
| `AuditLogPartitions` | `SetupAuditLogPostgreSql.PartitionsResourceKind` | `UsePostgreSql` with `AuditLogPartitioning.Monthly` ([Audit log](audit-log.md#monthly-partitions-postgresql)) |

#### Provision as a development or test host starts

```csharp
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddDeployStepsOnStartup();
}
```

- `AddDeployStepsOnStartup()` provisions every resource, then runs every seeder, before any other hosted service starts. A failure fails the host start, naming each failed resource or the failed seeder.
- `o.Resources = ResourceStartupAction.ProvisionAndPurge` also purges each resource's data after provisioning. Outside `DestructiveEnvironments` it fails the host start instead of purging.
- `o.Resources = ResourceStartupAction.None` keeps the seed step only. `o.Seed = false` keeps the resource step only.
- `o.ResourceKinds = ["NatsJetStream"]` runs the resource step for those `Kind` values only, compared case-insensitively, as `resources provision --kind` does. The host still verifies every resource as it starts. A list that matches no registered resource fails the host start.
- The resource step runs before every other hosted service, wherever the call sits. The seed step runs at the call's position.
- Outside `Development` and `Test`, the host start and the `describe` and `check` verbs fail on the `Hosting.DeployStepsOnStartup` [development-only rule](#development-only-rules) before anything is provisioned or seeded.
- A second call configures the same options again. `TryAddDeployStepsOnStartup(...)` registers the steps only when nothing registered them yet. `HeadlessTestServer` uses it, so an application that registers `ProvisionAndPurge` keeps it under the test server.

Tests and tools call the same runner on a built host: `await host.Services.ProvisionResourcesAsync()`, `PurgeResourcesAsync()`, and `DeleteResourcesAsync()`. Each runs every resource, skips unsupported operations, and then throws one `ResourceProvisioningException` whose `Failures` holds each failed resource's error. `PurgeResourcesAsync` and `DeleteResourcesAsync` throw `InvalidOperationException` and touch nothing when the host's environment is outside `DestructiveEnvironments`. Services built without an `IHostEnvironment` are allowed.

#### Add a resource

Implement `IResourceProvisioner` (`Kind`, `Name`, `ProvisionAsync`, `VerifyAsync`, `PurgeAsync`, `DeleteAsync`, `GetStatusAsync`) and register it with `services.AddResourceProvisioner(sp => ...)`. When the set depends on other registrations, such as one queue per consumer, implement `IResourceProvisionerSource` and register it with `services.AddResourceProvisionerSource<TSource>()`.

- Make every operation idempotent: a deployment runs `provision` on every release.
- Throw `ResourceProvisioningException` from `VerifyAsync` with a message that tells the operator what to run.
- Return `false` from `CanPurge` or `CanDelete` when that operation does not apply. Callers then skip it and report `Unsupported`, which is not a failure. Any exception an operation throws, `NotSupportedException` included, is `Failed`.
- Override `StartupCheck` to choose `FailStart` or `None` instead of the `GateReadiness` default.
- Override `DependsOn` to name the provisioners this one must follow. Select them by the kind's public constant, from the [resource kinds](#resource-kinds) tables. Two resources that depend on each other fail every operation with the cycle in the message.

```csharp
// Creates reporting views over tables that the application's EF Core migrations create.
public sealed class ReportingViewsProvisioner : IResourceProvisioner
{
    public string Kind => "ReportingViews";

    public string Name => "views";

    // Right: the constant. Wrong: p.Kind == "EntityFramework", a copy that nothing checks.
    public IEnumerable<IResourceProvisioner> DependsOn(IReadOnlyList<IResourceProvisioner> provisioners) =>
        provisioners.Where(static p =>
            string.Equals(p.Kind, HeadlessDbContextMigrationsServiceCollectionExtensions.MigrationsResourceKind, StringComparison.Ordinal)
        );

    public Task ProvisionAsync(CancellationToken cancellationToken) { /* CREATE OR REPLACE VIEW ... */ return Task.CompletedTask; }

    public Task VerifyAsync(CancellationToken cancellationToken) { /* one cheap read */ return Task.CompletedTask; }

    public bool CanPurge => false;

    public bool CanDelete => false;

    public Task PurgeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task DeleteAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<KeyValuePair<string, string>>>([]);
}

builder.Services.AddDbContextMigrations<AppDbContext>();
builder.Services.AddResourceProvisioner(_ => new ReportingViewsProvisioner());
```

**Verify:** `dotnet MyApp.dll resources provision` prints the `EntityFramework` line before the `ReportingViews` line, whatever the registration order.
- Keep `Name` free of host names, connection strings, and credentials: deploy logs print it.

### Database seeders

A seeder writes data the code declares (definitions, cron jobs, reference rows) into the stores. It is not a [provisioned resource](#resource-provisioning): a resource is structure that `provision` creates once, and a seeder must run again whenever the declarations change. Framework packages register their own seeders: `FeatureDefinitions`, `PermissionDefinitions`, `SettingDefinitions`, and `Jobs`.

```csharp
public sealed class UserSeeder : ISeeder
{
    public Task SeedAsync(CancellationToken cancellationToken) { /* seed users */ return Task.CompletedTask; }
}

builder.Services.AddSeeder<UserSeeder>();
builder.Services.AddDbContextMigrations<AppDbContext>(); // Headless.EntityFramework; structure, applied by `resources provision`

// Development: seed as the host starts. Production: the deployment runs `dotnet MyApp.dll seed`.
if (builder.Environment.IsDevelopment()) builder.Services.AddDeployStepsOnStartup();

// A tool or test runs them directly, in dependency order, as the `seed` verb does.
await app.Services.SeedAsync();
```

**Verify:** `dotnet MyApp.dll seed` prints `Ok` for each seeder and exits `0`. Then `dotnet MyApp.dll seed verify` exits `0`.

- **Registration.** `AddSeeder<T>()` or `AddSeeder(sp => ...)`. `ISeeder.Name` defaults to the type name.
- **Order.** Seeders run one at a time, each after the seeders its `DependsOn` names, otherwise in registration order. Two that depend on each other fail the run with the cycle in the message.
- **Scope.** Each seeder runs in a DI scope of its own, disposed when it ends, in `seed`, `seed verify`, `SeedAsync()`, and seeding on start. It gets a fresh `DbContext`, so nothing an earlier seeder tracked reaches it. Pass data between seeders through the store, not through a scoped service. `DependsOn` sets the order only: the instances it receives are not the ones that seed. Keep constructors cheap, because every registered seeder is built again for each one that runs. One seeder that begins several units of work on its own context still calls `db.ChangeTracker.Clear()` between them ([unit-of-work.md](unit-of-work.md)).
- **The host start does not seed.** Run the `seed` verb on every release, next to `resources provision`, or run `deploy`, which does both. In development and test hosts, `AddDeployStepsOnStartup()` seeds as the host starts. `HeadlessTestServer` does this by default (`seed: false` turns it off).
- **A skipped `seed` step fails silently.** Definitions that other applications on the same database read go stale, configured `Deleted*` definitions are not removed, `DynamicPermissionDefinitionsChanged` is not published, and cron changes are not applied (see the [Jobs seeder](jobs.md#headlessjobs)). Add `seed verify` to a release check to catch it.
- **Migrations are not seeders.** Register EF Core migrations with `AddDbContextMigrations<TContext>()`. `resources provision` applies them.

The `seed` verb:

| Form | Effect |
| --- | --- |
| `seed` | Runs every seeder |
| `seed -n Jobs` | Runs the named seeder. Repeat `-n` for more. |
| `seed list` | Lists the seeders |
| `seed verify` | Asks each seeder whether its store already holds what it would write. Writes nothing. |
| `--timeout <seconds>` | Bounds `seed` and `seed verify` (1 to 4,294,967 seconds; not accepted on `seed list`). Default 300. |

- **Output.** One line per seeder: name, status, duration, and message. `seed` prints `Ok`, `Failed`, or `Skipped`. A failed seeder stops the run and the rest are `Skipped`, because a later seeder may need what an earlier one writes.
- **`seed verify` output.** `Current`, `Stale`, `Unknown`, or `Failed` per seeder. `Unknown` comes from a seeder that cannot tell (the `ISeeder.VerifyAsync` default) and does not fail the command. The Features, Permissions, and Settings seeders compare their store with the code-declared definitions. The `AuditLogPartitions` seeder compares a [partitioned audit log](audit-log.md#monthly-partitions-postgresql) on EF storage with the months it should have.
- **Exit codes.** `0` on success. `1` on a failed seeder, a `Stale` or `Failed` verify result, or failed startup validation. `2` for invalid arguments or an unknown seeder name.

### Warm-up

A warm-up is work a feature does once after the host starts so its first requests do not pay for it: loading a cache, reading a key ring, downloading data, or checking that broker objects exist. Implement `IWarmup` (`Name`, `GatesReadiness`, `WarmUpAsync`) and register it with `services.AddWarmup<T>()` or `services.AddWarmup(sp => ...)`. Registering a type again adds nothing.

**Verify:** `/health` reports the `warmup` check `Healthy` once the warm-up finishes. In a test, `await host.Services.WaitForWarmupAsync(cancellationToken)` returns.

- **Never delays the start.** Every warm-up runs concurrently in the background after the host starts, each attempt in its own scope, disposed before any back-off wait. `Name` and `GatesReadiness` are read from a separate planning scope before execution starts, so keep both free of side effects.
- **Readiness waits.** The first `AddWarmup` call adds the `warmup` health check (`HeadlessHealthCheckNames.Warmup`), tagged `ready`, `headless`, and `host-state`. It reports `Unhealthy`, naming each pending warm-up and its last error, until every warm-up whose `GatesReadiness` is `true` (the default) has finished. Liveness is not affected, and the [`check` verb](#health-check-command) skips it.
- **Failures retry and never crash.** A failed warm-up logs `WarmupFailed` and retries with a jittered back-off from 1 to 30 seconds, in real time, until it succeeds or the host stops. A misconfiguration that must stop the start belongs in an [`IHeadlessStartupValidator`](#startup-validators) instead.
- **Tests wait for it.** `WaitForWarmupAsync(cancellationToken)` returns once every gating warm-up has finished. Its cancellation message names each pending one. `HeadlessTestServer` calls it before it returns.

### Startup validators

To refuse to start on a misconfiguration, implement `IHeadlessStartupValidator` and register it. Do not write a hosted service for it.

```csharp
internal sealed class OrdersModelValidator(IDbContextFactory<AppDbContext> factory) : IHeadlessStartupValidator
{
    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        if (db.Model.FindEntityType(typeof(Order)) is null)
        {
            throw new InvalidOperationException("Call modelBuilder.AddOrders() in OnModelCreating.");
        }
    }
}

services.AddStartupValidator<OrdersModelValidator>();
```

**Verify:** with the misconfiguration in place, `dotnet MyApp.dll describe` exits `1` and prints `describe failed:` followed by the validator's message.

- **Runs before every hosted service.** Validators run before any `StartAsync`, so a misconfigured host fails before background workers or consumers start. The host verbs run them too.
- **Reports every failure at once.** Each validator runs even after another fails. One failure surfaces as its own exception, unwrapped, so a typed exception such as `MissingRequiredServiceException` keeps its type. Two or more surface as a `StartupValidationException` (an `AggregateException`) whose inner exceptions are the originals. Cancelling startup stops the run and is not reported as a failure.
- **Registration.** `AddStartupValidator<T>()` and `AddStartupValidator(Type)` add a validator type once. `AddStartupValidator(Func<IServiceProvider, IHeadlessStartupValidator>)` adds one on every call, for one validator per named instance.
- **Cheap checks only.** Validators run on every instance on every start and cannot be turned off. Keep them to in-memory checks: options, EF model metadata, DI registrations, and wiring flags. Put network I/O in a [warm-up](#warm-up) or a [resource provisioner](#resource-provisioning).
- **Warnings.** A validator that only warns logs through an injected logger and returns normally.

### Validating composition without starting

`HostCompositionValidator.ValidateAsync` (namespace `Headless.Hosting.Testing`) runs the validation the `describe` verb runs, from a unit test: the `ValidateOnStart` options, then every [startup validator](#startup-validators) except the live resource check. It starts no hosted service and probes no resource.

```csharp
using Headless.Hosting.Testing;

var builder = Host.CreateApplicationBuilder();
builder.Services.AddMyApplication(builder.Configuration);
using var host = builder.Build();

await HostCompositionValidator.ValidateAsync(host, cancellationToken: ct);
```

| You have | Pass | Notes |
| --- | --- | --- |
| A built host, including a `WebApplication` | `IHost` | Make the pipeline calls first (`UseHeadless()`, `MapHeadlessEndpoints()`), so the checks that require them see them. You keep and dispose the host. |
| A root service provider | `IServiceProvider` | You keep and dispose it. |
| An `IHostBuilder` | `IHostBuilder` | Builds the host, validates it, and disposes it. |
| A `HostApplicationBuilder` or `WebApplicationBuilder` | the built host | Neither is an `IHostBuilder`: call `Build()` and pass the result. |
| A `Program` entry point | `WebApplicationFactory<TProgram>.ValidateCompositionAsync` | See [testing.md](testing.md#validating-composition-without-starting). |

To check a partly registered graph, such as an offline command that needs one scoped reader, name the roots in `scopedServiceTypes` or resolve them in `validateScope`. Both run in one temporary scope that is disposed whether the check passes or fails, and `validateScope` also receives the `CancellationToken`. The host must be built without `ValidateOnBuild`, which rejects every unresolvable registration: the default builders turn it on in `Development`, so build with another environment or call `UseDefaultServiceProvider` to turn it off.

**Verify:** remove a registration a named root depends on, and the call throws `InvalidOperationException` naming the missing service.

### Startup metrics

The host records how long it takes to start and to become ready under the `Headless.Hosting` meter (`HostingDiagnostics.MeterName`). Subscribe with `metrics.AddHostingInstrumentation()` (namespace `OpenTelemetry.Metrics`), or with `AddMeter` and the constant. `builder.AddHeadless()` with `OpenTelemetry.Enabled` already subscribes to every `Headless.*` meter. Nothing is recorded until something subscribes.

| Instrument | Kind | Unit | Attributes | Meaning |
| --- | --- | --- | --- | --- |
| `headless.hosting.startup_validator.duration` | Histogram | `ms` | `headless.hosting.startup_validator.name`, `headless.hosting.startup_validator.outcome` (`success`, `failure`), `error.type` on failure | One run of one [startup validator](#startup-validators), at every start and in every [host verb](#host-verbs). The name is the validator's full type name; a generic validator records its generic definition (``MyApp.TenantValidator`1``). A cancelled start records nothing. |
| `headless.hosting.warmup.duration` | Histogram | `ms` | `headless.hosting.warmup.name`, `headless.hosting.warmup.attempt`, `headless.hosting.warmup.outcome` (`success`, `failure`), `error.type` on failure | One attempt of one [warm-up](#warm-up), excluding the back-off before it. The name is `IWarmup.Name`. `attempt` is an integer from 1 to 10, and `10` covers the tenth and every later attempt, so a warm-up that keeps failing adds no new series. An attempt cut short by the host stopping records nothing. |
| `headless.hosting.start.duration` | Histogram | `ms` | none | Time from the operating-system process start, runtime startup included, until the host raised `ApplicationStarted`. Recorded once per host start, in a host that registers a startup validator or a warm-up. `AddHeadless()` registers a validator, so every host it sets up records it. |
| `headless.hosting.ready.duration` | Histogram | `ms` | none | Time from the operating-system process start until the `warmup` readiness check first passes: every warm-up whose `GatesReadiness` is `true` has finished. Recorded once per host start, in a host that registers a warm-up. With no gating warm-up, the check passes as the host starts, so this can come out shorter than `headless.hosting.start.duration`. |

The two process-start measurements are skipped on a platform that does not report the process start time, such as browser WebAssembly. No measurement carries an exception message or a configuration value.

**Verify:** run the host with `metrics.AddHostingInstrumentation()` and the console or OTLP exporter, start it, and read one `headless.hosting.start.duration` point, one `headless.hosting.ready.duration` point once `/health` reports the `warmup` check `Healthy`, and one `headless.hosting.warmup.duration` point per warm-up attempt. In a test, record the meter with `TelemetryRecorder(HostingDiagnostics.MeterName)` from `Headless.Testing` and assert on `recorder.Of("headless.hosting.ready.duration")` after `WaitForWarmupAsync` returns.

### Operational retention

Framework persistence modules register bounded-batch row purgers as `IRetentionTarget` implementations (`services.AddRetentionTarget<TTarget>()`). Two targets work on whole months of a [partitioned audit log](audit-log.md#monthly-partitions-postgresql) instead of rows: `audit_log.partitions` creates the missing ones in every run, even with retention disabled, and `audit_log` drops the expired ones when its `Window` is set. `IRetentionRunner` discovers every registered target, isolates failures per target, and exposes three ways to drive retention without coupling storage packages to a scheduler:

1. **Scheduled via `Headless.Jobs`:** when any `IRetentionTarget` is registered in a host that calls `AddHeadlessJobs`, `Headless.Jobs` registers the recurring job `headless.retention` (default cron `0 0 * * * *`, `CronOverlapPolicy.Skip`) to run `IRetentionRunner.RunAllAsync`. Configure or disable it via `JobsRetentionOptions.ScheduleCron` and `EnableRetentionJob`.
2. **External cron / Kubernetes CronJob:** invoke the built-in host verb without starting the host: `dotnet MyApp.dll retention list`, `dotnet MyApp.dll retention run`, or `dotnet MyApp.dll retention run --target notifications.sends --timeout 60`. `retention run` exits `0` when every targeted pass succeeds or is skipped, `1` when any target fails, and `2` on invalid arguments or an unknown `--target`.
3. **In-process:** inject `IRetentionRunner` and call `ListTargetsAsync`, `RunAllAsync`, or `RunAsync(targetName)`.

Shared option types in `Headless.Hosting`:

- `RetentionBatchOptions`: `BatchSize` (default `500`, range `1..4_000`), `MaxBatchesPerRun` (default `20`, range `1..1_000`), `MaxRunDuration` (default `30s`, range `(0, 10m]`). Validated by `RetentionBatchOptionsValidator`.
- `RetentionPolicyOptions`: adds `Window` (`TimeSpan?`, default `null` — opt-in disabled, max `36,500` days) alongside the same batching bounds. Validated by `RetentionPolicyOptionsValidator`.
- `RetentionDrainRunner.RunAsync(...)`: shared loop that stops on the first partial batch (`deleted < batchSize`), at `MaxBatchesPerRun`, or when `MaxRunDuration` elapses on monotonic `TimeProvider` timestamps.

Retention metrics publish under the `Headless.Retention` meter (`RetentionDiagnostics.MeterName`). Subscribe with `metrics.AddRetentionInstrumentation()` (namespace `OpenTelemetry.Metrics`); `builder.AddHeadless()` with `OpenTelemetry.Enabled` already subscribes to every `Headless.*` meter.

| Instrument | Kind | Unit | Attributes | Meaning |
| --- | --- | --- | --- | --- |
| `headless.retention.deleted` | Counter | `{row}` | `headless.retention.target` | Rows deleted by a retention target pass (recorded only when count > 0). |
| `headless.retention.partitions.dropped` | Counter | `{partition}` | `headless.retention.target` | Whole table partitions dropped by a retention target pass (recorded only when count > 0). Their rows are not in `headless.retention.deleted`. |
| `headless.retention.duration` | Histogram | `ms` | `headless.retention.target`, `headless.retention.outcome` (`succeeded`, `failed`) | Monotonic wall duration of one target pass. |
| `headless.retention.failures` | Counter | `{run}` | `headless.retention.target` | Target passes that ended with an unhandled exception. |

`RetentionTargetResult` and `RetentionTargetOutcome` carry the two counts apart, as `DeletedCount` and `DroppedPartitionCount`, and `RetentionRunSummary.TotalDeletedCount` sums rows only. `retention run` prints dropped partitions in the note beside the row count.

Logs and metrics carry only canonical target names and aggregate counts — never tenant IDs, user keys, or row payloads.

**Verify:** run `dotnet MyApp.dll retention list` to confirm each expected target and its `Enabled`/`Disabled` state, then run `dotnet MyApp.dll retention run --target <name>` and confirm exit code `0`.

### Required services

A Headless package can depend on a contract whose implementation ships in a provider package you choose. For example, `Headless.Settings` needs an `ICache<T>` from a caching provider. Without the provider, the host would start and fail on the first request that touches the feature. `RequireRegisteredService<T>` turns that into a start failure:

```csharp
services.RequireRegisteredService<ICache<SettingValueCacheItem>>(
    requiredBy: "Headless settings value caching",
    remedy: "Call AddHeadlessCaching(...) with a provider (UseInMemory / UseRedis / UseHybrid)."
);
```

- **Checked at startup.** The check runs as a startup validator, so registration order does not matter.
- **Never resolved.** The check asks the container whether the service is registered and never constructs it. A closed generic such as `ICache<Foo>` counts as registered when only the open generic `ICache<>` is, which is how the caching providers register.
- **One report.** Every missing service in the host is reported in one `MissingRequiredServiceException`, each line naming its `requiredBy` and `remedy`. Identical declarations collapse to one line.
- `Headless.MultiTenancy`, `Headless.Settings`, `Headless.Permissions`, and `Headless.Features` require a caching provider this way. `Headless.Idempotency.ResponseReplay` requires the durable `IIdempotentOperations` store.

`RequireSingletonService<T>(requiredBy, remedy)` (and its `Type` overload) also checks the lifetime of a service that a feature's singleton injects but the application registers:

```csharp
services.RequireSingletonService(
    typeof(IDbContextFactory<>).MakeGenericType(dbContextType),
    requiredBy: "Headless settings EF storage",
    remedy: "Register it at the default singleton lifetime: AddDbContextFactory<TContext>() or AddPooledDbContextFactory<TContext>() for a plain DbContext, or AddHeadlessDbContext<TContext>() or AddHeadlessDbContextPool<TContext>() for a HeadlessDbContext."
);
```

- **Refuses a captive dependency in every environment.** A scoped or transient registration would be captured by the singleton for the life of the host. The check reads the lifetime from the service collection and throws `InvalidServiceLifetimeException` listing every violation, including in production, where scope validation is off.
- **Judges the registration the container resolves.** The last unkeyed registration of the closed type wins. With none, the last unkeyed open-generic registration decides. Keyed registrations are ignored.
- **Also requires the registration.** A missing registration still fails with `MissingRequiredServiceException`.
- The EF storage providers of `Headless.MultiTenancy`, `Headless.Settings`, `Headless.Features`, `Headless.Permissions`, `Headless.AuditLog`, and `Headless.Jobs` require a singleton `IDbContextFactory<TContext>` this way. If one of those features fails to start with `InvalidServiceLifetimeException`, register the factory at singleton lifetime.

### Development-only rules

A host whose environment is neither `Development` nor `Test` refuses to start while it uses a setting that only suits development or tests. This covers `Staging`, `Production`, and every custom name. The `describe` and `check` verbs fail the same way. Each such setting declares a rule with a stable ID, and the host fails with one `DevelopmentOnlyRuleException` that lists every triggered rule, its reason, and the call that allows it.

| Rule ID | Triggered by | Replace it with |
| --- | --- | --- |
| `Hosting.DeployStepsOnStartup` | `AddDeployStepsOnStartup()` | `resources provision` and `seed`, or `deploy`, as a release step |
| `Emails.Dev` | `UseDevelopment` in `Headless.Emails.Dev` | A real email provider |
| `Sms.Dev` | `UseDevelopment` in `Headless.Sms.Dev` | A real SMS provider |
| `PushNotifications.Dev` | `UseDevelopment` in `Headless.PushNotifications.Dev` | A real push provider |
| `Messaging.InMemoryTransport` | `UseInMemory()` on the messaging builder or a named transport | A broker transport |
| `Messaging.InMemoryStorage` | `UseInMemoryStorage()` | A database storage provider |
| `Jobs.InMemoryPersistence` | `AddHeadlessJobs` without a durable operational store, including the implicit default | `UsePostgreSql`, `UseSqlServer`, or `UseSqlite` |
| `Idempotency.InMemory` | `UseInMemory()` on the idempotency builder | A shared idempotency store |
| `DistributedLocks.InMemory` | `UseInMemory()` on the distributed-locks builder | A distributed lock provider |
| `Fencing.InMemory` | `UseInMemory()` on the fencing builder | A shared fencing provider |
| `Authentication.InMemory` | `UseInMemory()` on the authentication builder | A database authentication storage provider |
| `Notifications.InMemory` | `UseInMemory()` on the notifications builder | A database notification storage provider |
| `Tabular.Imports.InMemory` | `UseInMemory()` on the tabular imports builder | A database import storage provider |

`DevelopmentOnlyRules` holds each ID as a constant. `UseNoop()` senders, `Headless.Caching.InMemory`, and the in-memory tenant catalog declare no rule, because each is a valid choice in a deployed host.

To keep a setting in a deployed host on purpose, such as a single-instance demo, allow its rule by ID. The list applies to the whole host, so put it in configuration that only that environment reads:

```jsonc
// appsettings.Staging.json
{ "Headless": { "DevelopmentOnly": { "AllowedRules": ["Fencing.InMemory"] } } }
```

```csharp
builder.Services.ConfigureDevelopmentOnlyRules(); // binds Headless:DevelopmentOnly (DevelopmentOnlyRuleOptions.SectionPath)

// or in code, for one environment:
if (builder.Environment.IsStaging())
{
    builder.Services.ConfigureDevelopmentOnlyRules(options =>
        options.AllowOutsideDevelopment(DevelopmentOnlyRules.FencingInMemory)
    );
}
```

The JSON alone does nothing: the host reads the section only after `ConfigureDevelopmentOnlyRules()` or `ConfigureDevelopmentOnlyRules(section)`.

**Verify:** run `DOTNET_ENVIRONMENT=Staging dotnet MyApp.dll describe`. It exits `1` and lists each triggered rule ID, and it exits `0` once every listed rule is replaced or allowed.

- **`Development` and `Test` only.** The names are compared without case. Every other name is refused, `Testing` and `Local` included.
- **No environment means `Production`.** A host built with `Host.CreateApplicationBuilder()` or `WebApplication.CreateBuilder()` and no `DOTNET_ENVIRONMENT` or `ASPNETCORE_ENVIRONMENT` runs as `Production`. Services built without an `IHostEnvironment`, such as a bare `ServiceCollection` in a unit test, are not checked.
- **Judges the final registration.** `Jobs.InMemoryPersistence` triggers only when the in-memory store is the registration that resolves, so a durable store configured through the Jobs options, or registered after `AddHeadlessJobs`, passes.
- **Unknown IDs are ignored.** Allowing an ID that no rule declares does nothing and does not fail the start.
- **Runs before deploy steps.** The check fails the start before `AddDeployStepsOnStartup()` provisions or seeds anything, even with `ServicesStartConcurrently`.
- **Declare a rule for your own provider** with `services.AddDevelopmentOnlyRule(ruleId, reason)`. The overload that takes `Func<IServiceCollection, bool>` reads the final registrations when the host starts and must not resolve services. Declaring an ID again adds nothing.

### Options with validation

`Configure<TOptions, TValidator>(...)` and `AddOptions<TOptions, TValidator>()` (namespace `Microsoft.Extensions.DependencyInjection`) register the FluentValidation validator, validate the options, and mark them `ValidateOnStart`. Overloads take an `IConfiguration` section, an `Action<TOptions>`, or an `Action<TOptions, IServiceProvider>`, plus an optional options name. `ValidateFluentValidation()` runs every registered `IValidator<TOptions>`; named `AddOptions<TOptions, TValidator>(name)` and `Configure<TOptions, TValidator>(..., name)` bind validation strictly to `TValidator` for that name.

```csharp
services.Configure<AppOptions, AppOptionsValidator>(configuration.GetSection("App"));
// Or bind directly by section path from DI's IConfiguration:
services.Configure<AppOptions, AppOptionsValidator>("App");
// Or chain on OptionsBuilder<TOptions>:
services.AddOptions<AppOptions, AppOptionsValidator>().BindSection("App");
```

When options are bound from an `IConfigurationSection` with a non-empty `Path` (or by section path via `BindSection`), FluentValidation failures report `Configuration key '<Section>:<Key>'` (for example `Sms:Twilio:From`, `App:Nested:Url`, or `App:Endpoints:0:Url`) in host startup failures and in `describe` / `check` error lines. When `IConfiguration` is registered in DI, each key failure also notes where the value came from (such as `from appsettings.Development.json` or `from environment variable Sms__Twilio__From`), or `not set; env: Sms__Twilio__From` when no provider supplies the key, without echoing secret values. Root rules report `Configuration section '<Section>'`, and unmappable paths (composite `OverridePropertyName` or dictionary `RuleForEach` paths) report `Configuration section '<Section>' (<PropertyName>)`. Named instances include `instance '<name>'` when section-bound and `{TOptions}[{name}].{PropertyName}` when configured only through delegates; default-named delegate-only or root-`IConfiguration` options report `{TOptions}.{PropertyName}` (or `{TOptions}` for a root rule with an empty property name).

Builders that bind configuration outside `Configure<TOptions, TValidator>(IConfiguration)` can bind and track in one call with `optionsBuilder.BindSection(configuration)`, `optionsBuilder.BindSection("Section:Path")`, `services.BindOptions<TOptions>(configuration, name)`, or `services.BindOptions(instance, configuration)`. For parameterless overloads that must still work on a bare `ServiceCollection` without `IConfiguration` registered (such as in unit tests), use `optionsBuilder.BindOptionalSection("Section:Path")` or `services.ConfigureOptionalSection<TOptions, TValidator>("Section:Path")`, which binds and reloads when `IConfiguration` is present and keeps defaults otherwise. When source-generated binding (`EnableConfigurationBindingGenerator`) requires calling `services.Configure<TOptions>(configuration)` directly, record the section with the low-level `TrackOptionsConfigurationSection` / `TrackConfigurationSection` helpers.

**Verify:** with an invalid value under `App:From`, the host start and `dotnet MyApp.dll describe` / `check` fail with an `OptionsValidationException` that names `App:From` and the failed rule.

An empty string in configuration is a value: a source added later that sets a key to `""` overrides an earlier source, also through `AddConfiguration`, so the bound property becomes `""` and a `NotEmpty` rule fails the start. Remove the key to keep the earlier value.

In a trimmed or native AOT application, use the `Action<TOptions>` overloads. The overloads that bind an `IConfiguration` (`Configure*`, `GetOptions`, `GetRequired`) or validate with data annotations carry `[RequiresUnreferencedCode]`, and the binding ones also `[RequiresDynamicCode]`, so the compiler warns at the call site.

### Configuration schemas and IDE completion

Packages that ship a generated `ConfigurationSchema.json` (including `Headless.Hosting` for `Headless:DevelopmentOnly` and `Headless:HealthChecks`, `Headless.Emails.Mailkit`, and other config-binding packages) pack a `buildTransitive/<PackageId>.targets` file that registers a `<JsonSchemaSegment>` for `appsettings\..*json`.

- **Rider and Visual Studio.** Completion, hover descriptions, defaults, enum values, and unknown-key warnings activate automatically in `appsettings.json` and `appsettings.*.json` after restore.
- **VS Code.** Each build merges every referenced `<JsonSchemaSegment>` into `obj/headless.appsettings.schema.json` (under `$(BaseIntermediateOutputPath)` so the path stays stable across `Debug`/`Release` and target frameworks). Point `.vscode/settings.json` at that file:

```json
{
  "json.schemas": [
    {
      "fileMatch": ["appsettings.json", "appsettings.*.json"],
      "url": "./obj/headless.appsettings.schema.json"
    }
  ]
}
```

Set `<HeadlessMergedConfigurationSchemaPath>` in your `.csproj` to change the output path, or `<HeadlessMergeConfigurationSchema>false</HeadlessMergeConfigurationSchema>` to disable the merged file. Schemas carry types, defaults, enum values, `TimeSpan` patterns, and descriptions; FluentValidation rules still run at startup. A `required` option, such as `CacheEntryOptions.Duration`, carries no default, so set its value yourself.

**Verify:** build the consuming project and confirm `obj/headless.appsettings.schema.json` exists and contains the installed package's `Headless` section (for example `Headless:Emails:Mailkit`).

### Service registration helpers

```csharp
// Conditional registration
services.AddIf(builder.Environment.IsDevelopment(), s => s.AddHeadlessEmails(setup => setup.UseDevelopment("emails.txt")));
services.AddIfElse(condition, ifAction, elseAction);

// Replacement
services.AddOrReplaceScoped<IService, NewImpl>();
services.AddOrReplaceSingleton<IService>(sp => new Impl(sp.GetRequiredService<IDep>()));

// Replaces only a known TFallback registration and keeps one the application registered.
services.AddOrReplaceFallbackSingleton<IService, NullFallback, DefaultImpl>();

// Removal
services.Unregister<IService>();

// Decorators: wrap every unkeyed registration, or only the registrations under one key.
services.TryDecorateWith<IService>((inner, sp) => new LoggingService(inner));
services.TryDecorateKeyedWith<IService>("reports", (inner, sp) => new LoggingService(inner));
```

**Verify:** no startup signal. In a test, build the provider and assert that `GetRequiredService<IService>()` returns the expected type.

- Decorators keep each registration's lifetime.
- A decorator that returns a different instance owns disposing the inner one, because the container tracks only what the factory returns.
- Decorating turns every registration into a factory, so an instance the application registered and owned (`AddSingleton(instance)`) becomes container-disposed.
- `TryDecorateKeyedWith` does not decorate a `KeyedService.AnyKey` registration.
- Disposing a scope or the provider disposes every tracked service even when one throws. One failure rethrows as it is; two or more throw one `AggregateException` with each failure in `InnerExceptions`. Catch both shapes around `Dispose` or `DisposeAsync`, because a `catch` for a service's own exception type misses the aggregate.

---

## Headless.Http.Resilience

Derives an outbound `HttpClient`'s retry policy from the side effects its calls have.

### Setup

```bash
dotnet add package Headless.Http.Resilience
```

Declare the client's effect once, where the named client is built:

```csharp
services
    .AddHttpClient<IPaymentsClient, PaymentsClient>()
    .AddEffectResilienceHandler(OutboundEffect.Unsafe);
```

**Verify:** no startup signal. In an integration test against a stub server that returns `503`, assert that an `Unsafe` POST reaches the server once and a GET is retried.

### Configuration

`AddEffectResilienceHandler(this IHttpClientBuilder, OutboundEffect effect, string? idempotencyHeader = null, Action<HttpStandardResilienceOptions>? configureResilience = null)`:

| `OutboundEffect` | Retries |
| --- | --- |
| `Safe` | Every method. Use it for read-only clients. |
| `Idempotent` | Every method, with one stable key per logical call in `idempotencyHeader`, reused across that call's retries. A header the caller set is kept. A null or empty `idempotencyHeader` throws `ArgumentException`. |
| `Unsafe` | No automatic retry for POST, PUT, PATCH, DELETE, or CONNECT. Reads stay retryable. |

`configureResilience` runs after the derived defaults. Setting `Retry.ShouldHandle` there is the explicit opt-in to retrying unsafe methods.

### Design and runtime behavior

- The call first removes every resilience handler already on the builder, so a host-wide handler added through `ConfigureHttpClientDefaults` (for example by `AddHeadless()`) cannot wrap the client and retry a declared-unsafe call.
- The effect applies per client, not per operation. A client whose reads also have side effects must not use `Unsafe`, because `Unsafe` keeps reads retryable.
- The SMS, Paymob, reCAPTCHA, Turnstile, and APNs packages declare their effects this way.

---

## Headless.NetTopologySuite

NetTopologySuite extensions for precision, permissive geometry operations, SQL Server geography compatibility, and simplification.

### Setup

```bash
dotnet add package Headless.NetTopologySuite
```

```csharp
using Headless.NetTopologySuite;
using NetTopologySuite.Geometries;

builder.Services.AddHeadlessNetTopologySuite();

var factory = new GeometryFactory(GeoConstants.HighPrecision, GeoConstants.GoogleMapsSrid);

var polygon = factory.CreatePolygon(
    new[]
    {
        new Coordinate(0, 0),
        new Coordinate(10, 0),
        new Coordinate(10, 10),
        new Coordinate(0, 10),
        new Coordinate(0, 0),
    }
);

var sanitized = polygon.SanitizeForSqlGeography(); // orientation and validity for SQL Server geography
var simplified = polygon.Simplify(GeoConstants.Around1MDegrees);
```

**Verify:** no startup signal. After `AddHeadlessNetTopologySuite()` runs, `NtsGeometryServices.Instance` is the registered `GeoServices.NtsGeometryServices`. In a test, assert that `sanitized.IsValid` is `true`.

### Configuration

`AddHeadlessNetTopologySuite()` sets `GeoServices.NtsGeometryServices` as the process-wide `NtsGeometryServices.Instance` and registers it and `GeoServices.GeometryFactory` as singletons. Call it once at startup: NetTopologySuite reads the static instance, not DI.

### Design and runtime behavior

- **Operations:** `PermissiveIntersection()`, `PermissiveUnion()`, `ComputeOverlap()`, `EnsureIsOrientedCounterClockwise()`, `Fix()`, `Simplify()` (topology-preserving), `SanitizeForSqlGeography()`, plus point and polygon creation helpers, coordinate range validation, envelope expansion (`CreateExpandBy()`), empty/lower-dimensional inspection (`ContainsEmpties()`), and feature collection conversion.
- **Repair and orientation:** `SanitizeForSqlGeography()` and `Simplify()` repair an invalid geometry, then orient its polygonal rings for SQL Server `geography` (exterior counter-clockwise, holes clockwise), across polygons, multi-polygons, and geometry collections. `Fix()` orients only what it repairs: it returns a geometry that is already valid unchanged, clockwise rings included. When repair collapses a non-empty geometry to empty, `SanitizeForSqlGeography()` throws `InvalidOperationException`, while `Fix()` and `Simplify()` throw `ArgumentException`. `Simplify(Polygon)` and `Simplify(MultiPolygon)` throw `InvalidOperationException` when a polygon comes out as several; call `Simplify(Geometry)` to receive them.
- **Envelopes and collections:** `CreateExpandBy(distance)` delegates to `Envelope.ExpandBy(distance)` on a copy without mutating the source envelope, keeping null envelopes null and collapsing envelopes shrunk past zero to null. `ContainsEmpties()` recurses into nested collections, `MultiPoint`, and `MultiLineString`.
- **Constants:** `GeoConstants.GoogleMapsSrid` (4326), the latitude and longitude bounds, precision models (`UltraPrecision`, `HighPrecision`, `SqlServerGeographyPrecision`, `StreetLevelPrecision`), and simplification tolerances (`Around11CmDegrees`, `Around1MDegrees`, `Around111MDegrees`).
- The extensions live in `HeadlessGeometryExtensions` in the `NetTopologySuite.Geometries` namespace. For a static call, write `HeadlessGeometryExtensions.SanitizeForSqlGeography(polygon)`.

---

## Headless.PhoneNumbers

libphonenumber-backed formatting, normalization, region lookup, parsing, mobile-number validation, and FluentValidation rules for the `PhoneNumber` value object.

### Setup

```bash
dotnet add package Headless.PhoneNumbers
```

```csharp
using FluentValidation;
using Headless.PhoneNumbers;
using Headless.Primitives;

public sealed class ContactValidator : AbstractValidator<Contact>
{
    public ContactValidator()
    {
        RuleFor(x => x.Phone).InternationalPhoneNumber(); // international format
        RuleFor(x => x.Mobile).MobilePhoneNumber(x => x.CountryCode); // mobile only, by calling code
    }
}

var phone = PhoneNumber.FromInternationalFormat("+201018541323");
var display = phone.GetInternationalFormat(); // "+20 10 18541323"
var key = phone.Normalize(); // lookup-normalized form
```

**Verify:** no startup signal and no DI registration. In a unit test, assert that `PhoneNumber.FromInternationalFormat("+201018541323").GetInternationalFormat()` returns `"+20 10 18541323"`, and that the validator reports `g:invalid_phone_number` for a malformed number.

### API

- Extension members on `PhoneNumber` (namespace `Headless.PhoneNumbers`): `GetNationalFormat()`, `GetInternationalFormat()`, `GetRegionCodes()`, `Normalize()`, and `ToUtilsPhoneNumber()`.
- Static members on `PhoneNumber`: `FromInternationalFormat(string?)`, `FromPhoneNumber(PhoneNumbers.PhoneNumber?)`, `Normalize(int code, string number)`, `NormalizeInternationalNumber(string)`, `GetNationalFormat(string?)`, and `GetInternationalFormat(string?)`.
- `MobilePhoneNumberValidator.IsValid(...)` checks a possible mobile number by country calling code, by region code, or in international form, which returns its normalized E.164 form.
- FluentValidation rules (namespace `FluentValidation`): `BasicPhoneNumber()`, `PhoneNumber(countryCodeFunc)`, `InternationalPhoneNumber()`, `MobilePhoneNumber(countryCodeFunc | regionCodeFunc)`, `InternationalMobileNumber()`, and `PhoneCountryCode()`.

### Design and runtime behavior

- `PhoneNumber` lives in `Headless.Primitives` and holds only `CountryCode` and a digits-only `Number`, so EF mappings and API models use it without libphonenumber. Its `ToString()` returns the raw `+{CountryCode} {Number}`, not a formatted number.
- `Number` is libphonenumber's national significant number. It keeps a leading zero that a region dials as part of the subscriber number: `FromInternationalFormat("+39 06 1234 5678").Number` is `0612345678`, and `MobilePhoneNumberValidator.IsValid(..., out normalizedNumber)` returns `+2250701234567` for Côte d'Ivoire. A national trunk prefix such as Egypt's `0` is not part of it.
- `Normalize()`, `Normalize(code, number)`, and `NormalizeInternationalNumber(...)` keep every digit of the national significant number: `NormalizeInternationalNumber("+201200000100")` returns `+201200000100`, and `Normalize(20, "01200000100")` drops only the trunk `0`. They pass the formatted number through `Headless.Text.LookupNormalizer.NormalizePhoneNumber`, which trims, removes spaces, and converts digits to ASCII and drops no digit. Versions before this one dropped one trailing `0`, so a key stored by them for a number ending in `0` is one digit short: re-normalize those rows from the source number.
- The country and region overloads of `IsValid` and the `PhoneNumber(countryCodeFunc)` rule require the calling code to be valid and the parsed number to carry that calling code. A `+`-prefixed number from another country (`"+16502530000"` checked against `20`) or an invalid calling code whose digits merge with the national number is refused. Regions that share a calling code, such as `US` and `CA` under `+1`, are not told apart. `MobilePhoneNumberValidator.IsValid` and the mobile rules also reject phone numbers with extensions (E.164 carries no extensions).
- Every formatting, normalization, and region member parses the number on each call. Cache the result when a hot path formats the same number repeatedly.
- Convert to and from libphonenumber's `PhoneNumber` with `ToUtilsPhoneNumber()` and `PhoneNumber.FromPhoneNumber(...)`. There is no conversion operator.

---

## Headless.Redis

Definition-first Lua script loading and execution, plus connection helpers, for StackExchange.Redis.

### Setup

```bash
dotnet add package Headless.Redis
```

Declare each script as a `RedisScriptDefinition` with one shared `Instance`:

```csharp
using Headless.Redis;
using StackExchange.Redis;

public sealed class IncrementWithExpireScript : RedisScriptDefinition
{
    public static IncrementWithExpireScript Instance { get; } = new();

    private IncrementWithExpireScript()
        : base(
            """
            redis.call('incrby', @key, @value)
            redis.call('pexpire', @key, @expires)
            return redis.call('get', @key)
            """
        ) { }
}
```

Run it through the loader:

```csharp
using Headless.Redis;
using StackExchange.Redis;

var redis = await ConnectionMultiplexer.ConnectAsync("localhost");
var scriptsLoader = new HeadlessRedisScriptsLoader(redis);

var result = await scriptsLoader.EvaluateAsync(
    redis.GetDatabase(),
    IncrementWithExpireScript.Instance,
    new
    {
        key = (RedisKey)"counter",
        value = (RedisValue)1,
        expires = 60_000,
    }
);
```

**Verify:** no startup signal. The first `EvaluateAsync` call returns the script's result (the counter value above). A Redis error surfaces as an exception from that call.

### Design and runtime behavior

- **Loading.** `EvaluateAsync` loads a script onto every writable node (`SCRIPT LOAD`) on its first use, then runs it by SHA (`EVALSHA`). On `NOSCRIPT` (after a failover, a restart, or a flushed script cache) it runs that call with `EVAL` and reloads on the next call. Concurrent loads are serialized.
- **Load ahead of first use** by calling `LoadAsync` with the package's scripts from an `IWarmup` whose `GatesReadiness` is `false` (see [Warm-up](#warm-up)). Never load from a startup validator or a hosted service's start, which blocks the host start on a Redis round trip.
- **One instance per definition type.** The loader caches loaded scripts by definition type and rejects a second instance of the same type. Reuse `Instance`.
- The Headless Redis providers (caching, distributed locks, coordination) load their scripts this way, in a non-gating warm-up. A host with Redis down still starts, the warm-up retries, and the Redis readiness check reports the outage.
- **Connection helpers** (`HeadlessConnectionMultiplexerExtensions`):
  - `PingAsync` sends `PING` through the default database and returns the round-trip time. Its token abandons the wait. The command itself ends through the multiplexer timeout.
  - `ProbeEndpointsAsync` sends `PING` to every configured endpoint and checks that `CLUSTER INFO` reports `cluster_state:ok` on cluster nodes.
  - `GetEndpointsKey` names the deployment by its sorted configured endpoints, without credentials and without contacting the server.
  - `CountAllKeysAsync` checks its optional `CancellationToken` before endpoint discovery and between endpoints. It cannot interrupt an in-flight `DBSIZE`.

---

## Headless.Sitemaps

XML sitemap and sitemap index writing, with localized alternates, images, and sharding past 50,000 URLs.

### Setup

```bash
dotnet add package Headless.Sitemaps
```

```csharp
using Headless.Sitemaps;

var urls = new List<SitemapUrl>
{
    new(
        location: new Uri("https://example.com/"),
        options: new SitemapUrlOptions
        {
            LastModified = DateTime.UtcNow,
            ChangeFrequency = ChangeFrequency.Daily,
            Priority = 1.0f,
        }
    ),
    new(
        location: new Uri("https://example.com/about"),
        options: new SitemapUrlOptions { ChangeFrequency = ChangeFrequency.Monthly, Priority = 0.8f }
    ),
};

await using var stream = new MemoryStream();
await urls.WriteToAsync(stream);
```

**Verify:** no startup signal. In a unit test, parse the written stream as XML and assert that it holds one `<url>` element per `SitemapUrl`.

### Large sitemaps

A sitemap file holds at most `SitemapConstants.MaxSitemapUrls` (50,000) `<url>` elements and `SitemapConstants.MaxSitemapBytes` (52,428,800 bytes, 50 MB uncompressed). `WriteAsync` closes a shard before the next entry would pass either limit and calls `onShard` for each one, in order, as soon as it fills. It returns the shard count. Build the sitemap index from it.

```csharp
// sitemapUrls is an IEnumerable<SitemapUrl> or an IAsyncEnumerable<SitemapUrl>,
// such as a streamed database query.
var shardCount = await sitemapUrls.WriteAsync(
    async (shard, ct) =>
    {
        await using var file = File.Create($"wwwroot/sitemap-{shard.Index}.xml");
        await shard.WriteToAsync(file, ct);
    },
    cancellationToken
);

var references = Enumerable
    .Range(0, shardCount)
    .Select(i => new SitemapReference { Location = new Uri($"https://example.com/sitemap-{i}.xml") });

await using var index = File.Create("wwwroot/sitemap.xml");
await references.WriteToAsync(index, cancellationToken);
```

- **A shard is valid only during its callback.** Await `shard.WriteToAsync` inside `onShard`. A call after the callback returns throws `InvalidOperationException`.
- **A blob upload needs its own buffer.** Write the shard into a `MemoryStream` inside the callback, rewind it, and upload it before the callback returns.
- **Alternates count toward the limit.** A `SitemapUrl` with alternates writes one `<url>` per alternate it emits (those selected by `WriteAlternateLanguageCodes`, else all). Its entries never split across shards, so a shard closes early when the next entry would overflow it.
- **Long URLs close a shard before 50,000.** The byte limit counts the UTF-8 XML as written, escaping, alternates, and images included, so a shard of long URLs holds fewer than 50,000. Do not assume a fixed URL count per shard. Read `shard.Count`.
- **One oversized entry still gets a file.** A single `SitemapUrl` whose own XML passes a limit, such as one with more than 50,000 emitted alternates, is written alone in a shard that exceeds it. `shard.WriteToAsync` never rejects a shard for its size.
- **`WriteToAsync` on a collection refuses oversized input.** It throws `ArgumentException` (`ParamName` is `sitemapUrls`) when the file would hold more than 50,000 `<url>` elements or 50 MB, and writes nothing to the stream. Use it only for a set you know fits, and `WriteAsync` for anything larger.
- **Memory** holds one shard's URL references at a time, and no shard XML unless the callback buffers it.
- **Each shard declares only the namespaces it uses.** `xmlns:xhtml` and `xmlns:image` appear only when one of its URLs has alternates or images. The bytes equal `WriteToAsync` on the same URLs.
- **Failure and cancellation stop enumeration.** An exception from `onShard` propagates and no more URLs are read. Cancellation is checked before each URL. An empty input calls `onShard` zero times and returns `0`.

### Localized URLs

Use `SitemapAlternateUrl` for hreflang alternates:

```csharp
var urls = new List<SitemapUrl>
{
    new(
        alternateLocations:
        [
            new() { Location = new Uri("https://example.com/en/page"), LanguageCode = "en" },
            new() { Location = new Uri("https://example.com/ar/page"), LanguageCode = "ar" },
        ],
        options: new SitemapUrlOptions { LastModified = DateTime.UtcNow }
    ),
};

await using var stream = new MemoryStream();
await urls.WriteToAsync(stream);
```

### Sitemap index

```csharp
var references = new List<SitemapReference>
{
    new() { Location = new Uri("https://example.com/sitemap-products.xml"), LastModified = DateTime.UtcNow },
    new() { Location = new Uri("https://example.com/sitemap-blog.xml"), LastModified = DateTime.UtcNow },
};

await using var stream = new MemoryStream();
await references.WriteToAsync(stream);
```

A sitemap index holds at most `SitemapConstants.MaxSitemapIndexEntries` (50,000) references and `SitemapConstants.MaxSitemapBytes` (50 MB). `WriteToAsync` throws `ArgumentException` (`ParamName` is `sitemapReferences`) for more, and writes nothing to the stream. An index cannot reference another index, so split the sitemaps across several index files and submit each one to the search engine.

### Design and runtime behavior

- Every location (`SitemapUrl`, `SitemapAlternateUrl`, `SitemapImage`, `SitemapReference`) must be an absolute URI. `SitemapAlternateUrl.LanguageCode` must be non-blank XML text, `ChangeFrequency` must be a defined enum value, and input collections cannot contain `null` elements. Invalid values throw `ArgumentException` or `ArgumentOutOfRangeException` up front, not partway through writing a file.
- `WriteAsync` skips entries that emit zero `<url>` elements (such as empty alternates or alternates excluded by `WriteAlternateLanguageCodes`), so they neither buffer in memory nor emit empty `<urlset />` shards.
- Pass optional metadata (`LastModified`, `ChangeFrequency`, `Priority`) through `SitemapUrlOptions` to either `SitemapUrl` constructor.
- `SitemapImage` adds image entries. `SitemapIndexBuilder` builds an index for large sites.

---

## Headless.Slugs

URL-friendly slug generation with Unicode normalization, Arabic support, and configurable options.

### Setup

```bash
dotnet add package Headless.Slugs
```

```csharp
using Headless.Slugs;

var slug = Slug.Create("Hello World!"); // "hello-world"
var arabic = Slug.Create("مرحبا بالعالم"); // "مرحبا-بالعالم"

var options = new SlugOptions
{
    Replacements = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["&"] = "and",
        ["@"] = "at",
        ["+"] = "plus",
    },
};

var custom = Slug.Create("Tom & Jerry @ Home", options); // "tom-and-jerry-at-home"
```

**Verify:** no startup signal. In a unit test, assert that `Slug.Create("Hello World!")` returns `"hello-world"`.

### Configuration

| `SlugOptions` property | Default | Effect |
| --- | --- | --- |
| `Separator` | `"-"` | Separator between words. A null or empty value throws `ArgumentException`. |
| `MaximumLength` | `80` | Maximum length in UTF-16 code units |
| `CasingTransformation` | `ToLowerCase` | Casing applied to the result |
| `CanEndWithSeparator` | `false` | When `false`, trailing separators are stripped |
| `Culture` | `null` | Culture for the casing transformation. `null` applies invariant casing. |
| `AllowedRanges` | A built-in set of Unicode ranges | Characters kept in the slug. An empty list admits every character. |
| `Replacements` | A built-in set | Text replacements applied before slugging |

### Design and runtime behavior

- `Replacements` replaces the default set entirely. Replacements run after the input is normalized to NFD, and each key is stored in NFD, so a key such as `ä` matches the composed and decomposed spellings alike (`["ä"] = "ae"` turns `Bär` into `baer`). Two keys that are the same text once normalized throw `ArgumentException` on assignment.
- When the `MaximumLength` cut would split a surrogate pair (possible only when `AllowedRanges` is empty), the slug is one unit shorter instead.
- A lone surrogate in the input is dropped, not thrown on, so malformed user text still yields a slug.
