<p align="center">
  <img src="assets/banner.svg" alt=".NET Headless Framework" width="100%">
</p>

<div dir="rtl" align="right">

# .NET Headless Framework

</div>

<div align="center" dir="rtl">

**Infrastructure جاهزة للـ production لخدمات .NET، من غير ما framework يفرض عليك شكل تطبيقك.**

[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)](https://dotnet.microsoft.com)
[![NuGet](https://img.shields.io/nuget/v/Headless.Extensions?label=nuget)](https://www.nuget.org/packages?q=Headless.)
[![GitHub Stars](https://img.shields.io/github/stars/xshaheen/headless-framework?style=social)](https://github.com/xshaheen/headless-framework)
[![English](https://img.shields.io/badge/lang-English-2563EB?style=flat-square)](README.md)

267 package &bull; نفس الـ setup في كل حتة &bull; بدّل أي provider بسطر واحد

[ليه Headless](#ليه-headless) &bull; [ابدأ في 60 ثانية](#ابدأ-في-60-ثانية) &bull; [Setup واحد لكل المجالات](#setup-واحد-لكل-المجالات) &bull; [إيه اللي في الصندوق](#إيه-اللي-في-الصندوق) &bull; [فهرس الحزم](#فهرس-الحزم)

</div>

---

<div dir="rtl" align="right">

## ليه Headless

أي backend service محتاجة نفس العشرين حاجة: cache، وblob storage، وbackground jobs، وmessage bus، وdistributed locks، وfeature flags، وdynamic settings، وaudit log، وemails، وSMS. وقدامك 3 اختيارات معروفة، وكل واحد فيهم بيكلّفك حاجة.

- **تكتبها بنفسك.** هتكتب الـ outbox، والـ query اللي بتعمل claim للـ job، وتجديد الـ lock، كله بإيدك. ودي بالظبط الحاجات اللي بتقع الساعة 3 الفجر.
- **تلزّق عشرين library مع بعض.** StackExchange.Redis و Hangfire و MassTransit و Azure SDKs: كل واحدة ليها setup بشكل مختلف، وفهم مختلف لمعنى "connection"، ورأي خاص في الـ DI container بتاعك.
- **تاخد framework تطبيق كامل.** هتاخد كل حاجة مرة واحدة، ومعاها base classes لازم ترث منها، وmodule system لازم تمشي عليه، وطريق خروج محدش عايز يمشي فيه.

Headless هو الاختيار الرابع. كل feature بتيجي كـ package صغيرة فيها الـ abstractions بس، ومعاها packages للـ providers إنت اللي تختار منها في الـ composition root. كودك بيشوف `ICache`، مش Redis. وكل الـ features ليها نفس شكل الـ setup، يعني لما تتعلم الـ caching تبقى اتعلمت الـ blob storage. مفيش حاجة بترث من حاجة، ومفيش حاجة بتشتغل من غير ما تسجّلها إنت.

### إيه اللي بتكسبه

**تبدّل الـ provider بسطر واحد.** شغّل in-memory في الـ tests، وRedis في الـ production، ومتغيّرش أي حاجة تانية.

</div>

```csharp
// Composition root. This is the only file that names a provider.
builder.Services.AddHeadlessCaching(setup => setup.UseInMemory()); // dev and tests
builder.Services.AddHeadlessCaching(setup => setup.UseRedis(...)); // production
```

<div dir="rtl" align="right">

أي service أو repository أو handler بياخد `ICache` مش هيتأثر بالتعديل دا. ونفس الكلام على `IBlobStorage` بين S3 و Azure و Cloudflare R2 و FileSystem و Redis و SFTP، وعلى `IEmailSender` بين SES و Azure Communication Services و SMTP، وعلى الـ messaging بين 7 transports.

**هتركّب 3 packages، مش 267.** الفهرس كبير عشان عدد الـ providers كبير. الخدمة اللي محتاجة caching بتركّب `Headless.Caching.Abstractions` و `Headless.Caching` وprovider واحد. والـ libraries بتاعة الـ domain والـ application بتعتمد على الـ Abstractions package لوحدها: `Headless.Caching.Abstractions` بتجرّ وراها package-ين بس، ومفيش فيهم أي dependency خارجية: `Headless.Checks` و `Headless.Primitives`.

**الـ tests مش محتاجة Docker عشان تبقى سريعة.** الـ caching والـ distributed locks والـ messaging فيهم in-memory providers؛ والـ emails والـ SMS والـ push notifications فيهم dev providers مش بتبعت حاجة؛ والـ blob storage بيشتغل على الـ file system المحلي. يعني الـ unit tests بتجرّب نفس الـ contract الحقيقي من غير containers. ولما تحتاج الـ backend الحقيقي، `Headless.Testing.Testcontainers` بتجهّزلك الـ fixtures. الـ repo نفسه ماشي على التقسيمة دي: 123 مشروع unit tests و 63 مشروع integration tests.

**الحاجات الصعبة متكتوبة خلاص.** الـ background jobs بتعمل claim للشغل بشكل atomic عن طريق `FOR UPDATE SKIP LOCKED` في PostgreSQL و `UPDLOCK, READPAST, ROWLOCK` في SQL Server. والـ messaging بتكتب في transactional outbox جوه نفس الـ save بتاع EF Core. والـ distributed locks بتستخدم advisory locks في PostgreSQL و application locks في SQL Server، مش `SET NX` مرتجل. والـ node membership بتقرا الـ liveness من ساعة الـ server، مش من ساعة الـ node نفسها. كل نقطة من دول مكان بتضيع فيه messages أو بيتنفّذ فيه job مرتين بسبب implementation شكله سليم وهو مش سليم.

**Dashboards جايين معاه.** `Headless.Dashboard` بيعرض الـ feature modules تحت base path واحد، بـ sign-in واحد وlive updates بتوصل لكل الـ nodes. و `Headless.Jobs.Dashboard` بيضيف له الـ Jobs module، تتابع بيه الـ runs والـ failures متجمعة حسب السبب والـ cron schedules، و `Headless.Messaging.Dashboard` بيضيف الـ Messaging module، للـ messages من كل outbox والـ failures متجمعة حسب السبب، والـ nodes اللي بتتكشف عن طريق Kubernetes أو Consul. و `Headless.Cluster.Dashboard` بيضيف الـ Cluster module، تشوف بيه حالة الـ nodes والـ metadata اللي مختلفة بينهم، والـ health checks بتاعة الـ host وتعمل لها probe وقت ما تحب. و `Headless.Leases.Dashboard` بيضيف الـ Leases module، تشوف بيه الـ fenced leases بكل حالاتها والـ distributed locks اللي ماسكينها دلوقتي، من غير ما تغيّر فيهم حاجة.

**توثيق مظبوط لوكلاء الـ AI.** [`docs/llms/`](docs/llms/) فيه docs لكل domain، متكتوبة عشان الـ agents تجيبها وقت الحاجة. شوف [استخدام Headless مع وكلاء الـ AI](#استخدام-headless-مع-وكلاء-الـ-ai).

### إمتى متستخدمهوش

Headless مش template لتطبيق ولا starter kit. مش هيديك scaffolding، ولا admin UI، ولا CRUD generator، ولا رأي في الـ architecture بتاعتك. لو عايز platform كاملة ترصّلك التطبيق من أوله لآخره، ABP أو Orchard Core أنسب.

وكمان مش بيفرض عليك حصرية. كمّل على MassTransit وضيف `Headless.Caching` بس. كمّل على Hangfire وضيف `Headless.Blobs` بس. كل family بتقف لوحدها.

## ابدأ في 60 ثانية

### شغّل API host

</div>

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

<div dir="rtl" align="right">

### ضيف Cache

الكود اللي بيستخدم الـ cache بس بيعتمد على `Headless.Caching.Abstractions`. أما الـ host اللي بيشغّل الخدمة فبيضيف package الـ runtime وprovider واحد.

</div>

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

<div dir="rtl" align="right">

وعشان تنقل على Redis، ركّب package الـ provider وغيّر سطر الـ setup. الكود اللي بيعتمد على `ICache` مش هيتغيّر.

</div>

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

<div dir="rtl" align="right">

### ضيف Blob Storage

استخدم الـ named stores لما التطبيق يحتاج أكتر من backend للتخزين، أو أكتر من instance من نفس الـ backend.

</div>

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

<div dir="rtl" align="right">

### خطوات أبعد

[`docs/llms/index.md`](docs/llms/index.md) بيوجّه كل task للـ domain guide اللي بتملك الـ setup والـ runtime behavior وحدود الـ provider بتوعها. وفي [`demo/`](demo/) أمثلة تقدر تشغّلها.

## Setup واحد لكل المجالات

شكل الـ setup واحد في كل حتة. اتعلمه مرة واحدة.

</div>

```csharp
services.AddHeadless<Feature>(setup => setup.Use<Provider>(options => { ... }));
```

<div dir="rtl" align="right">

| الـ Feature | نقطة الدخول | الـ Providers المتاحة |
|------------|------------|---------------------|
| Caching | `AddHeadlessCaching` | `UseInMemory`، `UseRedis`، `UseHybrid` (L1+L2، مع `UseRedisBackplane` أو `UseMessagingBackplane` أو `UseSingleInstanceBackplane`) |
| Blob storage | `AddHeadlessBlobs` | `UseS3`، `UseS3Compatible`، `UseAzure`، `UseCloudflareR2`، `UseFileSystem`، `UseRedis`، `UseSsh` (تقدر تضيف `AddS3BucketProvisioner` مع S3 وR2) |
| Resumable uploads (TUS) | `AddHeadlessTus` | `UseAzure`، `UseCloudflareR2`، `UseS3`، `UseFileSystem`، `UseStore` (لأي `ITusStore` تاني) |
| Emails | `AddHeadlessEmails` | `UseAwsSes`، `UseAzure`، `UseMailkit`، `UseResend`، `UseDevelopment`، `UseNoop` |
| SMS | `AddHeadlessSms` | `UseTwilio`، `UseAwsSns`، `UseInfobip`، `UseCequens`، `UseConnekio`، `UseVictoryLink`، `UseVodafone`، `UseDevelopment` |
| Push notifications | `AddHeadlessPushNotifications` | `UseFirebase`، `UseApns`، `UseWebPush`، `UseDevelopment`، `UseNoop` |
| Notifications | `AddHeadlessNotifications` | `UsePostgreSql`، `UseSqlServer`، `UseInMemory`، ومعاهم `UseMessagingDelivery` أو `UseJobsDelivery` |
| Distributed locks | `AddHeadlessDistributedLocks` | `UseInMemory`، `UseRedis`، `UsePostgreSql`، `UseSqlServer` (أو للـ `unit.TransactionLocks` لوحده: `AddHeadlessPostgreSqlTransactionLocks`، `AddHeadlessSqlServerTransactionLocks`) |
| Node membership | `AddHeadlessCoordination` | `UseRedis`، `UsePostgreSql`، `UseSqlServer` |
| Sequences | `AddHeadlessSequences` | `UsePostgreSql`، `UseSqlServer` |
| Arabic search | `AddHeadlessSearch` | `UsePostgreSql` |
| Fencing (durable leases) | `AddHeadlessFencing` | `UsePostgreSql`، `UseSqlServer`، `UseInMemory` |
| Idempotency | `AddHeadlessIdempotency` | `UsePostgreSql`، `UseSqlServer`، `UseInMemory`، `UseCache` |
| Tabular formats & workbooks | `AddHeadlessTabular` | CSV و`.xlsx` وmulti-sheet workbooks وtemplates من غير database |
| Tabular import pipeline | `AddHeadlessTabularImports` | `UsePostgreSql`، `UseSqlServer`، `UseInMemory` (+ `UseJobsConfirm` و`UseOutboxConfirm`) |
| Feature flags | `AddHeadlessFeatures` | `UseEntityFramework<TContext>`، `UsePostgreSql`، `UseSqlServer` |
| Field encryption | `AddHeadlessEncryption` | Key store: `UsePostgreSql`، `UseSqlServer`. Key-encryption key: `UseLocalKey`، `UseAzureKeyVault`، `UseAzureKeyVaultAesKey` |
| Dynamic settings | `AddHeadlessSettings` | `UseEntityFramework<TContext>`، `UsePostgreSql`، `UseSqlServer` |
| Permissions | `AddHeadlessPermissions` | `UseEntityFramework<TContext>`، `UsePostgreSql`، `UseSqlServer` |
| Audit log | `AddHeadlessAuditLog` | `UsePostgreSqlEntityFramework<TContext>`، `UseSqlServerEntityFramework<TContext>`، `UseEntityFramework<TContext>`، `UsePostgreSql`، `UseSqlServer` |
| CAPTCHA | `AddHeadlessCaptcha` | `UseReCaptchaV2`، `UseReCaptchaV3`، `UseTurnstile` |
| Messaging | `AddHeadlessMessaging` | Transport: `UseRabbitMq`، `UseKafka`، `UseAws`، `UseAzureServiceBus`، `UseNats`، `UseRedis`، `UseInMemory`. Named transport: `AddTransport(name)` مع `UseRabbitMq` أو `UseInMemory`. Storage: `UsePostgreSql`، `UseSqlServer`، `UseInMemoryStorage`. Claim check: `UseClaimCheck` |
| Background jobs | `AddHeadlessJobs` | `UsePostgreSql<TContext>` أو `UseSqlServer<TContext>` أو `UseEntityFramework` مع `UsePortableClaims(dialect)` |

وقاعدتين بتيجوا مع الشكل دا:

- **الـ setup صريح.** الخدمة بتسجّل الـ features والـ providers اللي بتستخدمها بس. مفيش package بتسجّل نفسها، ومفيش واحدة بتعمل scan للـ assemblies بتاعتك من ورا ظهرك.
- **الـ named instances جاهزة.** لما الخدمة تتعامل مع cache-ين، أو 3 blob stores، أو SMS senders مختلفين، `AddNamed` بتدي لكل واحد key بدل ما تضطر تعمل container تاني.

## إيه اللي في الصندوق

| المجال | إيه اللي بتاخده |
|-------|-----------------|
| **API host** | Setup بسطر واحد عن طريق `AddHeadless()`: Problem Details، وOpenTelemetry، وOpenAPI، وhealth checks، وcompression، وforwarded headers، وHSTS، وvalidation وقت الـ startup. وتكامل مع Minimal API و MVC، وfilters للـ FluentValidation، وHTTP idempotency بأسلوب Stripe. |
| **Data** | Conventions للـ EF Core، وglobal filters، وsoft deletes، وbase types للـ DDD، وseed data. وconnection factories خام لـ PostgreSQL و SQL Server و SQLite. وCouchbase. ودعم geospatial عن طريق NetTopologySuite. |
| **State & storage** | Caching (memory، وRedis، وhybrid L1/L2، وtagging، وحماية من الـ stampede). وblob storage على 6 backends. وdynamic settings وfeature flags وpermissions وaudit log، كل واحدة بـ 3 storage providers. |
| **Distributed runtime** | Messaging بـ transactional outbox وretries وdelayed delivery فوق 7 transports. وbackground jobs بـ cron وretries وregistration بيتولّد وقت الـ compile. وdistributed locks، وfenced leases بترفض الـ write بتاع holder قديم، وidempotent admission دائم بيرجّع الـ result المتخزّن عند الـ retry. وattempt limiting لـ OTP وreset الـ password والـ PIN. وnode membership وliveness. وunit of work صريح بيعمل commit لرسايل الـ outbox والـ durable jobs مع الـ transaction ويبعتهم بعد الـ commit. |
| **Integrations** | Emails، وSMS، وpush notifications، وCAPTCHA، وimage processing، واستخراج نصوص من الـ media، ومدفوعات Paymob، وresumable uploads عن طريق TUS، وsitemaps، وslugs، وبناء الـ URLs. |
| **Multi-tenancy** | الـ tenant context بيسري في الـ HTTP resolution، وفي الـ query filters بتاعة EF Core، وفي cache الـ permissions، وفي headers الـ messaging، ومعاه tenant catalog اختياري. |
| **Testing** | Base classes للـ xUnit v3، وbuilders بـ Bogus، وfixtures فوق `WebApplicationFactory` مع reset للـ database، وfixtures للـ Testcontainers، وtest harness للـ messaging بيتحقق من الـ published والـ consumed والـ faulted. |

## شكل الـ Packages

معظم الـ families ماشية بنفس التقسيمة:

</div>

```text
Headless.<Feature>.Abstractions  -> contracts your application code depends on
Headless.<Feature>.Core          -> provider-agnostic runtime and setup builder
Headless.<Feature>.<Provider>    -> concrete backend integration
Headless.<Feature>.Testing       -> test helpers, where the domain has them
```

<div dir="rtl" align="right">

خلّي الـ libraries بتاعة الـ domain والـ application تعتمد على الـ Abstractions package لوحدها. وضيف الـ root package بتاعة الـ feature وpackage الـ provider في الـ composition root بتاع الـ host. التقسيمة دي هي اللي بتمنع أنواع الـ provider إنها تتسرّب لكود الـ business.

## ملاحظات مهمة للـ Production

الجاهزية للـ production قرار composition، مش switch عام بتفتحه.

- أي state لازم تعيش بعد restart، استخدم لها durable provider.
- الـ in-memory والـ dev providers للتطوير والـ tests والـ demos المعزولة.
- استخدم named instances لو الخدمة بتتعامل مع أكتر من store أو أكتر من sender.
- خلّي الـ configuration بتاعة الـ provider في الـ composition root، ومتسرّبش أنواعه لكود الـ business، إلا لو الـ option بيعرض نوع من الـ SDK عن قصد.
- اقرا domain guide المناسبة في [`docs/llms/`](docs/llms/) عشان الـ setup والـ runtime effects وحدود الـ provider. الـ package READMEs مداخل قصيرة على NuGet وبتوصّل للـ guide الأساسية.
- اختبر بنفس مجموعة الـ providers اللي هتشغّلها في الـ production، طول ما السلوك بيعتمد على الـ storage أو الـ transactions أو الـ locks أو الـ ordering أو تسليم الـ broker أو خصائص خدمة cloud.

## الإصدارات والتوافق

الـ packages منشورة على nuget.org عند `0.4.x`. الـ framework لسه قبل 1.0، والمشروع greenfield: الـ breaking changes بتنزل لما تحسّن الصحة أو الـ API بشكل جوهري، بدل ما نراكم طبقات توافق. ثبّت الـ versions بتاعتك واقرا الـ release notes قبل أي upgrade.

- الـ packages بتستهدف `net11.0`، فالـ application اللي بتستخدمها لازم تستهدف `net11.0` وتتبني بالـ .NET 11 SDK أو Visual Studio 2026 18.12 أو أحدث. وpackages الـ source generators والـ analyzers بتستهدف `netstandard2.0` ومحتاجة الـ compiler اللي بييجي مع الأدوات دي.
- الـ repo بيثبّت version الـ .NET SDK في [`global.json`](global.json).
- الـ release notes بتتنشر عن طريق [GitHub releases](https://github.com/xshaheen/headless-framework/releases).

وركّز بالذات على الـ release notes اللي بتخص الـ configuration APIs، وsetup الـ providers، وschema الـ storage، وسلوك الـ retry، والكود المتولّد.

## استخدام Headless مع وكلاء الـ AI

ضيف المقطع دا في root `AGENTS.md` أو `CLAUDE.md` اللي الـ coding agent بيحمّله:

</div>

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

<div dir="rtl" align="right">

المقطع المنسوخ صغير لأنه router بس. ومقطع واحد بيغطي عيلة Headless كلها: الـ index فيه links للـ domain guides تحت [`docs/llms/`](docs/llms/)، ولـ [build SDK guide](https://github.com/xshaheen/headless-sdk/blob/main/docs/llms/index.md)، وللـ docs اللي الـ web packages شايلاها معاها.

## توسيع Headless

packages الـ providers دي packages عادية على NuGet. عشان تضيف backend خاص بيك، نفّذ الـ abstraction بتاعة الـ feature، واعمل extension اسمه `Use{Provider}` ماشي على نفس شكل الـ builder بتاع الـ family، وخلّي تفاصيل الـ provider في الـ composition root. واقرا الأول الـ README بتاع أقرب provider موجود في نفس الـ feature.

## فهرس الحزم

</div>

<details dir="rtl" align="right">
<summary><strong>كل الـ 267 package، مرتّبة حسب الـ domain</strong> — اضغط للعرض</summary>

### API & Web

APIs جاهزة للـ production على ASP.NET Core: conventions للـ request والـ response، وvalidation pipelines، وstructured logging، وتوثيق OpenAPI.

| Package | الوصف |
|---------|-------|
| [Headless.Api](src/Headless.Api/README.md) | Building blocks لبناء ASP.NET Core APIs (Problem Details، tenancy، middleware) |
| [Headless.Api.ServiceDefaults](src/Headless.Api.ServiceDefaults/README.md) | نقطة دخول `AddHeadless()` مع defaults بأسلوب Aspire (OpenTelemetry، OpenAPI، service discovery) |
| [Headless.Api.Abstractions](src/Headless.Api.Abstractions/README.md) | الـ abstractions والـ contracts بتاعة الـ API |
| [Headless.DataProtection.Blobs](src/Headless.DataProtection.Blobs/README.md) | تخزين مفاتيح الـ Data Protection على أي `IBlobStorage` |
| [Headless.Api.FluentValidation](src/Headless.Api.FluentValidation/README.md) | ربط FluentValidation بطبقة الـ API |
| [Headless.Api.MinimalApi](src/Headless.Api.MinimalApi/README.md) | أدوات للـ Minimal API |
| [Headless.Api.Mvc](src/Headless.Api.Mvc/README.md) | أدوات للـ MVC |
| [Headless.Api.Identity](src/Headless.Api.Identity/README.md) | ربط ASP.NET Core Identity: token providers، أخطاء identity مترجمة، و Basic و API-key schemes |
| [Headless.Api.UserAgent](src/Headless.Api.UserAgent/README.md) | تحليل الـ User-Agent عن طريق DeviceDetector.NET |

### Core

Building blocks مشتركة عبر الـ framework: domain primitives، وbase types للـ DDD، وguard clauses، وentity/event infrastructure.

| Package | الوصف |
|---------|-------|
| [Headless.Extensions](src/Headless.Extensions/README.md) | Extension methods وcollections وIO وthreading وreflection helpers |
| [Headless.Context.Abstractions](src/Headless.Context.Abstractions/README.md) | الـ contracts بتاعة الـ ambient context: الـ current user والـ principal والـ locale والـ time zone والـ correlation والـ cancellation والـ host identity |
| [Headless.Context](src/Headless.Context/README.md) | تطبيقات الـ ambient context وتسجيل `AddHeadlessHostIdentity()` |
| [Headless.Hashing.Abstractions](src/Headless.Hashing.Abstractions/README.md) | الـ contracts والـ options بتاعة الـ secret hashing |
| [Headless.Hashing](src/Headless.Hashing/README.md) | الـ secret hashing (PBKDF2) |
| [Headless.Hashing.Argon2](src/Headless.Hashing.Argon2/README.md) | Secret hashing بـ Argon2id، وهو الـ algorithm الافتراضي لـ `ISecretHasher` |
| [Headless.Checks](src/Headless.Checks/README.md) | Guard clauses وvalidation للـ arguments، والـ application module اللي بيتولّد وقت الـ build، والـ build rules اللي بتوصل لكل project بيستخدم Headless |
| [Headless.Domain](src/Headless.Domain/README.md) | Entities وevents بتاعة الـ domain، و`IDomainEventDispatcher` بيشغّل الـ handlers بتاعتها جوه نفس الـ process |
| [Headless.Mediator](src/Headless.Mediator/README.md) | Requests لكل واحد فيها handler واحد، مع validation في كل send، وbehaviors حواليها |
| [Headless.MultiTenancy.Abstractions](src/Headless.MultiTenancy.Abstractions/README.md) | الـ contracts بتاعة الـ tenant context، ومعاها الـ store SPI والـ models بتاعة الـ tenant catalog الاختياري |
| [Headless.MultiTenancy](src/Headless.MultiTenancy/README.md) | تركيب الـ tenant posture عبر packages الـ Headless |
| [Headless.MultiTenancy.Storage.EntityFramework](src/Headless.MultiTenancy.Storage.EntityFramework/README.md) | `ITenantStore` على EF Core للـ tenant catalog الاختياري |

### Audit Log

Audit logging على مستوى الـ property لتتبّع تغييرات الـ entities وأحداث الـ business الصريحة: إيه اللي اتغيّر، ومين غيّره، وإمتى.

| Package | الوصف |
|---------|-------|
| [Headless.AuditLog.Abstractions](src/Headless.AuditLog.Abstractions/README.md) | الـ contracts بتاعة الـ audit log |
| [Headless.AuditLog](src/Headless.AuditLog/README.md) | الـ DI setup، وvalidation للـ options، وpipeline الـ providers |
| [Headless.AuditLog.Storage.EntityFramework](src/Headless.AuditLog.Storage.EntityFramework/README.md) | تخزين الـ audit log على EF Core |
| [Headless.AuditLog.Storage.PostgreSql](src/Headless.AuditLog.Storage.PostgreSql/README.md) | تخزين الـ audit log في PostgreSQL |
| [Headless.AuditLog.Storage.PostgreSql.EntityFramework](src/Headless.AuditLog.Storage.PostgreSql.EntityFramework/README.md) | تخزين الـ audit log على EF Core في PostgreSQL، مع migration helpers للـ append-only والـ partitions |
| [Headless.AuditLog.Storage.SqlServer](src/Headless.AuditLog.Storage.SqlServer/README.md) | تخزين الـ audit log في SQL Server |
| [Headless.AuditLog.Storage.SqlServer.EntityFramework](src/Headless.AuditLog.Storage.SqlServer.EntityFramework/README.md) | تخزين الـ audit log على EF Core في SQL Server، مع migration helper للـ append-only |

### Authentication

بنية تسجيل الدخول: purpose-bound challenges متشفّرة بالـ HMAC، وcredential verifiers، وsessions بدورة تحديث صف واحد وrefresh tokens بالعداد، وRFC 8693 impersonation، وإصدار JWT وJWKS، وstep-up gates للـ MVC والـ Minimal API.

| Package | الوصف |
|---------|-------|
| [Headless.Authentication.Abstractions](src/Headless.Authentication.Abstractions/README.md) | الـ contracts بتاعة الـ challenges، والـ credential verifiers، والـ sessions، والـ impersonation، والـ JWT/JWKS، والـ flow policy |
| [Headless.Authentication](src/Headless.Authentication/README.md) | المحرّك الأساسي، وverifiers للـ OTP والـ magic links، وتدوير الـ sessions، وإصدار JWT/JWKS، والـ relational SQL store المشترك |
| [Headless.Authentication.InMemory](src/Headless.Authentication.InMemory/README.md) | تخزين challenges وsessions في الذاكرة للتطوير والـ tests |
| [Headless.Authentication.PostgreSql](src/Headless.Authentication.PostgreSql/README.md) | تخزين challenges وsessions في PostgreSQL مع schema provisioning |
| [Headless.Authentication.SqlServer](src/Headless.Authentication.SqlServer/README.md) | تخزين challenges وsessions في SQL Server مع schema provisioning |
| [Headless.Authentication.Identity](src/Headless.Authentication.Identity/README.md) | Verifiers مبنية على ASP.NET Core Identity: password، وTOTP محمي من الـ replay، وpasskeys |
| [Headless.Authentication.AspNetCore](src/Headless.Authentication.AspNetCore/README.md) | ربط JWT bearer مع فحص impersonation liveness تلقائي، وJWKS endpoint، وstep-up gates للـ MVC والـ Minimal API |

### Blob Storage

Interface واحدة لتخزين الملفات، وproviders لكل cloud وprotocol رئيسي.

| Package | الوصف |
|---------|-------|
| [Headless.Blobs.Abstractions](src/Headless.Blobs.Abstractions/README.md) | الـ interfaces بتاعة الـ blob storage |
| [Headless.Blobs](src/Headless.Blobs/README.md) | Setup builder للـ default store وللـ named stores |
| [Headless.Blobs.S3](src/Headless.Blobs.S3/README.md) | Provider لـ Amazon S3 وأي storage متوافق مع S3 |
| [Headless.Blobs.Azure](src/Headless.Blobs.Azure/README.md) | Provider لـ Azure Blob Storage |
| [Headless.Blobs.CloudflareR2](src/Headless.Blobs.CloudflareR2/README.md) | Provider لـ Cloudflare R2 (متوافق مع S3) |
| [Headless.Blobs.FileSystem](src/Headless.Blobs.FileSystem/README.md) | تخزين على الـ file system المحلي |
| [Headless.Blobs.MultiTenancy](src/Headless.Blobs.MultiTenancy/README.md) | عزل الـ blob stores حسب الـ tenant |
| [Headless.Blobs.Redis](src/Headless.Blobs.Redis/README.md) | تخزين جوه Redis |
| [Headless.Blobs.SignedUrlEndpoint](src/Headless.Blobs.SignedUrlEndpoint/README.md) | روابط download و upload موقّعة للـ blob stores اللي ماعندهاش presign جاهز |
| [Headless.Blobs.SshNet](src/Headless.Blobs.SshNet/README.md) | Provider لـ SFTP |

### Caching

Cache متعدد الـ tiers خلف abstraction واحدة: in-memory، وRedis، وhybrid L1/L2.

| Package | الوصف |
|---------|-------|
| [Headless.Caching.Abstractions](src/Headless.Caching.Abstractions/README.md) | الـ interfaces بتاعة الـ caching |
| [Headless.Caching](src/Headless.Caching/README.md) | Orchestration مشتركة قايمة على الـ factories |
| [Headless.Caching.Hybrid](src/Headless.Caching.Hybrid/README.md) | Hybrid cache بـ L1/L2 |
| [Headless.Caching.Hybrid.Messaging](src/Headless.Caching.Hybrid.Messaging/README.md) | بيبعت invalidations الـ L1 بتاعة الـ hybrid cache لكل الـ hosts عن طريق الـ messaging bus |
| [Headless.Caching.InMemory](src/Headless.Caching.InMemory/README.md) | Cache جوه الـ process |
| [Headless.Caching.Redis](src/Headless.Caching.Redis/README.md) | Cache فوق Redis |
| [Headless.Caching.Bcl](src/Headless.Caching.Bcl/README.md) | Adapter بيعرض الـ Headless cache كـ `IDistributedCache` |
| [Headless.Caching.DistributedLocks](src/Headless.Caching.DistributedLocks/README.md) | حماية من الـ cache stampede بـ distributed locks |
| [Headless.Caching.OutputCache](src/Headless.Caching.OutputCache/README.md) | بيخلي الـ ASP.NET Core output caching يشتغل على Headless cache |

### Captcha

تحقّق من الـ CAPTCHA tokens خلف abstraction واحدة بتنجح أو تفشل. ركّب Google reCAPTCHA v2/v3 و Cloudflare Turnstile من نفس الـ builder، واحمي الـ endpoints بـ filters لـ Minimal API وMVC.

| Package | الوصف |
|---------|-------|
| [Headless.Captcha.Abstractions](src/Headless.Captcha.Abstractions/README.md) | الـ interfaces بتاعة الـ CAPTCHA verification والـ builder |
| [Headless.Captcha](src/Headless.Captcha/README.md) | الـ setup وpipeline الـ validation |
| [Headless.Captcha.ReCaptcha](src/Headless.Captcha.ReCaptcha/README.md) | Provider لـ Google reCAPTCHA v2/v3 |
| [Headless.Captcha.Turnstile](src/Headless.Captcha.Turnstile/README.md) | Provider لـ Cloudflare Turnstile |
| [Headless.Captcha.AspNetCore](src/Headless.Captcha.AspNetCore/README.md) | Filters لـ Minimal API وMVC بتتحقق من الـ CAPTCHA token قبل الـ model binding |

### Cloudflare

أسماء الـ headers بتاعة Cloudflare، والـ IP ranges بتاعة الـ edge عشان تثق في الـ headers اللي بيبعتها، ومسح الـ cache بتاع الـ zone، والجزء بتاع ASP.NET Core: عنوان الزائر وموقعه من request متأكدين إنه جاي من Cloudflare، والـ Origin Lock، والـ cache headers بتاعة Cloudflare، وتسجيل الدخول من Cloudflare Access.

| Package | الوصف |
|---------|-------|
| [Headless.Cloudflare](src/Headless.Cloudflare/README.md) | الـ headers بتاعة Cloudflare، والتحقق من الـ edge IP ranges مع تحديث اختياري، ومسح الـ cache بتاع الـ zone |
| [Headless.Cloudflare.AspNetCore](src/Headless.Cloudflare.AspNetCore/README.md) | عنوان الزائر والـ scheme والـ Ray ID والموقع من الـ requests اللي اتأكدنا إنها جاية من Cloudflare، والـ Origin Lock، والـ tags في الـ traces والـ logs، وhelpers لـ `Cloudflare-CDN-Cache-Control` و `Cache-Tag`، والـ authentication scheme بتاع Cloudflare Access، وموقع الـ request كـ `ICloudflareIpLocation` |

### Email

إرسال الـ transactional والـ marketing emails عن طريق interface واحدة.

| Package | الوصف |
|---------|-------|
| [Headless.Emails.Abstractions](src/Headless.Emails.Abstractions/README.md) | الـ interfaces بتاعة إرسال الـ email |
| [Headless.Emails](src/Headless.Emails/README.md) | الـ setup builder وأدوات قايمة على MimeKit |
| [Headless.Emails.Aws](src/Headless.Emails.Aws/README.md) | Provider لـ AWS SES |
| [Headless.Emails.Azure](src/Headless.Emails.Azure/README.md) | Provider لـ Azure Communication Services |
| [Headless.Emails.Dev](src/Headless.Emails.Dev/README.md) | Dev provider مش بيبعت حاجة |
| [Headless.Emails.Mailkit](src/Headless.Emails.Mailkit/README.md) | إرسال SMTP عن طريق MailKit |
| [Headless.Emails.Resend](src/Headless.Emails.Resend/README.md) | Provider لـ Resend REST API |
| [Headless.Emails.Testing](src/Headless.Emails.Testing/README.md) | بتسجل محاولات إرسال الـ email وبتخليك تحدد نتيجة كل محاولة لكل عنوان في الـ tests |

### Encryption

تشفير الـ personal data على مستوى الـ field بـ envelope encryption: data key لكل tenant ملفوفة بـ key-encryption key، وكل قيمة مربوطة بالـ tenant والـ column بتوعها، مع key rotation وcrypto-shredding.

| Package | الوصف |
|---------|-------|
| [Headless.Encryption.Abstractions](src/Headless.Encryption.Abstractions/README.md) | `IFieldEncryptor` والـ frame بتاع `EncryptedValue` و`IDataKeyManager` والـ provider interfaces |
| [Headless.Encryption](src/Headless.Encryption/README.md) | الـ registration، وAES-256-GCM تحت HKDF subkeys، والـ key cache، والـ local key-encryption key |
| [Headless.Encryption.AzureKeyVault](src/Headless.Encryption.AzureKeyVault/README.md) | Key-encryption key في Azure Key Vault بـ RSA-OAEP-256، أو بـ AES key wrap في Premium vault أو Managed HSM |
| [Headless.Encryption.EntityFramework](src/Headless.Encryption.EntityFramework/README.md) | بيربط خصايص `EncryptedValue` بأعمدة binary في EF Core |
| [Headless.Encryption.PostgreSql](src/Headless.Encryption.PostgreSql/README.md) | Store في PostgreSQL للـ wrapped data keys |
| [Headless.Encryption.SqlServer](src/Headless.Encryption.SqlServer/README.md) | Store في SQL Server للـ wrapped data keys |

### Feature Management

Feature flags وقت الـ runtime مدعومة بـ storage دائم. بدّل الـ features من غير deployment جديد.

| Package | الوصف |
|---------|-------|
| [Headless.Features.Abstractions](src/Headless.Features.Abstractions/README.md) | الـ interfaces بتاعة الـ feature flags |
| [Headless.Features](src/Headless.Features/README.md) | الـ implementation بتاعة إدارة الـ features |
| [Headless.Features.Storage.EntityFramework](src/Headless.Features.Storage.EntityFramework/README.md) | Storage على EF Core |
| [Headless.Features.Storage.PostgreSql](src/Headless.Features.Storage.PostgreSql/README.md) | Storage خام في PostgreSQL |
| [Headless.Features.Storage.SqlServer](src/Headless.Features.Storage.SqlServer/README.md) | Storage خام في SQL Server |

### HTML Rendering

توليد HTML typed وHTML-encoded وculture-aware لصفحات الطباعة وتصميمات الـ emails (RTL وLTR) بـ Razor components من غير الحاجة لـ web host.

| Package | الوصف |
|---------|-------|
| [Headless.HtmlRendering.Abstractions](src/Headless.HtmlRendering.Abstractions/README.md) | `IHtmlRenderer` و `IHtmlTemplate<TModel>` و `HtmlTemplateBase<TModel>` و `HtmlRenderOptions` و `HtmlRenderContext` |
| [Headless.HtmlRendering](src/Headless.HtmlRendering/README.md) | `HtmlRenderer` على ASP.NET Core Razor و`AddHeadlessHtmlRendering`، وlayouts للطباعة والـ email بدعم RTL، وcomponents للـ bidi والـ email |
| [Headless.HtmlRendering.Testing](src/Headless.HtmlRendering.Testing/README.md) | `HtmlTestRenderer` مستقل وsnapshot normalizer للـ unit والـ snapshot tests |

### Identity

Persistence وstorage extensions لـ ASP.NET Core Identity، مبنية على EF Core.

| Package | الوصف |
|---------|-------|
| [Headless.Identity.Storage.EntityFramework](src/Headless.Identity.Storage.EntityFramework/README.md) | Storage لـ ASP.NET Core Identity على EF Core |

### Imaging

Image processing بـ backends قابلة للتبديل: resize، وcrop، وconvert، وoptimize.

| Package | الوصف |
|---------|-------|
| [Headless.Imaging.Abstractions](src/Headless.Imaging.Abstractions/README.md) | الـ interfaces بتاعة الـ image processing |
| [Headless.Imaging](src/Headless.Imaging/README.md) | الـ image processing الأساسي |
| [Headless.Imaging.NetVips](src/Headless.Imaging.NetVips/README.md) | Implementation على libvips عن طريق NetVips |

### IP Geolocation

بتعرف من الـ IP address الدولة، والمدينة، والإحداثيات، والـ time zone، وصاحب الشبكة.

| Package | الوصف |
|---------|-------|
| [Headless.IpGeolocation](src/Headless.IpGeolocation/README.md) | الـ interfaces والـ setup بتوع الـ IP geolocation |
| [Headless.IpGeolocation.MaxMind](src/Headless.IpGeolocation.MaxMind/README.md) | قواعد بيانات MaxMind GeoIP2 وGeoLite2 بتتحدّث لوحدها |

### Logging

الـ logging بتاع الـ host على Microsoft.Extensions.Logging، والـ redaction للـ logs والـ telemetry.

| Package | الوصف |
|---------|-------|
| [Headless.Logging](src/Headless.Logging/README.md) | profile للـ logging: console بيتغيّر حسب الـ environment، وenrichment على كل entry، وlogger للـ startup |
| [Headless.Logging.Redaction](src/Headless.Logging.Redaction/README.md) | taxonomy لتصنيف البيانات وredactors بتشيل الأسرار والبيانات الشخصية من الـ logs |
| [Headless.Logging.Redaction.AspNetCore](src/Headless.Logging.Redaction.AspNetCore/README.md) | بيشيل الـ credential paths من الـ HTTP logging والـ OpenTelemetry spans |

### Media

Content indexing واستخراج الـ metadata من ملفات الـ media والـ documents.

| Package | الوصف |
|---------|-------|
| [Headless.Media.Indexing.Abstractions](src/Headless.Media.Indexing.Abstractions/README.md) | الـ interfaces بتاعة الـ media indexing |
| [Headless.Media.Indexing](src/Headless.Media.Indexing/README.md) | الـ implementation بتاعة الـ media indexing |

### Messaging

Message bus موزّع بـ transactional outbox، وretries، وdelayed delivery، وconsumers type-safe. 7 transports و3 storage backends.

| Package | الوصف |
|---------|-------|
| [Headless.Messaging.Abstractions](src/Headless.Messaging.Abstractions/README.md) | الـ interfaces والـ contracts الأساسية بتاعة الـ messaging |
| [Headless.Messaging.Bus.Abstractions](src/Headless.Messaging.Bus.Abstractions/README.md) | الـ contracts بتاعة الـ publisher بنمط pub/sub |
| [Headless.Messaging.Queue.Abstractions](src/Headless.Messaging.Queue.Abstractions/README.md) | الـ contracts بتاعة الـ publisher والـ request client بنمط point-to-point |
| [Headless.Messaging](src/Headless.Messaging/README.md) | الـ runtime engine: outbox، وretries، وdelayed delivery، وorchestration للـ consumers |
| [Headless.Messaging.SourceGenerator](src/Headless.Messaging.SourceGenerator/README.md) | تسجيل وtyped dispatch وقت الـ compile للـ classes المعلّمة بـ `[BusConsumer]` و `[QueueConsumer]` |
| [Headless.Messaging.ClaimCheck](src/Headless.Messaging.ClaimCheck/README.md) | بتخزّن الـ message body اللي أكبر من الـ threshold بتاع الـ lane في blob storage وبتبعت reference بس |
| [Headless.Messaging.Dashboard](src/Headless.Messaging.Dashboard/README.md) | الـ Messaging module في الـ dashboard: الـ messages من كل outbox والـ failures والـ commands |
| [Headless.Dashboard.Consul](src/Headless.Dashboard.Consul/README.md) | اكتشاف الـ nodes وتسجيلها في Consul |
| [Headless.Dashboard.Coordination](src/Headless.Dashboard.Coordination/README.md) | اكتشاف الـ nodes عن طريق عضوية Coordination للـ dashboard |
| [Headless.Dashboard.K8s](src/Headless.Dashboard.K8s/README.md) | اكتشاف الـ nodes أوتوماتيك جوه Kubernetes |
| [Headless.Messaging.Testing](src/Headless.Messaging.Testing/README.md) | Test harness جوه الـ process للتحقق من الـ published والـ consumed والـ faulted messages |

**الـ Transports:**

| Package | الوصف |
|---------|-------|
| [Headless.Messaging.RabbitMq](src/Headless.Messaging.RabbitMq/README.md) | RabbitMQ (AMQP) |
| [Headless.Messaging.Kafka](src/Headless.Messaging.Kafka/README.md) | Apache Kafka |
| [Headless.Messaging.Aws](src/Headless.Messaging.Aws/README.md) | AWS SQS + SNS |
| [Headless.Messaging.AzureServiceBus](src/Headless.Messaging.AzureServiceBus/README.md) | Azure Service Bus |
| [Headless.Messaging.Nats](src/Headless.Messaging.Nats/README.md) | NATS مع JetStream |
| [Headless.Messaging.Redis](src/Headless.Messaging.Redis/README.md) | Redis Streams للـ Bus و Queue lanes |
| [Headless.Messaging.InMemory](src/Headless.Messaging.InMemory/README.md) | In-memory (للتطوير والـ tests) |

**الـ Storage backends:**

| Package | الوصف |
|---------|-------|
| [Headless.Messaging.Storage.PostgreSql](src/Headless.Messaging.Storage.PostgreSql/README.md) | تخزين الـ messages في PostgreSQL |
| [Headless.Messaging.Storage.PostgreSql.EntityFramework](src/Headless.Messaging.Storage.PostgreSql.EntityFramework/README.md) | بيربط تخزين PostgreSQL بـ EF Core context وبالـ transactional outbox |
| [Headless.Messaging.Storage.SqlServer](src/Headless.Messaging.Storage.SqlServer/README.md) | تخزين الـ messages في SQL Server |
| [Headless.Messaging.Storage.SqlServer.EntityFramework](src/Headless.Messaging.Storage.SqlServer.EntityFramework/README.md) | بيربط تخزين SQL Server بـ EF Core context وبالـ transactional outbox |
| [Headless.Messaging.Storage.InMemory](src/Headless.Messaging.Storage.InMemory/README.md) | Storage مؤقت (للتطوير والـ tests) |

### Jobs

جدولة background jobs موزّعة بـ cron expressions، وتنفيذ مؤجل، وdashboard للمتابعة، وobservability عن طريق OpenTelemetry. تسجيل الـ jobs بيتولّد وقت الـ compile.

| Package | الوصف |
|---------|-------|
| [Headless.Jobs.Abstractions](src/Headless.Jobs.Abstractions/README.md) | الـ interfaces بتاعة الـ job scheduling |
| [Headless.Jobs](src/Headless.Jobs/README.md) | الـ job engine: cron، وdelays، وretries، وmonitoring |
| [Headless.Jobs.SourceGenerator](src/Headless.Jobs.SourceGenerator/README.md) | توليد كود وقت الـ compile للـ job classes المعلّمة بـ `[Job]` |
| [Headless.Jobs.Dashboard](src/Headless.Jobs.Dashboard/README.md) | الـ Jobs module بتاع الـ Headless dashboard |
| [Headless.Jobs.EntityFramework](src/Headless.Jobs.EntityFramework/README.md) | تخزين حالة الـ jobs على EF Core؛ بيستخدم `Headless.Caching.ICache` اختيارياً لـ caching الـ cron expressions |
| [Headless.Jobs.EntityFramework.PostgreSql](src/Headless.Jobs.EntityFramework.PostgreSql/README.md) | Atomic claims في PostgreSQL بـ `FOR UPDATE SKIP LOCKED` |
| [Headless.Jobs.EntityFramework.SqlServer](src/Headless.Jobs.EntityFramework.SqlServer/README.md) | Atomic claims في SQL Server بـ `UPDLOCK` و `READPAST` و `ROWLOCK` |
| [Headless.Jobs.Testing](src/Headless.Jobs.Testing/README.md) | Test harness للـ workflows في الـ memory مع clock قابل للتحكم وstubs للخطوات وعدّاد للـ invocations |

### Reliability

الـ failure policy model اللي الـ Messaging والـ Jobs بيشتركوا فيه.

| Package | الوصف |
|---------|-------|
| [Headless.Reliability.Abstractions](src/Headless.Reliability.Abstractions/README.md) | `FailurePolicy`: retries فورية وretries مؤجلة بـ exponential backoff ليه حد أقصى، وfail rules بتنهي الـ failure على طول |

### OpenAPI

توليد الـ spec وواجهات توثيق تفاعلية.

| Package | الوصف |
|---------|-------|
| [Headless.OpenApi](src/Headless.OpenApi/README.md) | Transformers من Headless لـ documents الـ OpenAPI في ASP.NET Core |
| [Headless.OpenApi.Scalar](src/Headless.OpenApi.Scalar/README.md) | Scalar كواجهة لعرض التوثيق |

### ORM

الوصول للـ database عن طريق Entity Framework Core و Couchbase: conventions، وseed data، وsoft deletes، ودعم multi-tenancy.

| Package | الوصف |
|---------|-------|
| [Headless.EntityFramework](src/Headless.EntityFramework/README.md) | أدوات لـ Entity Framework Core |
| [Headless.EntityFramework.Primitives](src/Headless.EntityFramework.Primitives/README.md) | EF converters وprimitive mappings وquery helpers من غير `HeadlessDbContext` |
| [Headless.EntityFramework.PostgreSql](src/Headless.EntityFramework.PostgreSql/README.md) | Row-lock queries على PostgreSQL (`FOR UPDATE` و`FOR SHARE` وskip locked وno wait) لأي EF Core context |
| [Headless.EntityFramework.SqlServer](src/Headless.EntityFramework.SqlServer/README.md) | Row-lock queries على SQL Server (`UPDLOCK` وskip locked وno wait) لأي EF Core context |
| [Headless.EntityFramework.Messaging](src/Headless.EntityFramework.Messaging/README.md) | Outbox dispatcher للـ EF Core: كتابة الـ integration events بشكل atomic مع الـ save |
| [Headless.Couchbase](src/Headless.Couchbase/README.md) | أدوات للوصول لبيانات Couchbase |

### Payments

تكاملات payment gateways لمنطقة الشرق الأوسط: cash-in وcash-out عن طريق Paymob.

| Package | الوصف |
|---------|-------|
| [Headless.Payments.Paymob](src/Headless.Payments.Paymob/README.md) | طبقة خدمات Paymob فوق الـ cash-in والـ cash-out |
| [Headless.Payments.Paymob.CashIn](src/Headless.Payments.Paymob.CashIn/README.md) | تحصيل المدفوعات عن طريق Paymob |
| [Headless.Payments.Paymob.CashOut](src/Headless.Payments.Paymob.CashOut/README.md) | صرف المدفوعات عن طريق Paymob |

### Permissions

Permission system مدعوم بـ database. عرّف الـ permissions في الكود، وخزّن الـ assignments، واستعلم عن الـ access control وقت الـ runtime.

| Package | الوصف |
|---------|-------|
| [Headless.Permissions.Abstractions](src/Headless.Permissions.Abstractions/README.md) | الـ interfaces بتاعة الـ permission system |
| [Headless.Permissions](src/Headless.Permissions/README.md) | الـ implementation بتاعة الـ permission system |
| [Headless.Permissions.Testing](src/Headless.Permissions.Testing/README.md) | Doubles للـ tests بترجّع allow دايماً، و assertion بيتأكد إن كل endpoint عليه permission، و seeding للـ grants بالجملة |
| [Headless.Permissions.Storage.EntityFramework](src/Headless.Permissions.Storage.EntityFramework/README.md) | تخزين الـ permissions على EF Core |
| [Headless.Permissions.Storage.PostgreSql](src/Headless.Permissions.Storage.PostgreSql/README.md) | تخزين الـ permissions في PostgreSQL |
| [Headless.Permissions.Storage.SqlServer](src/Headless.Permissions.Storage.SqlServer/README.md) | تخزين الـ permissions في SQL Server |

### Push Notifications

Firebase Cloud Messaging وApple Push Notification service وWeb Push (VAPID) خلف abstraction واضحة، ومعاهم dev provider مش بيبعت حاجة.

| Package | الوصف |
|---------|-------|
| [Headless.PushNotifications.Abstractions](src/Headless.PushNotifications.Abstractions/README.md) | الـ interfaces بتاعة الـ push notifications |
| [Headless.PushNotifications.Apns](src/Headless.PushNotifications.Apns/README.md) | Apple Push Notification service (APNs) |
| [Headless.PushNotifications](src/Headless.PushNotifications/README.md) | Setup builder للـ services المسماة |
| [Headless.PushNotifications.Dev](src/Headless.PushNotifications.Dev/README.md) | Dev provider للـ push |
| [Headless.PushNotifications.Firebase](src/Headless.PushNotifications.Firebase/README.md) | Provider لـ Firebase Cloud Messaging |
| [Headless.PushNotifications.WebPush](src/Headless.PushNotifications.WebPush/README.md) | Provider لـ Web Push (VAPID / RFC 8291) |

### Notifications

طبقة إرسال إشعارات at-most-once فوق Email وSMS وPush مع send ledger محمي بـ FencedRows، وoutbox fan-out، وتفضيلات القنوات، وsweep للصفوف المهملة، وdelivery-status webhooks، وفحص الـ ledger.

| Package | الوصف |
|---------|-------|
| [Headless.Notifications.Abstractions](src/Headless.Notifications.Abstractions/README.md) | الـ contracts بتاعة الـ dispatch والسياسات والـ rendering والـ callbacks والـ inspection |
| [Headless.Notifications](src/Headless.Notifications/README.md) | الـ runtime الأساسي، وMessaging أو Jobs delivery، وJobs sweep، وsenders القنوات، والـ relational store |
| [Headless.Notifications.InMemory](src/Headless.Notifications.InMemory/README.md) | مزوّد in-memory للـ send ledger للتطوير والـ tests |
| [Headless.Notifications.PostgreSql](src/Headless.Notifications.PostgreSql/README.md) | مزوّد PostgreSQL للـ send ledger |
| [Headless.Notifications.SqlServer](src/Headless.Notifications.SqlServer/README.md) | مزوّد SQL Server للـ send ledger |
| [Headless.Notifications.AspNetCore](src/Headless.Notifications.AspNetCore/README.md) | مساعدات Minimal API وMVC لـ delivery-status webhooks |
| [Headless.Notifications.Dashboard](src/Headless.Notifications.Dashboard/README.md) | الـ Notifications module في الـ dashboard: عرض للقراءة فقط للـ send ledger وإحصائيات الحالات |
| [Headless.Notifications.Testing](src/Headless.Notifications.Testing/README.md) | Test harness وassertions للـ notification dispatch والـ ledger |

### Distributed Locking

تنسيق الوصول للـ resources المشتركة بين الخدمات الموزّعة.

| Package | الوصف |
|---------|-------|
| [Headless.DistributedLocks.Abstractions](src/Headless.DistributedLocks.Abstractions/README.md) | الـ interfaces بتاعة الـ distributed locking |
| [Headless.DistributedLocks](src/Headless.DistributedLocks/README.md) | الـ implementation بتاعة الـ locking |
| [Headless.DistributedLocks.Database](src/Headless.DistributedLocks.Database/README.md) | أساس relational مشترك لـ providers الـ database |
| [Headless.DistributedLocks.InMemory](src/Headless.DistributedLocks.InMemory/README.md) | Locking جوه نفس الـ process |
| [Headless.DistributedLocks.Messaging](src/Headless.DistributedLocks.Messaging/README.md) | بيبعت إشعار فك الـ lock لكل الـ hosts عن طريق الـ messaging bus |
| [Headless.DistributedLocks.PostgreSql](src/Headless.DistributedLocks.PostgreSql/README.md) | Locking بـ advisory locks في PostgreSQL |
| [Headless.DistributedLocks.Redis](src/Headless.DistributedLocks.Redis/README.md) | Locking على Redis |
| [Headless.DistributedLocks.SqlServer](src/Headless.DistributedLocks.SqlServer/README.md) | Locking بـ application locks في SQL Server |

### Rate Limiting

حدود مظبوطة لعدد المحاولات لكل رقم تليفون، أو email، أو IP address، أو كارت، مشتركة بين كل الـ replicas.

| Package | الوصف |
|---------|-------|
| [Headless.RateLimiting](src/Headless.RateLimiting/README.md) | بيدعم fixed windows وrolling lockouts باستخدام `ICache` وبيخفي هوية الـ subject في المفاتيح |
| [Headless.RateLimiting.Dashboard](src/Headless.RateLimiting.Dashboard/README.md) | الـ Rate limits module بتاع الـ Headless dashboard: تشوف محاولات subject واحد وتعمل reset للـ lockout |

### Coordination

Cluster membership وliveness tracking: اعرف مين من الـ nodes شغّال في deployment موزّع.

| Package | الوصف |
|---------|-------|
| [Headless.Coordination.Abstractions](src/Headless.Coordination.Abstractions/README.md) | الـ contracts بتاعة الـ membership والـ liveness والـ lifecycle |
| [Headless.Coordination](src/Headless.Coordination/README.md) | Membership engine من غير provider محدد |
| [Headless.Coordination.Sql](src/Headless.Coordination.Sql/README.md) | أساس relational مشترك لـ providers الـ SQL |
| [Headless.Coordination.PostgreSql](src/Headless.Coordination.PostgreSql/README.md) | Membership في PostgreSQL بـ liveness من ساعة الـ server |
| [Headless.Coordination.Redis](src/Headless.Coordination.Redis/README.md) | Membership على Redis عن طريق Lua وساعة Redis |
| [Headless.Coordination.SqlServer](src/Headless.Coordination.SqlServer/README.md) | Membership في SQL Server بـ writes محروسة |
| [Headless.Coordination.Sqlite](src/Headless.Coordination.Sqlite/README.md) | Membership في SQLite للـ processes اللي على نفس الـ host |
| [Headless.Cluster.Dashboard](src/Headless.Cluster.Dashboard/README.md) | الـ Cluster module في الـ dashboard: حالة الـ nodes، واتفاق الـ metadata، والـ health checks |

### Sequences

أرقام متتالية لكل tenant للإيصالات والفواتير وأرقام القضايا. الـ fast mode بياخد الرقم في transaction خاص بيه، والـ gap-free mode بياخده جوه الـ unit of work، فالـ rollback بيرجّع الرقم.

| Package | الوصف |
|---------|-------|
| [Headless.Sequences.Abstractions](src/Headless.Sequences.Abstractions/README.md) | `ISequenceGenerator` و`SequenceRange` والـ accessor `unit.Sequences` |
| [Headless.Sequences](src/Headless.Sequences/README.md) | الـ registration وسياسات الترقيم وتحديد مفتاح الـ tenant |
| [Headless.Sequences.Dashboard](src/Headless.Sequences.Dashboard/README.md) | الـ Sequences module في الـ dashboard: تشوف كل الـ counters المتخزنة والـ partitions بتاعتها من غير ما تاخد رقم |
| [Headless.Sequences.Sql](src/Headless.Sequences.Sql/README.md) | Counter store relational مشترك لـ providers الـ SQL |
| [Headless.Sequences.PostgreSql](src/Headless.Sequences.PostgreSql/README.md) | Counters في PostgreSQL بـ upsert-increment واحد |
| [Headless.Sequences.SqlServer](src/Headless.Sequences.SqlServer/README.md) | Counters في SQL Server بـ upsert محمي بـ range lock |
| [Headless.Sequences.Sqlite](src/Headless.Sequences.Sqlite/README.md) | Counters في SQLite تحت الـ write lock بتاع الـ database |

### Fencing

Leases دائمة بين الـ processes بتوقف الـ writes بتاعة attempt قديم أو zombie عند الـ database. سلّم `(resource, generation)` بتاع الـ lease لأي executor: جوه الـ process، أو message consumer، أو job، أو process خارجي، وارفض الـ write بتاعه أول ما grant أحدث ياخد مكانه.

| Package | الوصف |
|---------|-------|
| [Headless.Fencing.Abstractions](src/Headless.Fencing.Abstractions/README.md) | `IFencedLeases` و`FencedLease` والـ accessor `unit.Leases` |
| [Headless.Fencing](src/Headless.Fencing/README.md) | الـ registration، وتحديد الـ key، والـ sweep بتاع الـ leases اللي انتهت |
| [Headless.Fencing.Sql](src/Headless.Fencing.Sql/README.md) | Lease store relational مشترك لـ providers الـ SQL |
| [Headless.Fencing.InMemory](src/Headless.Fencing.InMemory/README.md) | Leases جوه الـ process للـ tests وللـ hosts اللي شغالة بـ instance واحدة |
| [Headless.Fencing.PostgreSql](src/Headless.Fencing.PostgreSql/README.md) | Leases في PostgreSQL بـ sweep بيستخدم `SKIP LOCKED` |
| [Headless.Fencing.SqlServer](src/Headless.Fencing.SqlServer/README.md) | Leases في SQL Server بـ sweep بيستخدم `READPAST` |
| [Headless.Fencing.Sqlite](src/Headless.Fencing.Sqlite/README.md) | Leases في SQLite، والـ grant بيعمل commit لوحده |
| [Headless.Fencing.EntityFramework](src/Headless.Fencing.EntityFramework/README.md) | Mapping في EF Core لـ lease على الـ row بتاع الـ entity نفسه، والـ descriptor بتاعه، وqueries للـ leases بساعة الـ database |
| [Headless.Leases.Dashboard](src/Headless.Leases.Dashboard/README.md) | الـ Leases module في الـ dashboard: الـ fenced leases حسب الحالة والـ distributed locks المحجوزة، للقراية بس |

### Idempotency

Idempotent admission دائم ومتقسّم حسب الـ tenant: اقبل الـ key مرة واحدة بين الـ processes، ورجّع الـ result المتخزّن بتاعه عند الـ retry، ومن غير ما يعتمد على TTL أي cache في الـ relational providers. كل record شايل الـ lease والـ generation بتوعه.

| Package | الوصف |
|---------|-------|
| [Headless.Idempotency.Abstractions](src/Headless.Idempotency.Abstractions/README.md) | `IIdempotentOperations` و`IdempotentAdmission` والـ accessor `unit.Idempotency` |
| [Headless.Idempotency](src/Headless.Idempotency/README.md) | الـ registration، وorchestration للـ admission، والـ purge بعد مدة الـ retention |
| [Headless.Idempotency.Caching](src/Headless.Idempotency.Caching/README.md) | Records الـ idempotency في cache مشترك (Redis) للـ autonomous calls بين الـ replicas من غير SQL |
| [Headless.Idempotency.Dashboard](src/Headless.Idempotency.Dashboard/README.md) | الـ Idempotency module بتاع الـ Headless dashboard: إعدادات الـ store وlookup للقراية بس لـ key واحد |
| [Headless.Idempotency.InMemory](src/Headless.Idempotency.InMemory/README.md) | Records جوه الـ process للـ tests وللـ hosts اللي شغالة بـ instance واحدة |
| [Headless.Idempotency.PostgreSql](src/Headless.Idempotency.PostgreSql/README.md) | Records الـ idempotency في PostgreSQL |
| [Headless.Idempotency.ResponseReplay](src/Headless.Idempotency.ResponseReplay/README.md) | HTTP idempotency middleware بأسلوب Stripe: بيـ cache الـ response ويرجّعه عند الـ retry |
| [Headless.Idempotency.SqlServer](src/Headless.Idempotency.SqlServer/README.md) | Records الـ idempotency في SQL Server |
| [Headless.Idempotency.Sqlite](src/Headless.Idempotency.Sqlite/README.md) | Records الـ idempotency في SQLite، والـ admission بيعمل commit لوحده |

### Tabular Import and Export

قراءة وكتابة streaming لملفات CSV و`.xlsx` بحدود حماية، وexport متقسّم لأجزاء على Blobs، وpipeline للاستيراد بنظام preview-then-confirm مع chunked resume بـ fenced row leases على Blobs و`IUnitOfWork` وJobs وMessaging outbox.

| Package | الوصف |
|---------|-------|
| [Headless.Tabular.Abstractions](src/Headless.Tabular.Abstractions/README.md) | Contracts من غير database للـ formats والـ workbooks (`ITabularReader` و`ITabularWriter` و`ITabularWorkbookReader` و`IXlsxWorkbookWriter` و`ITabularExportService` و`TabularErrors`) |
| [Headless.Tabular](src/Headless.Tabular/README.md) | قراءة CsvHelper وSylvan `.xlsx` من غير database مع multi-sheet workbook reader وinflated-byte zip guard وstreaming `.xlsx` table وtemplate writers |
| [Headless.Tabular.Imports.Abstractions](src/Headless.Tabular.Imports.Abstractions/README.md) | Contracts للـ preview-then-confirm import pipeline (`ITabularImportPipeline` و`ITabularImportInspector` و`ITabularBlobExportService` و`unit.Tabular` و`TabularImportsErrors`) |
| [Headless.Tabular.Imports](src/Headless.Tabular.Imports/README.md) | الـ preview-then-confirm import pipeline والـ multi-part blob export والـ expiry sweep وadapters للـ Jobs وOutbox |
| [Headless.Tabular.Imports.Sql](src/Headless.Tabular.Imports.Sql/README.md) | طبقة التخزين المشتركة للـ PostgreSQL وSQL Server مبنية على `Headless.Sql` و`FencedRows` |
| [Headless.Tabular.Imports.InMemory](src/Headless.Tabular.Imports.InMemory/README.md) | Ledger جوه الـ process للـ tests وللـ hosts اللي شغالة بـ instance واحدة من غير أي SQL dependencies |
| [Headless.Tabular.Imports.PostgreSql](src/Headless.Tabular.Imports.PostgreSql/README.md) | Ledger في PostgreSQL مع fenced row leases وcheckpoints ذرّية عبر `unit.Tabular` |
| [Headless.Tabular.Imports.SqlServer](src/Headless.Tabular.Imports.SqlServer/README.md) | Ledger في SQL Server مع fenced row leases وcheckpoints ذرّية عبر `unit.Tabular` |

### Unit of Work

Unit of work صريح: تشغّل شغل الـ business كـ block جوه `RunAsync` من singleton factory، وبيتعمله commit لما الـ block يرجع. الرسايل اللي بتتنشر عن طريق `unit.Outbox` والـ durable jobs اللي بتتجدول جواه بيتعملهم commit مع الـ transaction، ويتبعتوا بعد الـ commit، ويتلغوا عند الـ rollback.

| Package | الوصف |
|---------|-------|
| [Headless.UnitOfWork.Abstractions](src/Headless.UnitOfWork.Abstractions/README.md) | الـ contracts بتاعة الـ unit of work: `IUnitOfWorkFactory` (singleton)، `IUnitOfWork`، `IUnitOfWorkResource`، `IUnitOfWorkFeature` (من غير dependencies) |
| [Headless.UnitOfWork](src/Headless.UnitOfWork/README.md) | الـ singleton factory والـ engine وتسجيل `AddUnitOfWork()` |
| [Headless.UnitOfWork.EntityFramework](src/Headless.UnitOfWork.EntityFramework/README.md) | Provider للـ EF Core: `RunAsync(db, ...)` / `Enlist(db, tx)` |
| [Headless.UnitOfWork.Analyzers](src/Headless.UnitOfWork.Analyzers/README.md) | Roslyn analyzers و code fixes بتنبّه لأي write autonomous بيحصل والـ unit of work موجود، وبتقولك الـ enlisted receiver اللي تستخدمه (`unit.Outbox`، `unit.Jobs`)، وبتنبّه كمان لو الـ unit بدأت على `DbContext` ممكن يكون بيعمل track لـ entities |

الـ providers بتاعة الـ ADO الخام (`NpgsqlConnection` و `SqlConnection` و `SqliteConnection`) موجودة في الـ `Headless.Sql.*` package المقابلة؛ شوف [SQL](#sql).

### Serialization

Interface واحدة للـ JSON APIs وللـ binary wire formats.

| Package | الوصف |
|---------|-------|
| [Headless.Serializer.Abstractions](src/Headless.Serializer.Abstractions/README.md) | الـ interfaces بتاعة الـ serialization |
| [Headless.Serializer.Json](src/Headless.Serializer.Json/README.md) | Serializer على System.Text.Json |
| [Headless.Serializer.MessagePack](src/Headless.Serializer.MessagePack/README.md) | Serializer على MessagePack |

### Settings

Application settings ديناميكية متخزّنة في database. غيّر الـ configuration وقت الـ runtime، مع caching وchange notification.

| Package | الوصف |
|---------|-------|
| [Headless.Settings.Abstractions](src/Headless.Settings.Abstractions/README.md) | الـ interfaces بتاعة الـ dynamic settings |
| [Headless.Settings](src/Headless.Settings/README.md) | الـ implementation بتاعة إدارة الـ settings |
| [Headless.Settings.Storage.EntityFramework](src/Headless.Settings.Storage.EntityFramework/README.md) | تخزين الـ settings على EF Core |
| [Headless.Settings.Storage.PostgreSql](src/Headless.Settings.Storage.PostgreSql/README.md) | تخزين الـ settings في PostgreSQL |
| [Headless.Settings.Storage.SqlServer](src/Headless.Settings.Storage.SqlServer/README.md) | تخزين الـ settings في SQL Server |
| [Headless.Settings.Testing](src/Headless.Settings.Testing/README.md) | Settings snapshot في الـ memory للـ tests بس |

### SMS

إرسال SMS عن طريق interface واحدة، بـ providers إقليمية وعالمية.

| Package | الوصف |
|---------|-------|
| [Headless.Sms.Abstractions](src/Headless.Sms.Abstractions/README.md) | الـ interfaces بتاعة إرسال الـ SMS |
| [Headless.Sms](src/Headless.Sms/README.md) | الـ setup builder واختيار الـ provider |
| [Headless.Sms.Aws](src/Headless.Sms.Aws/README.md) | Provider لـ AWS SNS |
| [Headless.Sms.Cequens](src/Headless.Sms.Cequens/README.md) | Provider لـ Cequens |
| [Headless.Sms.Connekio](src/Headless.Sms.Connekio/README.md) | Provider لـ Connekio |
| [Headless.Sms.Dev](src/Headless.Sms.Dev/README.md) | Dev provider مش بيبعت حاجة |
| [Headless.Sms.Infobip](src/Headless.Sms.Infobip/README.md) | Provider لـ Infobip |
| [Headless.Sms.Testing](src/Headless.Sms.Testing/README.md) | بتسجل محاولات إرسال الـ SMS وبتخليك تحدد نتيجة كل محاولة لكل رقم في الـ tests |
| [Headless.Sms.Twilio](src/Headless.Sms.Twilio/README.md) | Provider لـ Twilio |
| [Headless.Sms.VictoryLink](src/Headless.Sms.VictoryLink/README.md) | Provider لـ VictoryLink |
| [Headless.Sms.Vodafone](src/Headless.Sms.Vodafone/README.md) | Provider لـ Vodafone |

### SQL

Connection factories للوصول لـ SQL خام لما تحتاج تنزل تحت الـ ORM.

| Package | الوصف |
|---------|-------|
| [Headless.Sql.Abstractions](src/Headless.Sql.Abstractions/README.md) | الـ interfaces بتاعة الـ SQL connections |
| [Headless.Sql](src/Headless.Sql/README.md) | Implementation للـ current connection على مستوى الـ scope |
| [Headless.Sql.PostgreSql](src/Headless.Sql.PostgreSql/README.md) | Connection factory لـ PostgreSQL، والـ helpers بتاعة الـ unit of work على `NpgsqlConnection` بالـ ADO الخام |
| [Headless.Sql.SqlServer](src/Headless.Sql.SqlServer/README.md) | Connection factory لـ SQL Server، والـ helpers بتاعة الـ unit of work على `SqlConnection` بالـ ADO الخام |
| [Headless.Sql.Sqlite](src/Headless.Sql.Sqlite/README.md) | Connection factory لـ SQLite، والـ helpers بتاعة الـ unit of work على `SqliteConnection` بالـ ADO الخام |

### Search

مفاتيح بحث عربي بتتجاهل كراسي الهمزة والتشكيل والتطويل والتاء المربوطة والألف المقصورة وأشكال الحروف الفارسية والأردية، وبيبنيها جدول rules واحد عليه version في الـ database وفي C# بنفس الطريقة.

| Package | الوصف |
|---------|-------|
| [Headless.Search](src/Headless.Search/README.md) | الـ rules بتاعة البحث العربي بالـ versions، و`ArabicSearchNormalizer`، و`AddHeadlessSearch` |
| [Headless.Search.PostgreSql](src/Headless.Search.PostgreSql/README.md) | الـ function الـ immutable `ar_norm_v1` كـ step في الـ schema runner، من غير dependency على EF Core |
| [Headless.Search.PostgreSql.EntityFramework](src/Headless.Search.PostgreSql.EntityFramework/README.md) | Helpers لـ EF Core لمفاتيح بحث stored عليها trigram index، والـ function بتاعة الـ query |

### Testing

Base classes وbuilders وfixtures وتكامل Testcontainers لـ integration tests على databases حقيقية.

| Package | الوصف |
|---------|-------|
| [Headless.Testing](src/Headless.Testing/README.md) | أدوات وbase classes للـ tests |
| [Headless.Testing.Database](src/Headless.Testing.Database/README.md) | Resetter سريع للـ database لـ PostgreSQL وSQL Server وSQLite |
| [Headless.Testing.AspNetCore](src/Headless.Testing.AspNetCore/README.md) | Integration-test server لـ ASP.NET Core مع تحكم في الوقت وreset للـ database |
| [Headless.Testing.Testcontainers](src/Headless.Testing.Testcontainers/README.md) | Fixtures على Testcontainers |
| [Headless.EntityFramework.Testing](src/Headless.EntityFramework.Testing/README.md) | Assertions لعزل الـ tenants في EF Core: القراءة من tenant تاني بترجع فاضية، والكتابة فيه مرفوضة |

### TUS (Resumable Uploads)

دعم [بروتوكول TUS](https://tus.io) للـ resumable uploads: upload endpoints بتعزل كل upload على الـ owner والـ tenant بتوعه، وبتعمله validation، وبتدّي التطبيق الملف المكتمل اللي بيطلبه، مع Azure Blob Storage، وstorage متوافق مع S3 (Cloudflare R2، وAmazon S3، وMinIO)، وdistributed locking.

| Package | الوصف |
|---------|-------|
| [Headless.Tus](src/Headless.Tus/README.md) | Setup الـ TUS والـ upload endpoints: isolation، وvalidation، وfinished-upload lookup، وCORS defaults، وتنظيف الـ uploads المنتهية |
| [Headless.Tus.Azure](src/Headless.Tus.Azure/README.md) | TUS store على Azure Blob |
| [Headless.Tus.CloudflareR2](src/Headless.Tus.CloudflareR2/README.md) | TUS store على Cloudflare R2 (بـ R2 client مستقل فوق `Headless.Tus.S3`) |
| [Headless.Tus.S3](src/Headless.Tus.S3/README.md) | TUS store على Cloudflare R2 وAmazon S3 وأي storage متوافق مع S3 |
| [Headless.Tus.FileSystem](src/Headless.Tus.FileSystem/README.md) | TUS store على folder محلي أو volume متركّب |
| [Headless.Tus.DistributedLocks](src/Headless.Tus.DistributedLocks/README.md) | Locking لملفات الـ TUS |

### Utilities

أدوات عامة مش تابعة لـ domain واحد.

| Package | الوصف |
|---------|-------|
| [Headless.Dashboard](src/Headless.Dashboard/README.md) | Dashboard shell للـ feature modules، وauthentication primitives للـ dashboards اللي الـ host بيكتبها |
| [Headless.DevInbox.Dashboard](src/Headless.DevInbox.Dashboard/README.md) | الـ Dev inbox module في الـ dashboard: الـ emails والـ SMS والـ push notifications اللي الـ host التقطها في الـ Development |
| [Headless.Docs](src/Headless.Docs/README.md) | guides الـ framework كـ files جوه package، عشان الـ coding agent يقراها offline |
| [Headless.FluentValidation](src/Headless.FluentValidation/README.md) | Extensions لـ FluentValidation |
| [Headless.Generator.Primitives](src/Headless.Generator.Primitives/README.md) | Source generator للـ primitive types |
| [Headless.Generator.Primitives.Abstractions](src/Headless.Generator.Primitives.Abstractions/README.md) | الـ abstractions بتاعة الـ generator |
| [Headless.Generator.Resources](src/Headless.Generator.Resources/README.md) | Source generator لكتالوجات الأخطاء والرسائل والنصوص المترجمة من ملفات JSON |
| [Headless.Hosting](src/Headless.Hosting/README.md) | أدوات للـ .NET hosting |
| [Headless.Http.Resilience](src/Headless.Http.Resilience/README.md) | الـ side-effect classes المعلنة للـ outbound HTTP calls |
| [Headless.NetTopologySuite](src/Headless.NetTopologySuite/README.md) | أدوات geospatial |
| [Headless.PhoneNumbers](src/Headless.PhoneNumbers/README.md) | تنسيق أرقام التليفونات والـ normalization والـ validation بتاعتها (libphonenumber) |
| [Headless.Primitives](src/Headless.Primitives/README.md) | Value objects، والـ result pattern، وpaging models، وdomain primitives |
| [Headless.Redis](src/Headless.Redis/README.md) | أدوات لـ Redis |
| [Headless.Sitemaps](src/Headless.Sitemaps/README.md) | توليد XML sitemaps |
| [Headless.Slugs](src/Headless.Slugs/README.md) | توليد الـ URL slugs |
| [Headless.Urls](src/Headless.Urls/README.md) | Fluent URL builder وparser |

</details>

<div dir="rtl" align="right">

القايمة المرجعية للـ packages موجودة في [`eng/expected-packages.txt`](eng/expected-packages.txt)، معرّف واحد لكل packable project.

## المساهمة

المساهمات مرحّب بيها: issues، أو feature requests، أو pull requests. قبل ما تغيّر public behavior، اقرا domain guide الأساسية للـ package في [`docs/llms/`](docs/llms/)؛ والـ package README فيها link مباشر للـ guide.

</div>
