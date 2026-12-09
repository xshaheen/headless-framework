// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.AuditLog.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Builds the committed-row counting a scenario constructs by hand, over a meter factory of its own.</summary>
internal static class TestAuditLogMetrics
{
    public static EfAuditLogCommittedRows CommittedRows()
    {
        // The provider lives as long as the meters: the factory disposes them with it.
        var services = new ServiceCollection().AddMetrics().BuildServiceProvider();

        return new EfAuditLogCommittedRows(new AuditLogMetrics(services.GetRequiredService<IMeterFactory>()));
    }
}
