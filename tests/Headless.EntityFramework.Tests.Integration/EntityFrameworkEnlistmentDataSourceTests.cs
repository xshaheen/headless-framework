// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tests.Fixture;

namespace Tests;

[Collection<HeadlessDbContextTestFixture>]
public sealed class EntityFrameworkEnlistmentDataSourceTests(HeadlessDbContextTestFixture fixture) : TestBase
{
    [Fact]
    public async Task should_leave_a_pooled_context_on_its_data_source_after_an_enlisted_call()
    {
        // given - one pooled instance, so the next lease is the context that borrowed the unit's connection
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        services.AddEntityFrameworkUnitOfWork();
        await using var provider = services.BuildServiceProvider();
        var connectionString = fixture.PostgreSql.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var storeFactory = new PooledDbContextFactory<EmptyDbContext>(
            new DbContextOptionsBuilder<EmptyDbContext>().UseNpgsql(dataSource).Options,
            poolSize: 1
        );
        await using var owner = new EmptyDbContext(
            new DbContextOptionsBuilder<EmptyDbContext>().UseNpgsql(connectionString).Options
        );

        // when
        await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                owner,
                (unit, ct) =>
                    EntityFrameworkEnlistment.RunAsync(
                        storeFactory,
                        unit,
                        "the probe store",
                        "probe read",
                        _ReadOneAsync,
                        ct
                    ),
                AbortToken
            );

        // then - without its data source the context would connect from a string that has no password
        await using var next = await storeFactory.CreateDbContextAsync(AbortToken);
        (await _ReadOneAsync(next, AbortToken)).Should().Be(1);
    }

    private static Task<int> _ReadOneAsync(EmptyDbContext db, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<int>($"SELECT 1 AS \"Value\"").SingleAsync(cancellationToken);

    private sealed class EmptyDbContext(DbContextOptions<EmptyDbContext> options) : DbContext(options);
}
