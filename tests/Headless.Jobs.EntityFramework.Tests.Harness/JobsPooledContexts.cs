// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Looks into the pool of a host's Jobs contexts.</summary>
internal static class JobsPooledContexts
{
    /// <summary>
    /// Checks that no context went back to the pool with an open it never paired with a close. EF Core keeps the count
    /// of a pooled context, so the next caller's query would hold its connection until that caller is done with the
    /// context.
    /// </summary>
    /// <remarks>
    /// Leasing this many at once reaches every context that one operation returned, as long as the host runs little else.
    /// </remarks>
    public static async Task ShouldHoldNoConnectionAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var factory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        var leased = new List<JobsDbContext>();

        try
        {
            for (var i = 0; i < 8; i++)
            {
                var db = await factory.CreateDbContextAsync(cancellationToken);
                leased.Add(db);
                await db.Set<TimeJobEntity>().AnyAsync(cancellationToken);
            }

            leased
                .Select(db => db.Database.GetDbConnection().State)
                .Should()
                .AllBeEquivalentTo(ConnectionState.Closed, "a query must give its connection back when it ends");
        }
        finally
        {
            foreach (var db in leased)
            {
                await db.DisposeAsync();
            }
        }
    }
}
