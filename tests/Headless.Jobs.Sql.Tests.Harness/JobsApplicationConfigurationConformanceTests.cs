// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Coordination;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// An application keeps its own EF Core context, which maps no Jobs entity, beside the raw-SQL store: one unit of work
/// over that context commits or rolls back its rows, a published message, and a scheduled job together.
/// </summary>
public abstract class JobsApplicationConfigurationConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsApplicationConfigurationFixture
{
    private static readonly DateTimeOffset _DueAt = new(2035, 4, 5, 12, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual Task application_message_and_scheduled_job_share_transaction(bool commit) =>
        _ShareTransactionAsync<ApplicationContext>(
            services => services.AddDbContext<ApplicationContext>(fixture.ConfigureStore),
            commit
        );

    // The Jobs write runs on the connection the context opened, whether or not the context came from a pool.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public virtual Task headless_application_context_shares_transaction(bool pooled, bool commit) =>
        _ShareTransactionAsync<HeadlessApplicationContext>(
            services =>
            {
                if (pooled)
                {
                    services.AddHeadlessDbContextPool<HeadlessApplicationContext>(fixture.ConfigureStore);
                }
                else
                {
                    services.AddHeadlessDbContext<HeadlessApplicationContext>(fixture.ConfigureStore);
                }
            },
            commit
        );

    // EF refuses a transaction begun outside a retrying execution strategy, so the unit that carries the Jobs write
    // has to be the one the context's own strategy runs.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual Task retrying_application_context_shares_transaction(bool commit) =>
        _ShareTransactionAsync<ApplicationContext>(
            services => services.AddDbContext<ApplicationContext>(fixture.ConfigureRetryingStore),
            commit
        );

    // A running node beside a retrying application context: the startup seed writes a cron definition, and a
    // scheduled job is claimed, run, and completed by the background scheduler.
    [Fact]
    public virtual async Task retrying_application_context_seeds_and_runs_jobs()
    {
        await using var host = await _StartApplicationHostAsync<ApplicationContext>(
            "application-retrying",
            services => services.AddDbContext<ApplicationContext>(fixture.ConfigureRetryingStore),
            disableBackgroundServices: false,
            configureJobs: static jobs => jobs.AddModule<SeededCronJobsModule>()
        );

        (await fixture.CountCronJobsAsync(AbortToken)).Should().Be(1);

        Guid jobId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            jobId = await scope
                .ServiceProvider.GetRequiredService<IJobScheduler>()
                .ScheduleAsync(
                    new CoordinatedFacadeRequest(Guid.NewGuid(), "retrying"),
                    FixedInstants.LongPast,
                    AbortToken
                );
        }

        (await _WaitForTerminalStatusAsync(jobId)).Should().BeOneOf(JobsScenarioReads.Success);
    }

    // A raw-connection unit owns the transaction, so the enlisted Jobs write joins it and never meets the
    // application context's retrying strategy.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task retrying_application_context_enlists_in_connection_unit(bool commit)
    {
        await using var host = await _StartApplicationHostAsync<ApplicationContext>(
            "application-retrying-connection",
            services => services.AddDbContext<ApplicationContext>(fixture.ConfigureRetryingStore)
        );

        var sentinel = new InvalidOperationException("rollback connection unit");
        var operation = () =>
            fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, unit, _, _, ct) =>
                {
                    await unit.Jobs.ScheduleAsync(
                        new CoordinatedFacadeRequest(Guid.NewGuid(), "connection unit"),
                        _DueAt,
                        ct
                    );
                    if (!commit)
                    {
                        throw sentinel;
                    }
                },
                AbortToken
            );

        await _RunCommitOrRollbackAsync(operation, commit, sentinel);
        (await fixture.CountTimeJobsAsync(AbortToken)).Should().Be(commit ? 1 : 0);
    }

    // AddDbContext and AddHeadlessDbContext register scoped DbContextOptions by default, and a Development host
    // validates scopes, so neither the singleton Jobs store nor an enlisted write may resolve them from the root.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual Task scoped_options_application_context_runs_under_scope_validation(bool headless) =>
        headless
            ? _RunUnderScopeValidationAsync<HeadlessApplicationContext>(services =>
                services.AddHeadlessDbContext<HeadlessApplicationContext>(fixture.ConfigureStore)
            )
            : _RunUnderScopeValidationAsync<ApplicationContext>(services =>
                services.AddDbContext<ApplicationContext>(fixture.ConfigureStore)
            );

    // A schedule that joins no unit commits alone by contract, so a consumer on a raw-connection inbox may call it even
    // though the application's Headless context refuses its own save there.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task headless_application_context_schedules_alone_inside_a_raw_inbox(bool pooled)
    {
        await using var host = await _StartApplicationHostAsync<HeadlessApplicationContext>(
            "application-raw-inbox",
            services =>
            {
                if (pooled)
                {
                    services.AddHeadlessDbContextPool<HeadlessApplicationContext>(fixture.ConfigureStore);
                }
                else
                {
                    services.AddHeadlessDbContext<HeadlessApplicationContext>(fixture.ConfigureStore);
                }
            }
        );
        await using var scope = host.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<HeadlessApplicationContext>();

        // The marker is internal to the unit-of-work package, which grants this harness no access.
        var rawInbox = Type.GetType(
            "Headless.UnitOfWork.Internal.RawInboxAttempt, Headless.UnitOfWork",
            throwOnError: true
        )!;
        const BindingFlags anyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var refusal = (string)rawInbox.GetField("RefusalMessage", anyStatic)!.GetRawConstantValue()!;

        using ((IDisposable)rawInbox.GetMethod("Enter", anyStatic)!.Invoke(obj: null, parameters: null)!)
        {
            await scope
                .ServiceProvider.GetRequiredService<IJobScheduler>()
                .ScheduleAsync(new CoordinatedFacadeRequest(Guid.NewGuid(), "raw inbox"), _DueAt, AbortToken);

            var command = () => context.SaveChangesAsync(AbortToken);
            await command.Should().ThrowAsync<InvalidOperationException>().WithMessage(refusal);
        }

        (await fixture.CountTimeJobsAsync(AbortToken)).Should().Be(1);
    }

    private async Task _RunUnderScopeValidationAsync<TContext>(Action<IServiceCollection> registerContext)
        where TContext : DbContext
    {
        await using var host = await _StartApplicationHostAsync<TContext>(
            "application-scope-validation",
            registerContext,
            development: true
        );

        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope
                .ServiceProvider.GetRequiredService<IJobScheduler>()
                .ScheduleAsync(new CoordinatedFacadeRequest(Guid.NewGuid(), "autonomous"), _DueAt, AbortToken);
        }

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unit, _, _, ct) =>
            {
                await unit.Jobs.ScheduleAsync(new CoordinatedFacadeRequest(Guid.NewGuid(), "enlisted"), _DueAt, ct);
            },
            AbortToken
        );

        (await fixture.CountTimeJobsAsync(AbortToken)).Should().Be(2);
    }

    private async Task<StartedJobsHost> _StartApplicationHostAsync<TContext>(
        string clusterName,
        Action<IServiceCollection> registerContext,
        bool disableBackgroundServices = true,
        bool development = false,
        Action<IServiceCollection>? configureServices = null,
        Action<JobsOptionsBuilder>? configureJobs = null
    )
        where TContext : DbContext
    {
        await fixture.ResetDatabaseAsync(AbortToken);
        var builder = development
            ? Host.CreateApplicationBuilder(
                new HostApplicationBuilderSettings { EnvironmentName = Environments.Development }
            )
            : Host.CreateApplicationBuilder(
                new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
            );
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        registerContext(builder.Services);
        fixture.ConfigureSharedConnection(builder.Services);
        fixture.ConfigureUnitOfWork(builder.Services);
        builder.Services.AddEntityFrameworkUnitOfWork();

        // Coordination is registered before Jobs, which requires a provider at registration time.
        builder.Services.AddHeadlessCoordination(setup =>
        {
            fixture.ConfigureCoordination(setup);
            setup.ConfigureOptions(options => options.ClusterName = clusterName);
        });
        builder.Services.AddHeadlessJobs(jobs =>
        {
            if (disableBackgroundServices)
            {
                jobs.DisableBackgroundServices();
            }

            jobs.DefaultFailurePolicy<NoRetryFailurePolicy>().AddModule<CoordinatedJobsModule>();
            configureJobs?.Invoke(jobs);
            fixture.ConfigureSharedJobsStore(jobs);
        });
        configureServices?.Invoke(builder.Services);
        builder.Services.AddDeployStepsOnStartup();

        var handle = new StartedJobsHost(builder.Build(), started: false);
        try
        {
            await JobsCoordinationFixtureExtensions.CreateContextTablesAsync<TContext>(handle.Host, AbortToken);
            await handle.Host.StartAsync(AbortToken);
            handle.MarkStarted();
            return handle;
        }
        catch
        {
            await handle.DisposeAsync();
            throw;
        }
    }

    private static async Task _RunCommitOrRollbackAsync(
        Func<Task> operation,
        bool commit,
        InvalidOperationException sentinel
    )
    {
        if (commit)
        {
            await operation();
        }
        else
        {
            (await operation.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(sentinel);
        }
    }

    private Task<JobStatus> _WaitForTerminalStatusAsync(Guid jobId) =>
        // The background scheduler completes the job on its own loop, so the test observes the row until it reaches
        // a terminal status or the budget runs out and the last status is reported.
        Eventually.UntilAsync(
            async cancellationToken => (JobStatus)(await fixture.ReadTimeJobAsync(jobId, cancellationToken)).Status,
            JobsScenarioReads.IsTerminal,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100),
            cancellationToken: AbortToken
        );

    private async Task _ShareTransactionAsync<TContext>(Action<IServiceCollection> registerContext, bool commit)
        where TContext : DbContext
    {
        await using var host = await _StartApplicationHostAsync<TContext>(
            "application-dx",
            registerContext,
            configureServices: services =>
                services.AddHeadlessMessaging(messaging =>
                {
                    messaging.UseInMemory();
                    fixture.ConfigureMessagingStorage(messaging);
                })
        );

        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var context = services.GetRequiredService<TContext>();
        context.Model.FindEntityType(typeof(TimeJobEntity)).Should().BeNull("the application maps no Jobs entity");
        context.Model.FindEntityType(typeof(CronJobEntity)).Should().BeNull("the application maps no Jobs entity");
        var request = new CoordinatedFacadeRequest(Guid.NewGuid(), "application transaction");
        var dueAt = new DateTimeOffset(2035, 4, 5, 12, 30, 0, TimeSpan.FromHours(3));

        var sentinel = new InvalidOperationException("rollback application transaction");
        var scheduledId = Guid.Empty;
        var unitOfWorkFactory = services.GetRequiredService<IUnitOfWorkFactory>();
        var operation = async () =>
            await unitOfWorkFactory.RunAsync(
                context,
                async (unit, ct) =>
                {
                    context.Add(new ApplicationProbe { Id = request.Id });
                    await context.SaveChangesAsync(ct);
                    // The enlisted surface: an IBus publish here would write a standalone row that survives
                    // the rollback this test forces.
                    await unit.Outbox.PublishAsync(
                        CommittedTopic.FromRuntimeName<ApplicationMessage>("ApplicationMessage"),
                        new ApplicationMessage(request.Id),
                        ct
                    );
                    scheduledId = await unit.Jobs.ScheduleAsync(request, dueAt, ct);
                    if (!commit)
                    {
                        throw sentinel;
                    }
                },
                cancellationToken: AbortToken
            );

        await _RunCommitOrRollbackAsync(operation, commit, sentinel);

        await using var readScope = host.Services.CreateAsyncScope();
        var readContext = readScope.ServiceProvider.GetRequiredService<TContext>();
        var expectedRows = commit ? 1 : 0;
        (await readContext.Set<ApplicationProbe>().CountAsync(AbortToken)).Should().Be(expectedRows);
        (await fixture.CountTimeJobsAsync(AbortToken)).Should().Be(expectedRows);
        (await fixture.CountPublishedMessagesAsync(host.Services, AbortToken)).Should().Be(expectedRows);
        if (commit)
        {
            var job = await host.Persistence.GetTimeJobByIdAsync(scheduledId, AbortToken);
            job!.ScheduledAt.Should().BeCloseTo(dueAt, TimeSpan.FromMicroseconds(1));
        }
    }

    private static void _MapProbe(ModelBuilder modelBuilder) =>
        modelBuilder
            .Entity<ApplicationProbe>()
            .ToTable("ApplicationProbe", HeadlessStorageDefaults.Schema)
            .HasKey(x => x.Id);

    private sealed class ApplicationContext(DbContextOptions<ApplicationContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            _MapProbe(modelBuilder);
        }
    }

    private sealed class HeadlessApplicationContext(DbContextOptions<HeadlessApplicationContext> options)
        : HeadlessDbContext(options)
    {
        public override string? DefaultSchema => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            _MapProbe(modelBuilder);
        }
    }

    /// <summary>One code-defined cron function, so the startup seed writes a definition row.</summary>
    private sealed class SeededCronJobsModule : IJobsModule
    {
        private const string _FunctionName = "Application_Retrying_Seeded_Cron";

        // Once a year, so the seeded definition never fires while a test runs.
        private const string _CronExpression = "0 0 0 1 1 *";

        private SeededCronJobsModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [_FunctionName] = new JobFunctionRegistration
                    {
                        CronExpression = _CronExpression,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.LongRunning,
                        Delegate = (_, _, _) => Task.FromResult(Result.Success),
                        MaxConcurrency = 1,
                    },
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [_FunctionName] = new(_FunctionName, null, _CronExpression, JobPriority.LongRunning, 1),
                }
            );
        }
    }

    private sealed class ApplicationProbe
    {
        public Guid Id { get; set; }
    }

    private sealed record ApplicationMessage(Guid Id);
}
