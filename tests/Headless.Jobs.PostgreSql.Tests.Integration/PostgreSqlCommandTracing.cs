// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Tests;

/// <summary>
/// Data sources whose commands and commits reach a <see cref="JobsCommandInterceptor" />. Npgsql publishes no event
/// before a commit, so <see cref="PostgreSqlJobsCoordinationFixture" /> makes the server refuse one instead.
/// </summary>
internal static class PostgreSqlCommandTracing
{
    private const string _CommandProperty = "jobs.tests.command";
    private const string _InterceptorProperty = "jobs.tests.interceptor";

    static PostgreSqlCommandTracing()
    {
        // Npgsql creates no activity, and so calls no enrichment callback, until something samples its source.
#pragma warning disable CA2000 // The listener lives as long as the test process.
        ActivitySource.AddActivityListener(
            new ActivityListener
            {
                ShouldListenTo = static source => string.Equals(source.Name, "Npgsql", StringComparison.Ordinal),
                Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = static activity =>
                {
                    if (
                        activity.GetCustomProperty(_InterceptorProperty) is JobsCommandInterceptor interceptor
                        && activity.GetCustomProperty(_CommandProperty) is DbCommand command
                    )
                    {
                        interceptor.CommandExecuted(command);
                    }
                },
            }
        );
#pragma warning restore CA2000
    }

    public static NpgsqlDataSource CreateDataSource(string connectionString, JobsCommandInterceptor interceptor)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.ConfigureTracing(tracing =>
            tracing.ConfigureCommandEnrichmentCallback(
                (activity, command) =>
                {
                    activity.SetCustomProperty(_InterceptorProperty, interceptor);
                    activity.SetCustomProperty(_CommandProperty, command);
                    // Throwing here stops the command before Npgsql sends it.
                    interceptor.CommandExecuting(command);
                }
            )
        );
#pragma warning disable CA2000 // The factory holds nothing to release.
        builder.UseLoggerFactory(new CommitLoggerFactory(interceptor));
#pragma warning restore CA2000

        return builder.Build();
    }

    // Npgsql logs a commit after the server confirmed it, on the flow that committed, so a throw loses the answer.
    private sealed class CommitLoggerFactory(JobsCommandInterceptor interceptor) : ILoggerFactory, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (formatter(state, exception).StartsWith("Committed transaction", StringComparison.Ordinal))
            {
                interceptor.Committed();
            }
        }
    }
}
