// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs;

/// <summary>The read-only readiness probe of the job store: it connects and writes nothing.</summary>
internal static class JobsStorageHealthCheck
{
    public static void Register(IServiceCollection services, RelationalJobsProvider provider)
    {
        services.AddHeadlessHealthCheck(
            provider.HealthCheckName,
            // Shared: on the application's own database it folds into that database's dbcontext- or sql- check.
            HeadlessHealthCheckResource.Shared(serviceProvider =>
            {
                using var connection = serviceProvider.GetRequiredService<RelationalJobsStorage>().CreateConnection();

                return HeadlessHealthCheckResource.DatabaseKey(provider.ProviderName, connection.ConnectionString);
            }),
            static async (serviceProvider, cancellationToken) =>
            {
                var storage = serviceProvider.GetRequiredService<RelationalJobsStorage>();

                // Microsoft.Data.Sqlite opens synchronously, so the probe leaves the caller's thread first.
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                await using var connection = storage.CreateConnection();

                try
                {
                    await SqlCancellation
                        .ObserveAsync(connection.OpenAsync(cancellationToken), cancellationToken)
                        .ConfigureAwait(false);

                    // A pooled connection opens without contacting the server, so only a round trip proves it is there.
                    await using var ping = connection.CreateCommand();
                    ping.CommandText = "SELECT 1";
                    await SqlCancellation
                        .ObserveAsync(ping.ExecuteScalarAsync(cancellationToken), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (DbException exception)
                {
                    throw new InvalidOperationException("The Jobs store cannot connect to its database.", exception);
                }
            },
            HeadlessHealthCheckTags.Jobs,
            HeadlessHealthCheckTags.Database
        );
    }
}
