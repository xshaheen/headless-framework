<p align="center">
  <img src="assets/banner.svg" alt=".NET Headless Framework" width="100%">
</p>

# .NET Headless Framework

<div align="center">

**Production backend infrastructure for .NET, without a framework taking over your app.**

[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)](https://dotnet.microsoft.com)
[![NuGet](https://img.shields.io/nuget/v/Headless.Extensions?label=nuget)](https://www.nuget.org/packages?q=Headless.)
[![GitHub Stars](https://img.shields.io/github/stars/xshaheen/headless-framework?style=social)](https://github.com/xshaheen/headless-framework)

[اللغة: العربية](README.ar.md)

267 packages &bull; One setup grammar &bull; Swap any provider in one line

[Why Headless](#why-headless) &bull; [60-second start](#60-second-start) &bull; [One grammar, every domain](#one-grammar-every-domain) &bull; [What is in the box](#what-is-in-the-box) &bull; [Package catalog](#package-catalog)

</div>

---

## Why Headless

Every backend service needs the same twenty things: a cache, blob storage, background jobs, a message bus, distributed locks, feature flags, dynamic settings, audit logs, email, SMS. You have three usual options, and each one costs you something.

- **Hand-roll them.** You write the outbox, the job claim query, and the lock renewal yourself. Those are the parts that fail at 3 a.m.
- **Glue twenty libraries together.** StackExchange.Redis, Hangfire, MassTransit, and Azure SDKs each have their own setup style, their own idea of a connection, and their own opinions about your DI container.
- **Adopt a full application framework.** You get everything at once, along with base classes you must inherit, a module system you must obey, and a migration path out that nobody wants to walk.

Headless is a fourth option. Each concern ships as a small contract package plus provider packages that you pick at the composition root. Your code depends on `ICache`, never on Redis. Every domain uses the same registration shape, so learning caching teaches you blob storage. Nothing inherits from anything, and nothing runs that you did not register.

### What that buys you

**Providers swap in one line.** Run in-memory in tests, Redis in production, and change nothing else.

```csharp
// Composition root. This is the only file that names a provider.
builder.Services.AddHeadlessCaching(setup => setup.UseInMemory()); // dev and tests
builder.Services.AddHeadlessCaching(setup => setup.UseRedis(...)); // production
```

Every service, repository, and handler that injects `ICache` is untouched by that edit. The same holds for `IBlobStorage` across S3, Azure, Cloudflare R2, the file system, Redis, and SFTP; for `IEmailSender` across SES, Azure Communication Services, and SMTP; and for messaging across seven transports.

**You install three packages, not 267.** The catalog is large because the provider matrix is large. A service that needs caching installs `Headless.Caching.Abstractions`, `Headless.Caching`, and one provider. Domain and application libraries reference the abstraction package alone. `Headless.Caching.Abstractions` pulls in two packages with no third-party dependencies: `Headless.Checks` and `Headless.Primitives`.

**Tests do not need Docker to be fast.** Caching, distributed locks, and messaging ship in-memory providers; email, SMS, and push notifications ship dev providers that send nothing; blob storage runs against the local file system. Unit tests exercise the real contract with no containers. When you want the real backend, `Headless.Testing.Testcontainers` supplies the fixtures. The repository itself runs 123 unit-test projects and 63 integration-test projects on that split.

**The hard parts are already written.** Background jobs claim work atomically with `FOR UPDATE SKIP LOCKED` on PostgreSQL and `UPDLOCK, READPAST, ROWLOCK` on SQL Server. Messaging writes to a transactional outbox inside your EF Core save. Distributed locks use PostgreSQL advisory locks and SQL Server application locks rather than an improvised `SET NX`. Node membership reads liveness from the server clock, not the node's clock. Each of these is a place where a plausible-looking implementation loses messages or runs a job twice.

**Dashboards come with it.** `Headless.Dashboard` serves feature modules under one base path, with one sign-in and live updates that reach every node. `Headless.Jobs.Dashboard` adds the Jobs module to it, for inspecting runs, failures grouped by cause, and cron schedules, and `Headless.Messaging.Dashboard` adds the Messaging module, for messages of every outbox, failures grouped by cause, and nodes found through Kubernetes or Consul. `Headless.Cluster.Dashboard` adds the Cluster module, for node liveness, metadata that differs across nodes, and the host's health checks with probes on demand, and `Headless.Leases.Dashboard` adds the Leases module, for fenced leases in every state and the distributed locks held right now, read-only.

**AI coding agents get first-class docs.** [`docs/llms/`](docs/llms/) is a per-domain documentation set written for agents to fetch on demand. See [using Headless with AI agents](#using-headless-with-ai-agents).

### When not to use it

Headless is not an application template and not a starter kit. It gives you no project scaffolding, no admin UI, no CRUD generator, and no opinion about your architecture. If you want a batteries-included platform that lays out the whole application for you, ABP or Orchard Core fits better.

It also does not force exclusivity. Keep MassTransit and add only `Headless.Caching`. Keep Hangfire and add only `Headless.Blobs`. Each family stands alone.

## 60-second start

### Stand up an API host

```bash
dotnet add package Headless.Api.ServiceDefaults
```

```csharp
var builder = WebApplication.CreateBuilder(args);

// OpenTelemetry, OpenAPI, problem details, JSON, health checks, forwarded headers,
// compression, exception handling, HSTS, status-code pages, and Headless endpoints.
builder.AddHeadless();

var app = builder.Build();

// Applies the Headless middleware order: forwarded headers, compression,
// status-code/problem-details handling, exceptions, HTTPS/HSTS, no-cache defaults, and security headers.
app.UseHeadless();

// Maps Headless operational endpoints such as health, liveness, OpenAPI JSON,
// and static web assets when enabled.
app.MapHeadlessEndpoints();

app.Run();
```

### Add a cache

Application code that only consumes a cache references `Headless.Caching.Abstractions`. A runnable host adds the runtime package plus one provider.

```bash
dotnet add package Headless.Caching.Abstractions
dotnet add package Headless.Caching
dotnet add package Headless.Caching.InMemory
```

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.UseInMemory();
    setup.AddNamed("sessions", cache => cache.UseInMemory());
});
```

To move to Redis, install the provider and change the setup member. Consuming code that depends on `ICache` does not change.

```bash
dotnet add package Headless.Caching.Redis
```

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.UseRedis(options =>
    {
        options.ConnectionMultiplexer =
            ConnectionMultiplexer.Connect(builder.Configuration.GetConnectionString("Redis")!);
    });
});
```

### Add blob storage

Use named stores when one application needs several storage backends, or several instances of the same backend.

```bash
dotnet add package Headless.Blobs.Abstractions
dotnet add package Headless.Blobs
dotnet add package Headless.Blobs.FileSystem
```

```csharp
builder.Services.AddHeadlessBlobs(blobs =>
{
    blobs.UseFileSystem(options => options.BaseDirectoryPath = "/var/app/blobs");
    blobs.AddNamed("scratch", store => store.UseFileSystem(options => options.BaseDirectoryPath = "/tmp/app-blobs"));
});
```

### Go further

[`docs/llms/index.md`](docs/llms/index.md) routes each task to the domain guide that owns its setup, runtime behavior, and provider limits. Runnable demos live in [`demo/`](demo/).

## One grammar, every domain

The registration shape is the same everywhere. Learn it once.

```csharp
services.AddHeadless<Feature>(setup => setup.Use<Provider>(options => { ... }));
```

| Domain | Entry point | Providers you pick from |
|--------|-------------|-------------------------|
| Caching | `AddHeadlessCaching` | `UseInMemory`, `UseRedis`, `UseHybrid` (L1+L2, with `UseRedisBackplane`, `UseMessagingBackplane`, or `UseSingleInstanceBackplane`) |
| Blob storage | `AddHeadlessBlobs` | `UseS3`, `UseS3Compatible`, `UseAzure`, `UseCloudflareR2`, `UseFileSystem`, `UseRedis`, `UseSsh` (optional `AddS3BucketProvisioner` for S3 and R2) |
| Resumable uploads (TUS) | `AddHeadlessTus` | `UseAzure`, `UseCloudflareR2`, `UseS3`, `UseFileSystem`, `UseStore` (any other `ITusStore`) |
| Email | `AddHeadlessEmails` | `UseAwsSes`, `UseAzure`, `UseMailkit`, `UseResend`, `UseDevelopment`, `UseNoop` |
| SMS | `AddHeadlessSms` | `UseTwilio`, `UseAwsSns`, `UseInfobip`, `UseCequens`, `UseConnekio`, `UseVictoryLink`, `UseVodafone`, `UseDevelopment` |
| Push notifications | `AddHeadlessPushNotifications` | `UseFirebase`, `UseApns`, `UseWebPush`, `UseDevelopment`, `UseNoop` |
| Notifications | `AddHeadlessNotifications` | `UsePostgreSql`, `UseSqlServer`, `UseInMemory`, plus `UseMessagingDelivery` or `UseJobsDelivery` |
| Distributed locks | `AddHeadlessDistributedLocks` | `UseInMemory`, `UseRedis`, `UsePostgreSql`, `UseSqlServer` (standalone `unit.TransactionLocks`: `AddHeadlessPostgreSqlTransactionLocks`, `AddHeadlessSqlServerTransactionLocks`) |
| Node membership | `AddHeadlessCoordination` | `UseRedis`, `UsePostgreSql`, `UseSqlServer` |
| Sequences | `AddHeadlessSequences` | `UsePostgreSql`, `UseSqlServer` |
| Arabic search | `AddHeadlessSearch` | `UsePostgreSql` |
| Fencing (durable leases) | `AddHeadlessFencing` | `UsePostgreSql`, `UseSqlServer`, `UseInMemory` |
| Idempotency | `AddHeadlessIdempotency` | `UsePostgreSql`, `UseSqlServer`, `UseInMemory`, `UseCache` |
| Tabular formats & workbooks | `AddHeadlessTabular` | Zero-DB CSV + `.xlsx` readers/writers, multi-sheet workbooks, templates |
| Tabular import pipeline | `AddHeadlessTabularImports` | `UsePostgreSql`, `UseSqlServer`, `UseInMemory` (+ `UseJobsConfirm`, `UseOutboxConfirm`) |
| Feature flags | `AddHeadlessFeatures` | `UseEntityFramework<TContext>`, `UsePostgreSql`, `UseSqlServer` |
| Field encryption | `AddHeadlessEncryption` | Key store: `UsePostgreSql`, `UseSqlServer`. Key-encryption key: `UseLocalKey`, `UseAzureKeyVault`, `UseAzureKeyVaultAesKey` |
| Dynamic settings | `AddHeadlessSettings` | `UseEntityFramework<TContext>`, `UsePostgreSql`, `UseSqlServer` |
| Permissions | `AddHeadlessPermissions` | `UseEntityFramework<TContext>`, `UsePostgreSql`, `UseSqlServer` |
| Audit log | `AddHeadlessAuditLog` | `UsePostgreSqlEntityFramework<TContext>`, `UseSqlServerEntityFramework<TContext>`, `UseEntityFramework<TContext>`, `UsePostgreSql`, `UseSqlServer` |
| CAPTCHA | `AddHeadlessCaptcha` | `UseReCaptchaV2`, `UseReCaptchaV3`, `UseTurnstile` |
| Messaging | `AddHeadlessMessaging` | Transport: `UseRabbitMq`, `UseKafka`, `UseAws`, `UseAzureServiceBus`, `UseNats`, `UseRedis`, `UseInMemory`. Named transport: `AddTransport(name)` with `UseRabbitMq` or `UseInMemory`. Storage: `UsePostgreSql`, `UseSqlServer`, `UseInMemoryStorage`. Claim check: `UseClaimCheck` |
| Background jobs | `AddHeadlessJobs` | `UsePostgreSql<TContext>`, `UseSqlServer<TContext>`, or `UseEntityFramework` with `UsePortableClaims(dialect)` |

Two rules follow from that shape:

- **Setup is explicit.** A service registers only the domains and providers it uses. No package registers itself, and none scans your assemblies uninvited.
- **Named instances are built in.** When one service talks to two caches, three blob stores, or two SMS senders, `AddNamed` gives each a key instead of forcing a second container.

## What is in the box

| Area | What you get |
|------|--------------|
| **API host** | `AddHeadless()` one-line bootstrap: problem details, OpenTelemetry, OpenAPI, health checks, compression, forwarded headers, HSTS, startup validation. Minimal API and MVC integrations, FluentValidation filters, Stripe-style HTTP idempotency. |
| **Data** | EF Core conventions, global filters, soft deletes, DDD base types, seed data. Raw connection factories for PostgreSQL, SQL Server, and SQLite. Couchbase. Geospatial support through NetTopologySuite. |
| **State and storage** | Caching (memory, Redis, hybrid L1/L2, tagging, stampede protection). Blob storage across six backends. Dynamic settings, feature flags, permissions, and audit logs, each with three storage providers. |
| **Distributed runtime** | Messaging with a transactional outbox, retries, and delayed delivery over seven transports. Background jobs with cron, retries, and source-generated registration. Distributed locks, fenced leases that refuse a stale holder's write, and durable idempotent admission that replays a stored result on retry. Attempt limiting for OTP, password-reset, and PIN flows. Node membership and liveness. An explicit unit of work that commits outbox messages and durable jobs with the transaction and dispatches them after commit. |
| **Integrations** | Email, SMS, push notifications, CAPTCHA, image processing, media text extraction, Paymob payments, TUS resumable uploads, sitemaps, slugs, URL building. |
| **Multi-tenancy** | Tenant context that flows through HTTP resolution, EF Core query filters, permission caching, and messaging headers, plus an optional tenant catalog. |
| **Testing** | xUnit v3 base classes, Bogus builders, `WebApplicationFactory` fixtures with database reset, Testcontainers fixtures, and a messaging test harness that asserts on published, consumed, and faulted messages. |

## How packages are shaped

Most feature families follow one layout:

```text
Headless.<Feature>.Abstractions  -> contracts your application code depends on
Headless.<Feature>.Core          -> provider-agnostic runtime and setup builder
Headless.<Feature>.<Provider>    -> concrete backend integration
Headless.<Feature>.Testing       -> test helpers, where the domain has them
```

Reference the abstraction package from domain and application libraries. Add the core package and a provider package at the composition root of the runnable host. That split is what keeps provider types out of business code.

## Production guidance

Production readiness is a composition choice, not a global switch.

- Choose durable providers for state that must survive a process restart.
- Use in-memory and dev providers for local development, tests, and isolated demos.
- Prefer named instances when one service talks to several logical stores or senders.
- Keep provider configuration at the composition root. Do not leak concrete provider clients into business code unless the provider option deliberately exposes an SDK type.
- Read the relevant [`docs/llms/`](docs/llms/) domain guide for setup, runtime effects, and provider limits. Package READMEs are short NuGet entry points that link to the canonical guide.
- Test the provider combination you actually run in production whenever behavior depends on storage, transactions, locks, ordering, broker delivery, or cloud service semantics.

## Versioning and compatibility

The framework is published on nuget.org at `0.4.x`. It is pre-1.0 and this is a greenfield project: breaking changes land when they materially improve correctness or the API, rather than accumulating compatibility shims. Pin your versions and read the release notes before upgrading.

- Packages target `net11.0`, so an application that references them targets `net11.0` and builds with the .NET 11 SDK or Visual Studio 2026 18.12 or later. Source generator and analyzer packages target `netstandard2.0` and need the compiler those tools ship.
- The repository pins the .NET SDK in [`global.json`](global.json).
- Release notes are published from [GitHub releases](https://github.com/xshaheen/headless-framework/releases).

Pay particular attention to release notes covering configuration APIs, provider setup, storage schema, retry behavior, and source-generated code.

## Using Headless with AI agents

Add this to the root `AGENTS.md` or `CLAUDE.md` that your coding agent loads:

```markdown
## Headless

This project uses [Headless](https://github.com/xshaheen/headless-framework).

For any task touching a `Headless.*` package, a `Headless.NET.Sdk*` SDK, or an `@xshaheen/headless-*` npm package:

1. Resolve the exact package IDs and versions used by this project.
2. Before planning, editing, or reviewing, read the [Headless agent-docs index](https://raw.githubusercontent.com/xshaheen/headless-framework/main/docs/llms/index.md). It is the one index for every Headless repository.
3. Use the index as a router: load every affected guide, resolve links relative to the file that contains them, and follow its agent rules.
4. Match the docs to the installed version. For NuGet packages, replace `main` in the URL with that repository's Git tag; the framework and the SDK have separate versions. npm packages carry their own docs in `node_modules`. If no matching docs exist, inspect the installed package and report the mismatch.

Package READMEs are discovery pages. Verify APIs against installed packages; do not guess them from memory.
```

The copied block stays small because it only routes the agent. One block covers the whole Headless family: the index links to the domain guides under [`docs/llms/`](docs/llms/), to the [build SDK guide](https://github.com/xshaheen/headless-sdk/blob/main/docs/llms/index.md), and to the docs that the web packages carry.

## Extending Headless

Provider packages are ordinary NuGet packages. To add a custom backend, implement the domain abstraction, expose a `Use{Provider}` setup extension that matches the family builder, and keep concrete provider details at the composition root. Read the README of the closest existing provider in the same domain first.

## Package catalog

<details>
<summary><strong>All 267 packages, grouped by domain</strong> — expand to browse</summary>

### API & Web

Production ASP.NET Core APIs: request and response conventions, validation pipelines, structured logging, and OpenAPI documentation.

| Package | Description |
|---------|-------------|
| [Headless.Api](src/Headless.Api/README.md) | ASP.NET Core API building blocks (problem details, tenancy, middleware) |
| [Headless.Api.ServiceDefaults](src/Headless.Api.ServiceDefaults/README.md) | `AddHeadless()` orchestrator plus Aspire-style defaults (OpenTelemetry, OpenAPI, service discovery) |
| [Headless.Api.Abstractions](src/Headless.Api.Abstractions/README.md) | API abstractions and contracts |
| [Headless.DataProtection.Blobs](src/Headless.DataProtection.Blobs/README.md) | Data protection key storage |
| [Headless.Api.FluentValidation](src/Headless.Api.FluentValidation/README.md) | FluentValidation integration for APIs |
| [Headless.Api.MinimalApi](src/Headless.Api.MinimalApi/README.md) | Minimal API utilities |
| [Headless.Api.Mvc](src/Headless.Api.Mvc/README.md) | MVC-specific utilities |
| [Headless.Api.Identity](src/Headless.Api.Identity/README.md) | ASP.NET Core Identity helpers: token providers, localized identity errors, Basic and API-key schemes |
| [Headless.Api.UserAgent](src/Headless.Api.UserAgent/README.md) | User-Agent parsing backed by DeviceDetector.NET |

### Core

Foundational building blocks shared across the framework — domain primitives, DDD base types, guard clauses, and entity/event infrastructure.

| Package | Description |
|---------|-------------|
| [Headless.Extensions](src/Headless.Extensions/README.md) | Core primitives and utilities |
| [Headless.Context.Abstractions](src/Headless.Context.Abstractions/README.md) | Ambient-context contracts: current user, principal, locale, time zone, correlation, cancellation, host identity |
| [Headless.Context](src/Headless.Context/README.md) | Ambient-context implementations and `AddHeadlessHostIdentity()` setup |
| [Headless.Hashing.Abstractions](src/Headless.Hashing.Abstractions/README.md) | Secret-hashing contracts and options |
| [Headless.Hashing](src/Headless.Hashing/README.md) | Secret hashing (PBKDF2) services |
| [Headless.Hashing.Argon2](src/Headless.Hashing.Argon2/README.md) | Argon2id secret hashing, the default `ISecretHasher` algorithm |
| [Headless.Checks](src/Headless.Checks/README.md) | Guard clauses, argument validation, the generated application module, and the build rules every Headless project gets |
| [Headless.Domain](src/Headless.Domain/README.md) | Domain entities and events, and the `IDomainEventDispatcher` that runs in-process handlers |
| [Headless.Mediator](src/Headless.Mediator/README.md) | Requests with one handler each, validation on every send, and behaviors around them |
| [Headless.MultiTenancy.Abstractions](src/Headless.MultiTenancy.Abstractions/README.md) | Tenant-context contracts plus the optional tenant catalog's store SPI and models |
| [Headless.MultiTenancy](src/Headless.MultiTenancy/README.md) | Composition surface for tenant posture across Headless packages |
| [Headless.MultiTenancy.Storage.EntityFramework](src/Headless.MultiTenancy.Storage.EntityFramework/README.md) | EF Core `ITenantStore` for the optional tenant catalog |

### Audit Log

Property-level audit logging for entity mutations and explicit business events. Records what changed, who changed it, and when.

| Package | Description |
|---------|-------------|
| [Headless.AuditLog.Abstractions](src/Headless.AuditLog.Abstractions/README.md) | Audit log contracts and interfaces |
| [Headless.AuditLog](src/Headless.AuditLog/README.md) | Audit log DI setup, options validation, and provider setup pipeline |
| [Headless.AuditLog.Storage.EntityFramework](src/Headless.AuditLog.Storage.EntityFramework/README.md) | EF Core audit log persistence |
| [Headless.AuditLog.Storage.PostgreSql](src/Headless.AuditLog.Storage.PostgreSql/README.md) | PostgreSQL raw audit log storage |
| [Headless.AuditLog.Storage.PostgreSql.EntityFramework](src/Headless.AuditLog.Storage.PostgreSql.EntityFramework/README.md) | EF Core audit log persistence on PostgreSQL: append-only and partition migration helpers |
| [Headless.AuditLog.Storage.SqlServer](src/Headless.AuditLog.Storage.SqlServer/README.md) | SQL Server raw audit log storage |
| [Headless.AuditLog.Storage.SqlServer.EntityFramework](src/Headless.AuditLog.Storage.SqlServer.EntityFramework/README.md) | EF Core audit log persistence on SQL Server: append-only migration helper |

### Authentication

Sign-in infrastructure: hashed purpose-bound challenges, credential verifiers, single-row rotating sessions with HMAC counter refresh tokens, RFC 8693 impersonation, JWT/JWKS issuance, flow policy, and MVC and Minimal API step-up gates.

| Package | Description |
|---------|-------------|
| [Headless.Authentication.Abstractions](src/Headless.Authentication.Abstractions/README.md) | Contracts for challenges, credential verifiers, sessions, impersonation, JWT/JWKS, and step-up flow policy |
| [Headless.Authentication](src/Headless.Authentication/README.md) | Core engine, OTP/magic-link verifiers, session rotation, JWT/JWKS issuer, flow evaluator, and shared SQL store |
| [Headless.Authentication.InMemory](src/Headless.Authentication.InMemory/README.md) | In-memory challenge and session stores for development and tests |
| [Headless.Authentication.PostgreSql](src/Headless.Authentication.PostgreSql/README.md) | PostgreSQL challenge and session storage with schema provisioning |
| [Headless.Authentication.SqlServer](src/Headless.Authentication.SqlServer/README.md) | SQL Server challenge and session storage with schema provisioning |
| [Headless.Authentication.Identity](src/Headless.Authentication.Identity/README.md) | ASP.NET Core Identity verifiers: password, replay-guarded TOTP, and passkeys |
| [Headless.Authentication.AspNetCore](src/Headless.Authentication.AspNetCore/README.md) | JWT bearer setup with automatic impersonation liveness checks, JWKS endpoint, and MVC/Minimal API step-up gates |

### Blob Storage

One blob storage interface with providers for every major cloud and protocol.

| Package | Description |
|---------|-------------|
| [Headless.Blobs.Abstractions](src/Headless.Blobs.Abstractions/README.md) | Blob storage interfaces |
| [Headless.Blobs](src/Headless.Blobs/README.md) | Unified setup builder for composing named blob stores |
| [Headless.Blobs.S3](src/Headless.Blobs.S3/README.md) | Amazon S3 and S3-compatible blob storage |
| [Headless.Blobs.Azure](src/Headless.Blobs.Azure/README.md) | Azure Blob storage |
| [Headless.Blobs.CloudflareR2](src/Headless.Blobs.CloudflareR2/README.md) | Cloudflare R2 (S3-compatible) blob storage |
| [Headless.Blobs.FileSystem](src/Headless.Blobs.FileSystem/README.md) | Local filesystem storage |
| [Headless.Blobs.MultiTenancy](src/Headless.Blobs.MultiTenancy/README.md) | Tenant scoping for blob stores |
| [Headless.Blobs.Redis](src/Headless.Blobs.Redis/README.md) | Redis blob storage |
| [Headless.Blobs.SignedUrlEndpoint](src/Headless.Blobs.SignedUrlEndpoint/README.md) | Signed download and upload URLs for blob stores without native presign |
| [Headless.Blobs.SshNet](src/Headless.Blobs.SshNet/README.md) | SFTP blob storage |

### Caching

Multi-tier caching behind one abstraction: in-memory, Redis, and hybrid L1/L2.

| Package | Description |
|---------|-------------|
| [Headless.Caching.Abstractions](src/Headless.Caching.Abstractions/README.md) | Caching interfaces |
| [Headless.Caching](src/Headless.Caching/README.md) | Shared factory-backed cache orchestration |
| [Headless.Caching.Hybrid](src/Headless.Caching.Hybrid/README.md) | Hybrid caching (L1/L2) |
| [Headless.Caching.Hybrid.Messaging](src/Headless.Caching.Hybrid.Messaging/README.md) | Send hybrid-cache L1 invalidations to every host over the messaging bus |
| [Headless.Caching.InMemory](src/Headless.Caching.InMemory/README.md) | In-memory caching |
| [Headless.Caching.Redis](src/Headless.Caching.Redis/README.md) | Redis caching |
| [Headless.Caching.Bcl](src/Headless.Caching.Bcl/README.md) | Adapter exposing a Headless cache as `IDistributedCache` |
| [Headless.Caching.DistributedLocks](src/Headless.Caching.DistributedLocks/README.md) | Distributed-lock-backed cache stampede protection |
| [Headless.Caching.OutputCache](src/Headless.Caching.OutputCache/README.md) | Backs ASP.NET Core output caching with a Headless cache |

### Captcha

Verify CAPTCHA tokens behind one pass/fail abstraction. Compose Google reCAPTCHA v2/v3 and Cloudflare Turnstile through a single builder, and guard endpoints with Minimal API and MVC filters.

| Package | Description |
|---------|-------------|
| [Headless.Captcha.Abstractions](src/Headless.Captcha.Abstractions/README.md) | CAPTCHA verification interfaces and builder |
| [Headless.Captcha](src/Headless.Captcha/README.md) | CAPTCHA setup and validation pipeline |
| [Headless.Captcha.ReCaptcha](src/Headless.Captcha.ReCaptcha/README.md) | Google reCAPTCHA v2/v3 provider |
| [Headless.Captcha.Turnstile](src/Headless.Captcha.Turnstile/README.md) | Cloudflare Turnstile provider |
| [Headless.Captcha.AspNetCore](src/Headless.Captcha.AspNetCore/README.md) | Minimal API and MVC filters that verify a CAPTCHA token before model binding |

### Cloudflare

Cloudflare header names, edge IP ranges to trust its forwarded headers, zone cache purge, and the ASP.NET Core side: the verified visitor address and location, Origin Lock, Cloudflare cache headers, and Cloudflare Access sign-in.

| Package | Description |
|---------|-------------|
| [Headless.Cloudflare](src/Headless.Cloudflare/README.md) | Cloudflare headers, edge IP range checks with opt-in refresh, and zone cache purge |
| [Headless.Cloudflare.AspNetCore](src/Headless.Cloudflare.AspNetCore/README.md) | Visitor address, scheme, Ray ID, and location from verified Cloudflare requests, Origin Lock, trace and log tags, `Cloudflare-CDN-Cache-Control` and `Cache-Tag` helpers, the Cloudflare Access authentication scheme, and the request's location as `ICloudflareIpLocation` |

### Email

Transactional and marketing email through one interface.

| Package | Description |
|---------|-------------|
| [Headless.Emails.Abstractions](src/Headless.Emails.Abstractions/README.md) | Email sending interfaces |
| [Headless.Emails](src/Headless.Emails/README.md) | Core email implementation |
| [Headless.Emails.Aws](src/Headless.Emails.Aws/README.md) | AWS SES email provider |
| [Headless.Emails.Azure](src/Headless.Emails.Azure/README.md) | Azure Communication Services email provider |
| [Headless.Emails.Dev](src/Headless.Emails.Dev/README.md) | Development email provider |
| [Headless.Emails.Mailkit](src/Headless.Emails.Mailkit/README.md) | MailKit SMTP provider |
| [Headless.Emails.Resend](src/Headless.Emails.Resend/README.md) | Resend REST API email provider |
| [Headless.Emails.Testing](src/Headless.Emails.Testing/README.md) | Record email attempts and script responses per address in tests |

### Encryption

Field-level envelope encryption for personal data: per-tenant data keys wrapped by a key-encryption key, values bound to their tenant and column, key rotation, and crypto-shredding.

| Package | Description |
|---------|-------------|
| [Headless.Encryption.Abstractions](src/Headless.Encryption.Abstractions/README.md) | `IFieldEncryptor`, the `EncryptedValue` frame, `IDataKeyManager`, and the provider interfaces |
| [Headless.Encryption](src/Headless.Encryption/README.md) | Registration, AES-256-GCM under HKDF subkeys, the key cache, and the local key-encryption key |
| [Headless.Encryption.AzureKeyVault](src/Headless.Encryption.AzureKeyVault/README.md) | Azure Key Vault key-encryption key: RSA-OAEP-256, or AES key wrap in a Premium vault or Managed HSM |
| [Headless.Encryption.EntityFramework](src/Headless.Encryption.EntityFramework/README.md) | Maps `EncryptedValue` properties to binary columns in EF Core |
| [Headless.Encryption.PostgreSql](src/Headless.Encryption.PostgreSql/README.md) | PostgreSQL store for the wrapped data keys |
| [Headless.Encryption.SqlServer](src/Headless.Encryption.SqlServer/README.md) | SQL Server store for the wrapped data keys |

### Feature Management

Runtime feature flags backed by persistent storage. Toggle features without a redeployment.

| Package | Description |
|---------|-------------|
| [Headless.Features.Abstractions](src/Headless.Features.Abstractions/README.md) | Feature flag interfaces |
| [Headless.Features](src/Headless.Features/README.md) | Feature management implementation |
| [Headless.Features.Storage.EntityFramework](src/Headless.Features.Storage.EntityFramework/README.md) | EF Core feature storage |
| [Headless.Features.Storage.PostgreSql](src/Headless.Features.Storage.PostgreSql/README.md) | PostgreSQL raw-DDL feature storage |
| [Headless.Features.Storage.SqlServer](src/Headless.Features.Storage.SqlServer/README.md) | SQL Server raw-DDL feature storage |

### HTML Rendering

Typed, HTML-encoded, culture-aware HTML rendering for printable documents and RTL/LTR email layouts using Razor components with no web host required.

| Package | Description |
|---------|-------------|
| [Headless.HtmlRendering.Abstractions](src/Headless.HtmlRendering.Abstractions/README.md) | `IHtmlRenderer`, `IHtmlTemplate<TModel>`, `HtmlTemplateBase<TModel>`, `HtmlRenderOptions`, and `HtmlRenderContext` |
| [Headless.HtmlRendering](src/Headless.HtmlRendering/README.md) | ASP.NET Core Razor `HtmlRenderer`, `AddHeadlessHtmlRendering`, RTL-aware print and email layouts, and bidi/email components |
| [Headless.HtmlRendering.Testing](src/Headless.HtmlRendering.Testing/README.md) | Standalone `HtmlTestRenderer` and snapshot normalizer for unit and snapshot tests |

### Identity

Identity persistence and storage extensions for ASP.NET Core Identity, built on EF Core.

| Package | Description |
|---------|-------------|
| [Headless.Identity.Storage.EntityFramework](src/Headless.Identity.Storage.EntityFramework/README.md) | EF Core identity storage |

### Imaging

Image processing with pluggable backends: resize, crop, convert, and optimize.

| Package | Description |
|---------|-------------|
| [Headless.Imaging.Abstractions](src/Headless.Imaging.Abstractions/README.md) | Image processing interfaces |
| [Headless.Imaging](src/Headless.Imaging/README.md) | Core image processing |
| [Headless.Imaging.NetVips](src/Headless.Imaging.NetVips/README.md) | libvips implementation through NetVips |

### IP Geolocation

Resolve an IP address to its country, city, coordinates, time zone, and network owner.

| Package | Description |
|---------|-------------|
| [Headless.IpGeolocation](src/Headless.IpGeolocation/README.md) | IP geolocation interfaces and setup |
| [Headless.IpGeolocation.MaxMind](src/Headless.IpGeolocation.MaxMind/README.md) | MaxMind GeoIP2 and GeoLite2 databases with automatic updates |

### Logging

Host logging on Microsoft.Extensions.Logging, and redaction of logs and telemetry.

| Package | Description |
|---------|-------------|
| [Headless.Logging](src/Headless.Logging/README.md) | Logging profile: environment-aware console, enrichment on every entry, startup logger |
| [Headless.Logging.Redaction](src/Headless.Logging.Redaction/README.md) | Data-classification taxonomy and redactors for logs |
| [Headless.Logging.Redaction.AspNetCore](src/Headless.Logging.Redaction.AspNetCore/README.md) | Credential-path redaction for HTTP logging and OpenTelemetry spans |

### Media

Content indexing and metadata extraction for images, video, and documents.

| Package | Description |
|---------|-------------|
| [Headless.Media.Indexing.Abstractions](src/Headless.Media.Indexing.Abstractions/README.md) | Media indexing interfaces |
| [Headless.Media.Indexing](src/Headless.Media.Indexing/README.md) | Media indexing implementation |

### Messaging

Distributed message bus with a transactional outbox, retries, delayed delivery, and type-safe consumers. Seven transports and three storage backends.

| Package | Description |
|---------|-------------|
| [Headless.Messaging.Abstractions](src/Headless.Messaging.Abstractions/README.md) | Core messaging interfaces and contracts |
| [Headless.Messaging.Bus.Abstractions](src/Headless.Messaging.Bus.Abstractions/README.md) | Broadcast (pub/sub) publisher contracts |
| [Headless.Messaging.Queue.Abstractions](src/Headless.Messaging.Queue.Abstractions/README.md) | Point-to-point queue publisher and request client contracts |
| [Headless.Messaging](src/Headless.Messaging/README.md) | Runtime engine: outbox, retries, delayed delivery, consumer orchestration |
| [Headless.Messaging.SourceGenerator](src/Headless.Messaging.SourceGenerator/README.md) | Compile-time registration and typed dispatch for `[BusConsumer]` and `[QueueConsumer]` classes |
| [Headless.Messaging.ClaimCheck](src/Headless.Messaging.ClaimCheck/README.md) | Stores message bodies over a lane's threshold in blob storage and sends only a reference |
| [Headless.Messaging.Dashboard](src/Headless.Messaging.Dashboard/README.md) | The Messaging module of the dashboard: messages of every outbox, failures, and commands |
| [Headless.Dashboard.Consul](src/Headless.Dashboard.Consul/README.md) | Consul node discovery and self-registration for the dashboard |
| [Headless.Dashboard.Coordination](src/Headless.Dashboard.Coordination/README.md) | Coordination membership node discovery for the dashboard |
| [Headless.Dashboard.K8s](src/Headless.Dashboard.K8s/README.md) | Kubernetes node auto-discovery for the dashboard |
| [Headless.Messaging.Testing](src/Headless.Messaging.Testing/README.md) | In-process test harness for asserting on published/consumed/faulted messages |

**Transports:**

| Package | Description |
|---------|-------------|
| [Headless.Messaging.RabbitMq](src/Headless.Messaging.RabbitMq/README.md) | RabbitMQ (AMQP) |
| [Headless.Messaging.Kafka](src/Headless.Messaging.Kafka/README.md) | Apache Kafka |
| [Headless.Messaging.Aws](src/Headless.Messaging.Aws/README.md) | AWS SQS + SNS |
| [Headless.Messaging.AzureServiceBus](src/Headless.Messaging.AzureServiceBus/README.md) | Azure Service Bus |
| [Headless.Messaging.Nats](src/Headless.Messaging.Nats/README.md) | NATS with JetStream |
| [Headless.Messaging.Redis](src/Headless.Messaging.Redis/README.md) | Redis Streams for both the Bus and Queue lanes |
| [Headless.Messaging.InMemory](src/Headless.Messaging.InMemory/README.md) | In-memory (dev/testing) |

**Storage backends:**

| Package | Description |
|---------|-------------|
| [Headless.Messaging.Storage.PostgreSql](src/Headless.Messaging.Storage.PostgreSql/README.md) | PostgreSQL message persistence |
| [Headless.Messaging.Storage.PostgreSql.EntityFramework](src/Headless.Messaging.Storage.PostgreSql.EntityFramework/README.md) | Binds PostgreSQL message persistence to an EF Core context and transactional outbox |
| [Headless.Messaging.Storage.SqlServer](src/Headless.Messaging.Storage.SqlServer/README.md) | SQL Server message persistence |
| [Headless.Messaging.Storage.SqlServer.EntityFramework](src/Headless.Messaging.Storage.SqlServer.EntityFramework/README.md) | Binds SQL Server message persistence to an EF Core context and transactional outbox |
| [Headless.Messaging.Storage.InMemory](src/Headless.Messaging.Storage.InMemory/README.md) | Ephemeral storage (dev/testing) |

### Jobs

Distributed background job scheduling with cron expressions, delayed execution, a monitoring dashboard, and OpenTelemetry observability. Job registration is source-generated at compile time.

| Package | Description |
|---------|-------------|
| [Headless.Jobs.Abstractions](src/Headless.Jobs.Abstractions/README.md) | Job scheduling interfaces |
| [Headless.Jobs](src/Headless.Jobs/README.md) | Job engine: cron, delays, retries, monitoring |
| [Headless.Jobs.SourceGenerator](src/Headless.Jobs.SourceGenerator/README.md) | Compile-time code generation for `[Job]`-marked job classes |
| [Headless.Jobs.Dashboard](src/Headless.Jobs.Dashboard/README.md) | Jobs module of the Headless dashboard |
| [Headless.Jobs.EntityFramework](src/Headless.Jobs.EntityFramework/README.md) | EF Core job state persistence; uses optional `Headless.Caching.ICache` for cron-expression caching |
| [Headless.Jobs.EntityFramework.PostgreSql](src/Headless.Jobs.EntityFramework.PostgreSql/README.md) | PostgreSQL atomic claims with `FOR UPDATE SKIP LOCKED` |
| [Headless.Jobs.EntityFramework.SqlServer](src/Headless.Jobs.EntityFramework.SqlServer/README.md) | SQL Server atomic claims with `UPDLOCK`, `READPAST`, and `ROWLOCK` |
| [Headless.Jobs.Testing](src/Headless.Jobs.Testing/README.md) | In-process workflow test harness with controllable clock, step stubs, and invocation counts |

### Reliability

The failure policy model that Messaging and Jobs share.

| Package | Description |
|---------|-------------|
| [Headless.Reliability.Abstractions](src/Headless.Reliability.Abstractions/README.md) | `FailurePolicy`: immediate and delayed retries with capped exponential backoff, and fail rules that end a failure at once |

### OpenAPI

Specification generation and interactive documentation UIs.

| Package | Description |
|---------|-------------|
| [Headless.OpenApi](src/Headless.OpenApi/README.md) | Headless transformers for ASP.NET Core OpenAPI documents |
| [Headless.OpenApi.Scalar](src/Headless.OpenApi.Scalar/README.md) | Scalar API documentation |

### ORM

Database access for Entity Framework Core and Couchbase — conventions, seed data, soft deletes, and multi-tenancy support.

| Package | Description |
|---------|-------------|
| [Headless.EntityFramework](src/Headless.EntityFramework/README.md) | Entity Framework Core utilities |
| [Headless.EntityFramework.Primitives](src/Headless.EntityFramework.Primitives/README.md) | Provider-neutral EF converters, primitive mappings, and query helpers without `HeadlessDbContext` |
| [Headless.EntityFramework.PostgreSql](src/Headless.EntityFramework.PostgreSql/README.md) | PostgreSQL row-lock queries (`FOR UPDATE`, `FOR SHARE`, skip locked, no wait) for any EF Core context |
| [Headless.EntityFramework.SqlServer](src/Headless.EntityFramework.SqlServer/README.md) | SQL Server row-lock queries (`UPDLOCK`, skip locked, no wait) for any EF Core context |
| [Headless.EntityFramework.Messaging](src/Headless.EntityFramework.Messaging/README.md) | EF Core outbox dispatcher — atomic integration-event writes on save |
| [Headless.Couchbase](src/Headless.Couchbase/README.md) | Couchbase data-access utilities |

### Payments

Payment gateway integrations for the MENA region: cash-in (collection) and cash-out (disbursement) through Paymob.

| Package | Description |
|---------|-------------|
| [Headless.Payments.Paymob](src/Headless.Payments.Paymob/README.md) | Paymob service layer over cash-in and cash-out |
| [Headless.Payments.Paymob.CashIn](src/Headless.Payments.Paymob.CashIn/README.md) | Paymob cash-in payments |
| [Headless.Payments.Paymob.CashOut](src/Headless.Payments.Paymob.CashOut/README.md) | Paymob cash-out payments |

### Permissions

Database-backed permission system. Define permissions as code, store assignments in your database, and query access control at runtime.

| Package | Description |
|---------|-------------|
| [Headless.Permissions.Abstractions](src/Headless.Permissions.Abstractions/README.md) | Permission system interfaces |
| [Headless.Permissions](src/Headless.Permissions/README.md) | Permission system implementation |
| [Headless.Permissions.Testing](src/Headless.Permissions.Testing/README.md) | Test-only always-allow permission and authorization doubles, an assertion that every endpoint declares a permission, and bulk grant seeding |
| [Headless.Permissions.Storage.EntityFramework](src/Headless.Permissions.Storage.EntityFramework/README.md) | EF Core permission storage |
| [Headless.Permissions.Storage.PostgreSql](src/Headless.Permissions.Storage.PostgreSql/README.md) | PostgreSQL raw-DDL permission storage |
| [Headless.Permissions.Storage.SqlServer](src/Headless.Permissions.Storage.SqlServer/README.md) | SQL Server raw-DDL permission storage |

### Push Notifications

Firebase Cloud Messaging, Apple Push Notification service, and standard Web Push (VAPID) behind a clean abstraction, with a dev provider that captures notifications instead of sending them.

| Package | Description |
|---------|-------------|
| [Headless.PushNotifications.Abstractions](src/Headless.PushNotifications.Abstractions/README.md) | Push notification interfaces |
| [Headless.PushNotifications.Apns](src/Headless.PushNotifications.Apns/README.md) | Apple Push Notification service (APNs) |
| [Headless.PushNotifications](src/Headless.PushNotifications/README.md) | Unified setup builder for composing named push-notification services |
| [Headless.PushNotifications.Dev](src/Headless.PushNotifications.Dev/README.md) | Development push provider |
| [Headless.PushNotifications.Firebase](src/Headless.PushNotifications.Firebase/README.md) | Firebase Cloud Messaging |
| [Headless.PushNotifications.WebPush](src/Headless.PushNotifications.WebPush/README.md) | Standard Web Push (VAPID / RFC 8291) |

### Notifications

At-most-once notification dispatch layer over Email, SMS, and Push with a fenced send ledger, outbox fan-out, channel preferences, abandonment sweep, delivery-status webhooks, and ledger inspection.

| Package | Description |
|---------|-------------|
| [Headless.Notifications.Abstractions](src/Headless.Notifications.Abstractions/README.md) | Notification dispatch, policy, rendering, callback, and inspection contracts |
| [Headless.Notifications](src/Headless.Notifications/README.md) | Core runtime, Messaging or Jobs delivery, Jobs sweep, built-in channel senders, and relational store |
| [Headless.Notifications.InMemory](src/Headless.Notifications.InMemory/README.md) | In-memory send-ledger provider for development and tests |
| [Headless.Notifications.PostgreSql](src/Headless.Notifications.PostgreSql/README.md) | PostgreSQL send-ledger provider |
| [Headless.Notifications.SqlServer](src/Headless.Notifications.SqlServer/README.md) | SQL Server send-ledger provider |
| [Headless.Notifications.AspNetCore](src/Headless.Notifications.AspNetCore/README.md) | Minimal API and MVC delivery-status webhook helpers |
| [Headless.Notifications.Dashboard](src/Headless.Notifications.Dashboard/README.md) | Notifications module of the Headless dashboard: a read-only view of the notification send ledger and per-status counts |
| [Headless.Notifications.Testing](src/Headless.Notifications.Testing/README.md) | Notification dispatch test harness and ledger assertions |

### Distributed Locking

Coordinate access to shared resources across distributed services.

| Package | Description |
|---------|-------------|
| [Headless.DistributedLocks.Abstractions](src/Headless.DistributedLocks.Abstractions/README.md) | Distributed locking interfaces |
| [Headless.DistributedLocks](src/Headless.DistributedLocks/README.md) | Distributed locking implementation |
| [Headless.DistributedLocks.Database](src/Headless.DistributedLocks.Database/README.md) | Shared relational substrate for database lock providers |
| [Headless.DistributedLocks.InMemory](src/Headless.DistributedLocks.InMemory/README.md) | In-process locking |
| [Headless.DistributedLocks.Messaging](src/Headless.DistributedLocks.Messaging/README.md) | Push lock-release wake-ups to every host over the messaging bus |
| [Headless.DistributedLocks.PostgreSql](src/Headless.DistributedLocks.PostgreSql/README.md) | PostgreSQL advisory-lock locking |
| [Headless.DistributedLocks.Redis](src/Headless.DistributedLocks.Redis/README.md) | Redis-based locking |
| [Headless.DistributedLocks.SqlServer](src/Headless.DistributedLocks.SqlServer/README.md) | SQL Server application-lock locking |

### Rate Limiting

Exact attempt quotas per phone number, email address, IP address, or card, shared by every replica.

| Package | Description |
|---------|-------------|
| [Headless.RateLimiting](src/Headless.RateLimiting/README.md) | Fixed windows and rolling lockouts over `ICache` with pseudonymised subject keys |
| [Headless.RateLimiting.Dashboard](src/Headless.RateLimiting.Dashboard/README.md) | Rate limits module of the Headless dashboard: look up a subject's attempts and reset a lockout |

### Coordination

Cluster membership and liveness tracking. Know which nodes are alive across a distributed deployment.

| Package | Description |
|---------|-------------|
| [Headless.Coordination.Abstractions](src/Headless.Coordination.Abstractions/README.md) | Membership, liveness, and lifecycle contracts |
| [Headless.Coordination](src/Headless.Coordination/README.md) | Provider-agnostic membership engine |
| [Headless.Coordination.Sql](src/Headless.Coordination.Sql/README.md) | Shared relational substrate for SQL coordination providers |
| [Headless.Coordination.PostgreSql](src/Headless.Coordination.PostgreSql/README.md) | PostgreSQL membership with server-clock liveness |
| [Headless.Coordination.Redis](src/Headless.Coordination.Redis/README.md) | Redis membership via Lua scripts and server time |
| [Headless.Coordination.SqlServer](src/Headless.Coordination.SqlServer/README.md) | SQL Server membership with guarded writes |
| [Headless.Coordination.Sqlite](src/Headless.Coordination.Sqlite/README.md) | SQLite membership for processes on one host |
| [Headless.Cluster.Dashboard](src/Headless.Cluster.Dashboard/README.md) | Cluster module of the Headless dashboard: node liveness, metadata agreement, and health checks |

### Sequences

Per-tenant consecutive numbers for receipts, invoices, and case numbers. The fast mode takes a number in its own transaction; the gap-free mode takes it inside the unit of work, so a rollback returns it.

| Package | Description |
|---------|-------------|
| [Headless.Sequences.Abstractions](src/Headless.Sequences.Abstractions/README.md) | `ISequenceGenerator`, `SequenceRange`, and the `unit.Sequences` accessor |
| [Headless.Sequences](src/Headless.Sequences/README.md) | Registration, numbering policies, and tenant key resolution |
| [Headless.Sequences.Dashboard](src/Headless.Sequences.Dashboard/README.md) | Sequences module of the Headless dashboard: a read-only view of every stored counter and its partitions |
| [Headless.Sequences.Sql](src/Headless.Sequences.Sql/README.md) | Shared relational counter store for SQL sequences providers |
| [Headless.Sequences.PostgreSql](src/Headless.Sequences.PostgreSql/README.md) | PostgreSQL counters with a single upsert-increment |
| [Headless.Sequences.SqlServer](src/Headless.Sequences.SqlServer/README.md) | SQL Server counters with a range-locked upsert |
| [Headless.Sequences.Sqlite](src/Headless.Sequences.Sqlite/README.md) | SQLite counters under the database write lock |

### Fencing

Durable, cross-process leases that fence a stale or zombie attempt's writes at the database. Hand a lease's `(resource, generation)` to any executor — in-process, a message consumer, a job, or an external process — and refuse its write once a later grant replaces it.

| Package | Description |
|---------|-------------|
| [Headless.Fencing.Abstractions](src/Headless.Fencing.Abstractions/README.md) | `IFencedLeases`, `FencedLease`, and the `unit.Leases` accessor |
| [Headless.Fencing](src/Headless.Fencing/README.md) | Registration, key resolution, and the expired-lease sweep |
| [Headless.Fencing.Sql](src/Headless.Fencing.Sql/README.md) | Shared relational lease store for SQL fencing providers |
| [Headless.Fencing.InMemory](src/Headless.Fencing.InMemory/README.md) | In-process leases for tests and single-instance hosts |
| [Headless.Fencing.PostgreSql](src/Headless.Fencing.PostgreSql/README.md) | PostgreSQL leases with a `SKIP LOCKED` sweep |
| [Headless.Fencing.SqlServer](src/Headless.Fencing.SqlServer/README.md) | SQL Server leases with a `READPAST` sweep |
| [Headless.Fencing.Sqlite](src/Headless.Fencing.Sqlite/README.md) | SQLite leases; grants commit on their own |
| [Headless.Fencing.EntityFramework](src/Headless.Fencing.EntityFramework/README.md) | EF Core mapping for a lease on an entity's own row, its descriptor, and database-clock lease queries |
| [Headless.Leases.Dashboard](src/Headless.Leases.Dashboard/README.md) | Leases module of the Headless dashboard: fenced leases by state and held distributed locks, read-only |

### Idempotency

Durable, tenant-scoped idempotent admission: admit a key once across processes and replay its stored result on retry, independent of any cache TTL on the relational providers. Each record carries its own lease and generation.

| Package | Description |
|---------|-------------|
| [Headless.Idempotency.Abstractions](src/Headless.Idempotency.Abstractions/README.md) | `IIdempotentOperations`, `IdempotentAdmission`, and the `unit.Idempotency` accessor |
| [Headless.Idempotency](src/Headless.Idempotency/README.md) | Registration, admission orchestration, and the retention purge |
| [Headless.Idempotency.Caching](src/Headless.Idempotency.Caching/README.md) | Idempotency records in a shared cache (Redis) for autonomous calls across replicas without SQL |
| [Headless.Idempotency.Dashboard](src/Headless.Idempotency.Dashboard/README.md) | Idempotency module of the Headless dashboard: the store's settings and a read-only lookup of one key |
| [Headless.Idempotency.InMemory](src/Headless.Idempotency.InMemory/README.md) | In-process idempotency records for tests and single-instance hosts |
| [Headless.Idempotency.PostgreSql](src/Headless.Idempotency.PostgreSql/README.md) | PostgreSQL idempotency records |
| [Headless.Idempotency.ResponseReplay](src/Headless.Idempotency.ResponseReplay/README.md) | Stripe-style HTTP idempotency middleware — cache and replay responses on retries |
| [Headless.Idempotency.SqlServer](src/Headless.Idempotency.SqlServer/README.md) | SQL Server idempotency records |
| [Headless.Idempotency.Sqlite](src/Headless.Idempotency.Sqlite/README.md) | SQLite idempotency records; admission commits on its own |

### Tabular Import and Export

Guarded CSV and `.xlsx` streaming readers and writers, multi-part blob exports, and a preview-then-confirm import pipeline with fenced chunked resume over Blobs, explicit `IUnitOfWork`, Jobs, and the Messaging outbox.

| Package | Description |
|---------|-------------|
| [Headless.Tabular.Abstractions](src/Headless.Tabular.Abstractions/README.md) | Zero-DB format and workbook contracts (`ITabularReader`, `ITabularWriter`, `ITabularWorkbookReader`, `IXlsxWorkbookWriter`, `ITabularExportService`, `TabularErrors`) |
| [Headless.Tabular](src/Headless.Tabular/README.md) | Zero-DB guarded CsvHelper and Sylvan `.xlsx` readers, multi-sheet workbook reader, inflated-byte zip guard, and streaming `.xlsx` table & template writers |
| [Headless.Tabular.Imports.Abstractions](src/Headless.Tabular.Imports.Abstractions/README.md) | Preview-then-confirm pipeline contracts (`ITabularImportPipeline`, `ITabularImportInspector`, `ITabularBlobExportService`, `unit.Tabular`, `TabularImportsErrors`) |
| [Headless.Tabular.Imports](src/Headless.Tabular.Imports/README.md) | Stateful preview-then-confirm import pipeline, multi-part blob export, expiry sweep, and Jobs/Outbox confirm adapters |
| [Headless.Tabular.Imports.Sql](src/Headless.Tabular.Imports.Sql/README.md) | Shared relational fenced ledger store used by PostgreSQL and SQL Server tabular import providers |
| [Headless.Tabular.Imports.InMemory](src/Headless.Tabular.Imports.InMemory/README.md) | In-process import-run ledger for tests and single-instance hosts (no SQL dependencies) |
| [Headless.Tabular.Imports.PostgreSql](src/Headless.Tabular.Imports.PostgreSql/README.md) | PostgreSQL import-run ledger with fenced row leases and atomic `unit.Tabular` checkpoints |
| [Headless.Tabular.Imports.SqlServer](src/Headless.Tabular.Imports.SqlServer/README.md) | SQL Server import-run ledger with fenced row leases and atomic `unit.Tabular` checkpoints |

### Unit of Work

Explicit unit of work: run your business work as a block of a singleton factory's `RunAsync`, which commits when the block returns. Messages published through `unit.Outbox` and durable jobs scheduled inside it commit with the transaction, dispatch after it commits, and are discarded on rollback.

| Package | Description |
|---------|-------------|
| [Headless.UnitOfWork.Abstractions](src/Headless.UnitOfWork.Abstractions/README.md) | Unit-of-work contracts: `IUnitOfWorkFactory`, `IUnitOfWork`, `IUnitOfWorkResource`, `IUnitOfWorkFeature` (zero dependencies) |
| [Headless.UnitOfWork](src/Headless.UnitOfWork/README.md) | The singleton factory, engine, and `AddUnitOfWork()` registration |
| [Headless.UnitOfWork.EntityFramework](src/Headless.UnitOfWork.EntityFramework/README.md) | EF Core provider: `RunAsync(db, ...)` / `Enlist(db, tx)` |
| [Headless.UnitOfWork.Analyzers](src/Headless.UnitOfWork.Analyzers/README.md) | Roslyn analyzers and code fixes that flag an autonomous write made while a unit of work is in scope and name the enlisted receiver (`unit.Outbox`, `unit.Jobs`), or a unit begun on a `DbContext` that may already track entities |

The raw-ADO providers (`NpgsqlConnection`, `SqlConnection`, `SqliteConnection`) ship in the matching `Headless.Sql.*` package; see [SQL](#sql).

### Serialization

One interface for JSON APIs and binary wire formats.

| Package | Description |
|---------|-------------|
| [Headless.Serializer.Abstractions](src/Headless.Serializer.Abstractions/README.md) | Serialization interfaces |
| [Headless.Serializer.Json](src/Headless.Serializer.Json/README.md) | System.Text.Json serializer |
| [Headless.Serializer.MessagePack](src/Headless.Serializer.MessagePack/README.md) | MessagePack serializer |

### Settings

Dynamic application settings stored in a database. Change configuration at runtime, with caching and change notification.

| Package | Description |
|---------|-------------|
| [Headless.Settings.Abstractions](src/Headless.Settings.Abstractions/README.md) | Dynamic settings interfaces |
| [Headless.Settings](src/Headless.Settings/README.md) | Settings management implementation |
| [Headless.Settings.Storage.EntityFramework](src/Headless.Settings.Storage.EntityFramework/README.md) | EF Core settings storage |
| [Headless.Settings.Storage.PostgreSql](src/Headless.Settings.Storage.PostgreSql/README.md) | PostgreSQL raw-DDL settings storage |
| [Headless.Settings.Storage.SqlServer](src/Headless.Settings.Storage.SqlServer/README.md) | SQL Server raw-DDL settings storage |
| [Headless.Settings.Testing](src/Headless.Settings.Testing/README.md) | Test-only in-memory settings snapshot |

### SMS

One interface with providers for major regional and global carriers.

| Package | Description |
|---------|-------------|
| [Headless.Sms.Abstractions](src/Headless.Sms.Abstractions/README.md) | SMS sending interfaces |
| [Headless.Sms](src/Headless.Sms/README.md) | SMS setup builder and provider selection |
| [Headless.Sms.Aws](src/Headless.Sms.Aws/README.md) | AWS SNS SMS provider |
| [Headless.Sms.Cequens](src/Headless.Sms.Cequens/README.md) | Cequens SMS provider |
| [Headless.Sms.Connekio](src/Headless.Sms.Connekio/README.md) | Connekio SMS provider |
| [Headless.Sms.Dev](src/Headless.Sms.Dev/README.md) | Development SMS provider |
| [Headless.Sms.Infobip](src/Headless.Sms.Infobip/README.md) | Infobip SMS provider |
| [Headless.Sms.Testing](src/Headless.Sms.Testing/README.md) | Record SMS attempts and script responses per number in tests |
| [Headless.Sms.Twilio](src/Headless.Sms.Twilio/README.md) | Twilio SMS provider |
| [Headless.Sms.VictoryLink](src/Headless.Sms.VictoryLink/README.md) | VictoryLink SMS provider |
| [Headless.Sms.Vodafone](src/Headless.Sms.Vodafone/README.md) | Vodafone SMS provider |

### SQL

Connection factories for raw SQL access when you need to drop below the ORM.

| Package | Description |
|---------|-------------|
| [Headless.Sql.Abstractions](src/Headless.Sql.Abstractions/README.md) | SQL connection interfaces |
| [Headless.Sql](src/Headless.Sql/README.md) | Default scoped ambient current-connection implementation |
| [Headless.Sql.PostgreSql](src/Headless.Sql.PostgreSql/README.md) | PostgreSQL connection factory and raw-ADO `NpgsqlConnection` unit-of-work helpers |
| [Headless.Sql.SqlServer](src/Headless.Sql.SqlServer/README.md) | SQL Server connection factory and raw-ADO `SqlConnection` unit-of-work helpers |
| [Headless.Sql.Sqlite](src/Headless.Sql.Sqlite/README.md) | SQLite connection factory and raw-ADO `SqliteConnection` unit-of-work helpers |

### Search

Arabic search keys that ignore hamza seats, tashkeel, tatweel, teh marbuta and alef maksura, and Persian or Urdu letter variants, built by one versioned rule table in both the database and C#.

| Package | Description |
|---------|-------------|
| [Headless.Search](src/Headless.Search/README.md) | The versioned Arabic search rules, `ArabicSearchNormalizer`, and `AddHeadlessSearch` |
| [Headless.Search.PostgreSql](src/Headless.Search.PostgreSql/README.md) | The immutable `ar_norm_v1` function as a schema-runner step, with no EF Core dependency |
| [Headless.Search.PostgreSql.EntityFramework](src/Headless.Search.PostgreSql.EntityFramework/README.md) | EF Core helpers for stored, trigram-indexed search keys and the query function |

### Testing

Base classes, builders, fixtures, and Testcontainers integration for real-database integration tests.

| Package | Description |
|---------|-------------|
| [Headless.Testing](src/Headless.Testing/README.md) | Testing utilities and base classes |
| [Headless.Testing.Database](src/Headless.Testing.Database/README.md) | Fast first-party database resetter for PostgreSQL, SQL Server, and SQLite |
| [Headless.Testing.AspNetCore](src/Headless.Testing.AspNetCore/README.md) | ASP.NET Core integration-test server with time control and DB reset |
| [Headless.Testing.Testcontainers](src/Headless.Testing.Testcontainers/README.md) | Testcontainers fixtures |
| [Headless.EntityFramework.Testing](src/Headless.EntityFramework.Testing/README.md) | Tenant-isolation assertions for EF Core: cross-tenant reads empty, cross-tenant writes refused |

### TUS (Resumable Uploads)

[TUS protocol](https://tus.io) support for resumable file uploads: upload endpoints that isolate each upload by owner and tenant, validate it, and give the application the finished file it asks for, with Azure Blob Storage, S3-compatible storage (Cloudflare R2, Amazon S3, MinIO), and distributed locking.

| Package | Description |
|---------|-------------|
| [Headless.Tus](src/Headless.Tus/README.md) | TUS registration and upload endpoints: isolation, validation, finished-upload lookup, CORS defaults, expired-upload cleanup |
| [Headless.Tus.Azure](src/Headless.Tus.Azure/README.md) | Azure Blob TUS store |
| [Headless.Tus.CloudflareR2](src/Headless.Tus.CloudflareR2/README.md) | Cloudflare R2 TUS store (self-contained R2 client over `Headless.Tus.S3`) |
| [Headless.Tus.S3](src/Headless.Tus.S3/README.md) | Cloudflare R2, Amazon S3, and S3-compatible TUS store |
| [Headless.Tus.FileSystem](src/Headless.Tus.FileSystem/README.md) | Local or mounted folder TUS store |
| [Headless.Tus.DistributedLocks](src/Headless.Tus.DistributedLocks/README.md) | TUS file locking |

### Utilities

Cross-cutting utilities that belong to no single domain.

| Package | Description |
|---------|-------------|
| [Headless.Dashboard](src/Headless.Dashboard/README.md) | Operations dashboard shell for feature modules, and authentication primitives for dashboards a host writes |
| [Headless.DevInbox.Dashboard](src/Headless.DevInbox.Dashboard/README.md) | The Dev inbox module of the dashboard: emails, SMS, and push notifications a Development host captured |
| [Headless.Docs](src/Headless.Docs/README.md) | The framework guides as files in a package, for a coding agent to read offline |
| [Headless.FluentValidation](src/Headless.FluentValidation/README.md) | FluentValidation extensions |
| [Headless.Generator.Primitives](src/Headless.Generator.Primitives/README.md) | Primitive types source generator |
| [Headless.Generator.Primitives.Abstractions](src/Headless.Generator.Primitives.Abstractions/README.md) | Generator abstractions |
| [Headless.Generator.Resources](src/Headless.Generator.Resources/README.md) | JSON-first localized errors, messages, and text catalog source generator |
| [Headless.Hosting](src/Headless.Hosting/README.md) | .NET hosting utilities |
| [Headless.Http.Resilience](src/Headless.Http.Resilience/README.md) | Declared side-effect classes for outbound HTTP calls |
| [Headless.NetTopologySuite](src/Headless.NetTopologySuite/README.md) | Geospatial utilities |
| [Headless.PhoneNumbers](src/Headless.PhoneNumbers/README.md) | Phone number formatting, normalization, and validation (libphonenumber) |
| [Headless.Primitives](src/Headless.Primitives/README.md) | Value objects, result pattern, paging models, and domain primitives |
| [Headless.Redis](src/Headless.Redis/README.md) | Redis utilities |
| [Headless.Sitemaps](src/Headless.Sitemaps/README.md) | XML sitemap generation |
| [Headless.Slugs](src/Headless.Slugs/README.md) | URL slug generation |
| [Headless.Urls](src/Headless.Urls/README.md) | Fluent URL builder and parser |

</details>

The canonical package list lives in [`eng/expected-packages.txt`](eng/expected-packages.txt), one ID per packable project.

## Contributing

Issues, feature requests, and pull requests are welcome. Read the package's canonical [`docs/llms/`](docs/llms/) domain guide before changing public behavior; the package README links to that guide.
