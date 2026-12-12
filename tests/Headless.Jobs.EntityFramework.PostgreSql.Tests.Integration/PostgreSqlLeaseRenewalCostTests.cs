// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Jobs;

namespace Tests;

/// <summary>Runs the lease-renewal cost suite against PostgreSQL, counted from Npgsql's command tracing.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlLeaseRenewalCostTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsLeaseRenewalCostConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    protected override JobsRoundTripMeter CreateMeter() => new NpgsqlCommandMeter();

    /// <summary>
    /// Counts the commands Npgsql traces in the measured call's own async flow, so tests running in parallel add
    /// nothing. Npgsql traces no transaction: BEGIN rides on the next command and COMMIT is untraced, so round trips
    /// come from the SQL Server run of the same code path.
    /// </summary>
    private sealed class NpgsqlCommandMeter : JobsRoundTripMeter
    {
        private static readonly AsyncLocal<NpgsqlCommandMeter?> _Measuring = new();
        private readonly ActivityListener _listener;
        private long _commands;

        public NpgsqlCommandMeter()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = static source => string.Equals(source.Name, "Npgsql", StringComparison.Ordinal),
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = static activity =>
                {
                    if (_Measuring.Value is { } meter)
                    {
                        Interlocked.Increment(ref meter._commands);
                    }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public override async Task<JobsStoreCost> MeasureAsync(Func<Task<JobLeaseRenewalResult>> call)
        {
            Interlocked.Exchange(ref _commands, 0);
            _Measuring.Value = this;

            try
            {
                var result = await call();

                return new JobsStoreCost(result, Interlocked.Read(ref _commands), RoundTrips: null);
            }
            finally
            {
                _Measuring.Value = null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _listener.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
