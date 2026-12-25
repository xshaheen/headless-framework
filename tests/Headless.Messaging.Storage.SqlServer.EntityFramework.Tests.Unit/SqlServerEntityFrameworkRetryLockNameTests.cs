// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Processor;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SqlServerEntityFrameworkRetryLockNameTests : TestBase
{
    private const string _ConnectionString =
        "Server=db;Database=app;Integrated Security=true;TrustServerCertificate=true";

    [Fact]
    public async Task should_use_the_retry_locks_of_a_replica_that_passes_the_connection_string()
    {
        await using var context = _Host(setup => setup.UseSqlServerEntityFramework<LockNameDbContext>());
        await using var connectionString = _Host(setup => setup.UseSqlServer(_ConnectionString));

        _RetryLock(context).Should().Be(_RetryLock(connectionString));
    }

    private static ServiceProvider _Host(Action<MessagingSetupBuilder> useStorage)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<LockNameDbContext>(builder => builder.UseSqlServer(_ConnectionString));
        services.AddHeadlessMessaging(setup =>
        {
            setup.ConfigureStorage(storage => storage.Schema = "billing");
            useStorage(setup);
        });

        return services.BuildServiceProvider();
    }

    private static string _RetryLock(IServiceProvider host) =>
        host.GetRequiredService<MessageNeedToRetryProcessor>()
            .GetLockResourceForTest(MessageType.Publish, MessageLane.Bus);

    private sealed class LockNameDbContext(DbContextOptions<LockNameDbContext> options) : DbContext(options);
}
