// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Caching;
using Headless.Cluster;
using Headless.Coordination;
using Headless.Dashboard;
using Headless.Dashboards.Sandbox;
using Headless.DistributedLocks;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Idempotency;
using Headless.Jobs;
using Headless.Leases;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Persistence;
using Headless.Notifications;
using Headless.RateLimiting;
using Headless.Reliability;
using Headless.Sequences;
using Headless.Sql.PostgreSql;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;

// A local test host for the Headless dashboard, with its Jobs, Messaging, and (in Development) Dev inbox modules, started and stopped by the
// project CLI (`make up`, `make down`). It binds to loopback only and exists so a person or
// an agent can drive every dashboard state on demand; it is not a sample of production wiring. See sandboxes/README.md.
var builder = WebApplication.CreateBuilder(args);
var sandbox = builder.Configuration.GetSection("Sandbox").Get<SandboxSettings>() ?? new SandboxSettings();
var postgres =
    sandbox.Store == SandboxStore.Postgres
        ? sandbox.PostgresConnectionString
            ?? throw new InvalidOperationException(
                "Sandbox__PostgresConnectionString is required when Sandbox__Store is Postgres."
            )
        : null;

if (postgres is not null)
{
    // The durable Jobs store coordinates node membership, so a coordination provider must be registered first.
    // The cluster scenarios' peers join this cluster, and the version key is what they disagree on.
    builder.Services.AddHeadlessCoordination(setup =>
        setup
            .ConfigureOptions(options =>
            {
                options.ClusterName = "orders";
                options.Role = "api";
                options.Metadata["app.version"] = "4.2.1";
            })
            .UsePostgreSql(postgres)
    );
}

if (sandbox.Auth == SandboxAuth.Host)
{
    SandboxHostAuthentication.Add(builder.Services, sandbox.ResolveHostSecret());
}

// Registered before the dashboard, so AddCluster() sees health checks and registers the monitor in the same call; the
// Jobs and Messaging checks added after it still appear, because the monitor reads every registration when it starts.
var healthToggle = new SandboxHealthToggle();
builder.Services.AddSingleton(healthToggle);
builder.Services.AddHealthChecks().AddCheck(SandboxHealthToggle.CheckName, healthToggle.Check, tags: ["ready"]);

builder.Services.AddHeadlessDashboard(dashboard =>
{
    if (sandbox.Auth == SandboxAuth.Host)
    {
        dashboard.WithHostAuthentication(host =>
        {
            host.ViewPolicy = SandboxHostAuthentication.ViewPolicy;
            host.OperatePolicy = SandboxHostAuthentication.OperatePolicy;
        });
    }
    else
    {
        // A fixed credential is safe here only because the sandbox binds to loopback and holds no real data.
        dashboard.WithBasicAuth("admin", "admin");
    }

    // The Jobs module reads the store AddHeadlessJobs configures below, and inherits the host policies above. In host
    // mode only the operator reads a run's arguments, so the viewer shows the withheld payload state.
    dashboard.AddJobs(jobs =>
    {
        if (sandbox.Auth == SandboxAuth.Host)
        {
            jobs.PayloadPolicy = SandboxHostAuthentication.OperatePolicy;
        }
    });
    // The Messaging module reads the stores AddHeadlessMessaging configures below, and inherits the host policies
    // above; its inbox and scheduled operations take the signed-in operator's name for the ledger. In host mode only
    // the operator reads message headers and bodies, so the viewer shows the withheld payload state.
    dashboard.AddMessaging(messaging =>
    {
        if (sandbox.Auth == SandboxAuth.Host)
        {
            messaging.PayloadPolicy = SandboxHostAuthentication.OperatePolicy;
        }
    });
    dashboard.AddRateLimiting();
    dashboard.AddIdempotency();
    // The Cluster module shows Coordination membership (STORE=postgres only) and this host's health checks.
    dashboard.AddCluster();
    // The Dev inbox module and the senders it reads, registered only in Development, which `make up` sets.
    SandboxDevInbox.Add(builder, dashboard);
    // The Leases module shows the fenced leases and held locks registered below.
    dashboard.AddLeases();
    // The Sequences module reads the counters AddHeadlessSequences stores below; it never takes a number.
    dashboard.AddSequences();
    // The Notifications module reads the send ledger AddHeadlessNotifications stores below; it never dispatches.
    dashboard.AddNotifications();
});

// In memory in both store modes: the fencing store needs no provisioning, and the in-memory lock provider lists only
// this host's handles, which is what the Leases module's scope note describes.
builder.Services.AddHeadlessFencing(setup => setup.UseInMemory());
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());

// One loopback process, so the in-memory cache counts every attempt the sandbox makes. An app with more than one
// replica counts per process this way and must point the limiter at the remote cache.
builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddAttemptLimiter(options =>
{
    options.SubjectKey = SandboxRateLimits.SubjectKey;

    foreach (var (purpose, quota) in SandboxRateLimits.Purposes)
    {
        options.Purposes[purpose] = quota;
    }
});

// Idempotency records follow the sandbox store, as the Messaging storage does, so with STORE=postgres the Idempotency
// module's stat strip names a real table; the deploy steps below create it.
builder.Services.AddHeadlessIdempotency(setup =>
{
    if (postgres is not null)
    {
        setup.UsePostgreSql(postgres);
    }
    else
    {
        setup.UseInMemory();
    }
});

// Notification send-ledger records follow the sandbox store; in Development they also deliver through Dev inbox's
// development senders so both modules show the dispatched notifications.
builder.Services.AddHeadlessNotifications(setup =>
{
    if (postgres is not null)
    {
        setup.UsePostgreSql(postgres);
    }
    else
    {
        setup.UseInMemory();
    }

    setup.UseMessagingDelivery();
    setup.UseRecipientResolver<SandboxNotificationRecipientResolver>();
    setup.UseRenderer<SandboxNotificationRenderer>();
    setup.UsePreferenceProvider<SandboxNotificationPreferenceProvider>();
});

// Counters live in SQLite for every store, since no in-memory sequences provider exists. Gap-free and reported
// numbers are taken inside a unit begun on a connection to the same file.
var sequencesDatabase = new SandboxSequencesDatabase(sandbox.SequencesConnectionString());
builder.Services.AddSingleton(sequencesDatabase);
builder.Services.AddUnitOfWork();
builder.Services.AddHeadlessSequences(setup =>
{
    setup.UseSqlite(sequencesDatabase.ConnectionString);
    setup.ConfigureOptions(SandboxSequences.Configure);
});

// Claimed message bodies live in files under the checkout's sandbox folder, so a tester can delete one and see the
// Messaging module say its blob is gone. The deploy steps below create the claim-check container as the host starts.
builder.Services.AddHeadlessBlobs(setup =>
    setup.UseFileSystem(options => options.BaseDirectoryPath = sandbox.ClaimCheckDirectoryPath())
);

builder.Services.AddModule<Headless.Dashboards.Sandbox.AppModule>();
builder.Services.AddHeadlessJobs(options =>
{
    // The sandbox jobs fail on purpose, so a failure stays on the board instead of retrying.
    options.DefaultFailurePolicy<NoRetryFailurePolicy>();
    options.ConfigureScheduler(scheduler =>
    {
        // Short cadences so each dashboard state shows within seconds of a scenario call.
        scheduler.ProgressReportInterval = TimeSpan.FromMilliseconds(500);
        scheduler.LeaseDuration = TimeSpan.FromSeconds(30);
        scheduler.FallbackIntervalChecker = TimeSpan.FromSeconds(5);
    });

    if (postgres is not null)
    {
        options.UseEntityFramework(ef =>
            ef.UsePortableClaims(PostgreSqlDialect.Instance)
                .UseJobsDbContext<JobsDbContext>(db => db.UseNpgsql(postgres))
        );
    }
});

builder.Services.AddModule<Headless.Dashboards.Sandbox.AppModule>();
builder.Services.AddHeadlessMessaging(setup =>
{
    // The sandbox consumer's failures are deliberate, so they fail terminally instead of following the default
    // consume policy (immediate, then delayed retries). A terminal Failed generation is what inbox operations such
    // as Force reprocess act on; one still waiting for a retry is refused as Active. RetryPolicy would not do this:
    // it governs publishing, not consuming.
    setup.DefaultFailurePolicy(policy => policy.FailOn<InvalidOperationException>());
    // Two timeouts open the payments circuit, and it stays open for 30 minutes, long enough to find it and reset it
    // by hand. A consumer's open duration is capped at the host's MaxOpenDuration, so that cap rises with it.
    setup.Options.CircuitBreaker.MaxOpenDuration = TimeSpan.FromHours(1);
    setup.Tune(SandboxConsumerIds.Payments, consumer =>
        consumer.CircuitBreaker(breaker =>
        {
            breaker.FailureThreshold = 2;
            breaker.OpenDuration = TimeSpan.FromMinutes(30);
        })
    );
    // The stock counts are slow on purpose, and their rows are the backlog a tester reads. A row is stored when its
    // delivery starts, so one delivery at a time would leave the rest of a burst in the transport, where no backlog
    // counts it; the concurrency stores the whole burst at once.
    setup.Tune(SandboxConsumerIds.StockCounts, consumer => consumer.Concurrency(8));
    // One quote every 30 s, the dispatch grace, so a burst waits for its permits past the point where retry pickup
    // claims a row with no lease. The concurrency stores the whole burst at once, as it does for the stock counts.
    setup.Tune(SandboxConsumerIds.CarrierQuotes, consumer =>
        consumer.Concurrency(8).RateLimit(ConsumerRateLimit.FixedWindow(1, TimeSpan.FromSeconds(30)))
    );
    // Up to 500 stock movements per batch, or whatever arrived within 1 s, so a burst runs as a few large batches. The
    // timing middleware gives the consumer details a batch middleware to list.
    setup.Tune(SandboxConsumerIds.StockLevels, consumer =>
        consumer.Batch(500, TimeSpan.FromSeconds(1)).UseBatchMiddleware<SandboxBatchTimingMiddleware>()
    );
    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
    // Messages stay on the in-memory transport; their storage follows the sandbox store, so with STORE=postgres the
    // published and received rows survive a restart and `make db-q` can read them.
    if (postgres is not null)
    {
        setup.UsePostgreSql(postgres);
    }
    else
    {
        setup.UseInMemoryStorage();
    }

    setup.UseInMemory();
    // Only the documents lane opts in, below. Retention covers the longest replay window: the 30-day inbox retention
    // a received row keeps by default, which the claim check refuses to start under.
    setup.UseClaimCheck(options =>
    {
        options.Container = "claims";
        options.Retention = TimeSpan.FromDays(45);
    });
});

// The Contracts view lists declared contracts only. Each keeps the name its type already publishes under by
// convention, so declaring it renames no stored row.
builder.Services.ConfigureMessaging(messaging =>
{
    messaging.Message<SandboxOrderPlaced>(nameof(SandboxOrderPlaced), MessageLanes.Bus);
    messaging.Message<SandboxPaymentCaptured>(nameof(SandboxPaymentCaptured), MessageLanes.Bus);
    messaging.Message<SandboxShipmentRequested>(nameof(SandboxShipmentRequested), MessageLanes.Queue);
    messaging.Message<SandboxStockCounted>(nameof(SandboxStockCounted), MessageLanes.Queue);
    messaging
        .Message<SandboxDocumentAttached>(nameof(SandboxDocumentAttached), MessageLanes.Bus)
        .OnBus(bus => bus.ClaimCheck(SandboxDocumentAttached.ClaimCheckThresholdBytes));
});

// The host start only verifies its tables and queues, so this demo creates them as it starts; a deployed app runs
// `dotnet <app>.dll resources provision` instead.
builder.Services.AddDeployStepsOnStartup();

// Nothing seeds on its own, so this demo seeds as it starts; a deployed app runs `dotnet <app>.dll seed` instead.

var app = builder.Build();

if (postgres is not null)
{
    // The sandbox database is disposable: build the current model directly instead of carrying migrations.
    // `make sandbox-reset` drops it when the model changes.
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<JobsDbContext>().Database.EnsureCreatedAsync();
}

app.MapGet("/healthz", () => Results.Text("ok"));

// What the project CLI reads to call the sandbox usable: a read through the Messaging store, which fails until that
// storage answers. It is anonymous because the module's own API sits behind the host sign-in session.
app.MapGet("/sandbox/usable", async (IDataStorage storage, CancellationToken cancellationToken) =>
{
    var statistics = await storage.GetMonitoringApi().GetStatisticsAsync(cancellationToken);
    return Results.Json(
        new
        {
            messaging = "ok",
            statistics.PublishedSucceeded,
            statistics.ReceivedSucceeded,
        }
    );
});

app.MapGet("/", () =>
    Results.Json(
        new
        {
            store = sandbox.Store.ToString(),
            headlessDashboard = "/headless",
            jobsModule = "/headless/jobs",
            messagingModule = "/headless/messaging",
            rateLimitingModule = "/headless/rate-limiting",
            clusterModule = "/headless/cluster",
            devInboxModule = builder.Environment.IsDevelopment() ? "/headless/dev-inbox" : null,
            leasesModule = "/headless/leases",
            sequencesModule = "/headless/sequences",
            notificationsModule = "/headless/notifications",
            headlessAuth = "host",
            scenarios = SandboxScenarios.Descriptions,
        }
    )
);

app.MapGet("/sandbox/scenarios", () => Results.Json(SandboxScenarios.Descriptions));

app.MapPost(
    "/sandbox/scenarios/{name}",
    async (string name, [AsParameters] SandboxScenarioServices services, CancellationToken cancellationToken) =>
    {
        if (!string.Equals(name, "all", StringComparison.Ordinal) && !SandboxScenarios.Descriptions.ContainsKey(name))
        {
            return Results.NotFound(
                new { error = $"Unknown scenario '{name}'.", known = SandboxScenarios.Descriptions.Keys }
            );
        }

        try
        {
            var created = await SandboxScenarios.RunAsync(name, services, cancellationToken);
            return Results.Json(new { scenario = name, created });
        }
        catch (SandboxScenarioUnavailableException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
    }
);

if (sandbox.Auth == SandboxAuth.Host)
{
    SandboxHostAuthentication.MapSignInPage(app, "/sandbox/headless-sign-in", "/headless", "Headless dashboard");
}

app.MapHeadlessDashboard();

await app.RunAsync();
