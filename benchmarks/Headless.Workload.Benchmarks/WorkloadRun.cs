// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Benchmarks;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Headless.Workload.Benchmarks;

internal enum WorkloadScenario
{
    /// <summary>An EF Core save inside a unit of work.</summary>
    Save,

    /// <summary>The same save plus an outbox message, until its transactional consumer finishes.</summary>
    Message,

    /// <summary>A job from its enqueue until its handler finishes.</summary>
    Job,

    /// <summary>The same save plus a job enqueued in its unit of work, until the job's handler finishes.</summary>
    JobInUnit,
}

/// <summary>
/// Runs whole operations through a real host on a throwaway database. The transport is in memory, so every statement
/// counted belongs to the framework's own storage.
/// </summary>
internal static class WorkloadRun
{
    private static readonly TimeSpan _OperationTimeout = TimeSpan.FromSeconds(60);

    // The handler returns before the row's last state is written, and nothing signals that write, so the tail gets a
    // fixed time to land before the counters are read.
    private static readonly TimeSpan _SettleTime = TimeSpan.FromSeconds(2);

    public static async Task<IReadOnlyList<ScenarioResult>> MeasureAsync(
        BenchmarkEngine engine,
        IReadOnlyList<WorkloadScenario> scenarios,
        WorkloadRunOptions options
    )
    {
        var database = await BenchmarkDatabase.CreateAsync(engine).ConfigureAwait(false);
        await using var _ = database.ConfigureAwait(false);
        await ServerStatements.PrepareAsync(database).ConfigureAwait(false);

        // One pool for EF Core and every store, as an application that shares its data source runs. Null on SQL Server,
        // which pools by connection string. Declared before the host, so the host stops using it first.
        using var dataSource =
            engine == BenchmarkEngine.PostgreSql ? NpgsqlDataSource.Create(database.ConnectionString) : null;

        using var host = _BuildHost(database, dataSource, options.Concurrency);
        var scope = host.Services.CreateAsyncScope();

        await using (scope.ConfigureAwait(false))
        {
            await scope
                .ServiceProvider.GetRequiredService<WorkloadDbContext>()
                .Database.EnsureCreatedAsync()
                .ConfigureAwait(false);
        }

        await host.StartAsync().ConfigureAwait(false);

        // The history copies finished rows, so each kind of row must exist first.
        foreach (var scenario in Enum.GetValues<WorkloadScenario>())
        {
            await _RunAsync(host.Services, scenario, operations: 300, concurrency: 8).ConfigureAwait(false);
        }

        await Task.Delay(_SettleTime).ConfigureAwait(false);
        await WorkloadHistory.FillAsync(database, options.HistoryRows).ConfigureAwait(false);

        if (options.SetupSql is { } setupSql)
        {
            await WorkloadHistory.ExecuteAsync(database, setupSql).ConfigureAwait(false);
        }

        var results = new List<ScenarioResult>(scenarios.Count);

        foreach (var scenario in scenarios)
        {
            var result = await _MeasureAsync(host.Services, database, scenario, options).ConfigureAwait(false);
            result.Print(Console.Out);
            results.Add(result);
        }

        await host.StopAsync().ConfigureAwait(false);

        return results;
    }

    private static async Task<ScenarioResult> _MeasureAsync(
        IServiceProvider services,
        BenchmarkDatabase database,
        WorkloadScenario scenario,
        WorkloadRunOptions options
    )
    {
        // One pass first, so compilation and query caching stay out of the measured one.
        await _RunAsync(services, scenario, Math.Max(50, options.Operations / 5), options.Concurrency)
            .ConfigureAwait(false);
        await Task.Delay(_SettleTime).ConfigureAwait(false);
        await ServerStatements.ResetAsync(database).ConfigureAwait(false);

        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var startedAt = Stopwatch.GetTimestamp();
        var latencies = await _RunAsync(services, scenario, options.Operations, options.Concurrency)
            .ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(startedAt);
        await Task.Delay(_SettleTime).ConfigureAwait(false);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        var statements = await ServerStatements.ReadAsync(database).ConfigureAwait(false);

        return new ScenarioResult(
            ScenarioResult.NameOf(scenario, database.Provider, options.Concurrency),
            latencies,
            elapsed,
            allocated,
            statements
        );
    }

    private static async Task<TimeSpan[]> _RunAsync(
        IServiceProvider services,
        WorkloadScenario scenario,
        int operations,
        int concurrency
    )
    {
        var latencies = new TimeSpan[operations];
        await Parallel
            .ForEachAsync(
                Enumerable.Range(0, operations),
                new ParallelOptions { MaxDegreeOfParallelism = concurrency },
                async (index, cancellationToken) =>
                    latencies[index] = await _RunOneAsync(services, scenario, cancellationToken).ConfigureAwait(false)
            )
            .ConfigureAwait(false);

        return latencies;
    }

    private static async Task<TimeSpan> _RunOneAsync(
        IServiceProvider services,
        WorkloadScenario scenario,
        CancellationToken cancellationToken
    )
    {
        var tracker = services.GetRequiredService<CompletionTracker>();
        var scope = services.CreateAsyncScope();
        await using var _ = scope.ConfigureAwait(false);
        var id = Guid.CreateVersion7();
        var completion = tracker.Track(id);

        if (scenario == WorkloadScenario.Job)
        {
            await scope
                .ServiceProvider.GetRequiredService<IJobScheduler>()
                .EnqueueAsync(new ProcessOrder(id), cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return await completion.WaitAsync(_OperationTimeout, cancellationToken).ConfigureAwait(false);
        }

        var db = scope.ServiceProvider.GetRequiredService<WorkloadDbContext>();
        await scope
            .ServiceProvider.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                db,
                async (unit, token) =>
                {
                    db.Orders.Add(new WorkloadOrder { Id = id, Number = "order" });
                    await db.SaveChangesAsync(token).ConfigureAwait(false);

                    if (scenario == WorkloadScenario.Message)
                    {
                        await unit
                            .Outbox.EnqueueAsync(OrderPlaced.Topic, new OrderPlaced(id), cancellationToken: token)
                            .ConfigureAwait(false);
                    }
                    else if (scenario == WorkloadScenario.JobInUnit)
                    {
                        await unit
                            .Jobs.EnqueueAsync(new ProcessOrder(id), cancellationToken: token)
                            .ConfigureAwait(false);
                    }
                },
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);

        if (scenario == WorkloadScenario.Save)
        {
            tracker.Complete(id);
        }

        return await completion.WaitAsync(_OperationTimeout, cancellationToken).ConfigureAwait(false);
    }

    private static IHost _BuildHost(BenchmarkDatabase database, NpgsqlDataSource? dataSource, int concurrency)
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Environments.Development }
        );
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.Services.AddSingleton<CompletionTracker>();
        if (dataSource is not null)
        {
            builder.Services.AddPostgreSqlSql(dataSource);
        }
        else
        {
            builder.Services.AddSqlServerSql(database.ConnectionString);
        }

        builder.Services.AddDbContext<WorkloadDbContext>(db =>
        {
            if (dataSource is not null)
            {
                db.UseNpgsql(dataSource);
            }
            else
            {
                db.UseSqlServer(database.ConnectionString);
            }
        });

        builder.Services.AddModule<WorkloadModule>();
        builder.Services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            // One consumer behind many callers would measure the queue in front of it instead of the framework.
            setup.Tune("workload.order-placed", consumer =>
                consumer.Concurrency((byte)Math.Min(concurrency, byte.MaxValue))
            );

            if (dataSource is not null)
            {
                setup.UsePostgreSqlEntityFramework<WorkloadDbContext>();
            }
            else
            {
                setup.UseSqlServerEntityFramework<WorkloadDbContext>();
            }
        });
        builder.Services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, MessageLanes.Queue));

        builder.Services.AddHeadlessCoordination(coordination =>
        {
            coordination.ConfigureOptions(o => o.ClusterName = "workload");

            if (dataSource is not null)
            {
                coordination.UsePostgreSql();
            }
            else
            {
                coordination.UseSqlServer();
            }
        });
        builder.Services.AddHeadlessJobs(jobs =>
        {
            if (dataSource is not null)
            {
                jobs.UsePostgreSql();
            }
            else
            {
                jobs.UseSqlServer();
            }
        });
        builder.Services.AddEntityFrameworkUnitOfWork();
        builder.Services.AddDeployStepsOnStartup();

        return builder.Build();
    }
}
