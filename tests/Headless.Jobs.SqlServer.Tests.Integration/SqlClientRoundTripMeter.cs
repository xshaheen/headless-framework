// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// Turns statistics on for every connection the store opens. They count each executed batch and each server round
/// trip, BEGIN and COMMIT included, so a transaction around a statement shows as round trips beyond its commands.
/// </summary>
internal sealed class SqlClientRoundTripMeter : JobsRoundTripMeter
{
    private readonly ConcurrentQueue<SqlConnection> _connections = new();

    public override void ConnectionOpening(DbConnection connection)
    {
        if (connection is SqlConnection sqlConnection)
        {
            sqlConnection.StatisticsEnabled = true;
            _connections.Enqueue(sqlConnection);
        }
    }

    public override async Task<JobsStoreCost<TResult>> MeasureAsync<TResult>(Func<Task<TResult>> call)
    {
        var (executionsBefore, roundTripsBefore) = _Totals();
        var cost = await base.MeasureAsync(call);
        var (executionsAfter, roundTripsAfter) = _Totals();
        _connections.Should().NotBeEmpty("the meter must see the connections the store opens");

        return cost with
        {
            Commands = executionsAfter - executionsBefore,
            RoundTrips = roundTripsAfter - roundTripsBefore,
        };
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
