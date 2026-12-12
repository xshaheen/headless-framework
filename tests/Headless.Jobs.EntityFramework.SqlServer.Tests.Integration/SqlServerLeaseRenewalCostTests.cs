// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Data.Common;
using Headless.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

/// <summary>Runs the lease-renewal cost suite against SQL Server, counted by SqlClient's own connection statistics.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerLeaseRenewalCostTests(SqlServerJobsCoordinationFixture fixture)
    : JobsLeaseRenewalCostConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    protected override JobsRoundTripMeter CreateMeter() => new SqlClientRoundTripMeter();

    /// <summary>
    /// Turns statistics on for every connection the Jobs context creates. They count each executed batch and each server
    /// round trip, BEGIN and COMMIT included, so a transaction around a statement shows as round trips beyond its
    /// commands.
    /// </summary>
    private sealed class SqlClientRoundTripMeter : JobsRoundTripMeter
    {
        private readonly ConcurrentQueue<SqlConnection> _connections = new();

        public override DbConnection ConnectionCreated(ConnectionCreatedEventData eventData, DbConnection result)
        {
            if (result is SqlConnection connection)
            {
                connection.StatisticsEnabled = true;
                _connections.Enqueue(connection);
            }

            return result;
        }

        public override async Task<JobsStoreCost> MeasureAsync(Func<Task<JobLeaseRenewalResult>> call)
        {
            var (executionsBefore, roundTripsBefore) = _Totals();
            var result = await call();
            var (executionsAfter, roundTripsAfter) = _Totals();
            _connections.Should().NotBeEmpty("the meter must see the connections the Jobs context creates");

            return new JobsStoreCost(result, executionsAfter - executionsBefore, roundTripsAfter - roundTripsBefore);
        }

        private (long Executions, long RoundTrips) _Totals()
        {
            long executions = 0,
                roundTrips = 0;

            foreach (var connection in _connections)
            {
                IDictionary statistics = connection.RetrieveStatistics();
                executions += _Read(statistics, "PreparedExecs") + _Read(statistics, "UnpreparedExecs");
                roundTrips += _Read(statistics, "ServerRoundtrips");
            }

            return (executions, roundTrips);
        }

        private static long _Read(IDictionary statistics, string name) =>
            statistics[name] is long value
                ? value
                : throw new InvalidOperationException($"SqlClient statistics carry no '{name}'.");
    }
}
