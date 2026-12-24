// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

/// <summary>
/// The storage's "is this unit on my database?" answer, checked at the storage itself against a live Npgsql
/// transaction: a loopback spelling of the same server is accepted, while a database name that differs only by
/// case is refused, because PostgreSQL database names are case-sensitive.
/// </summary>
[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlDeliveryCoordinationTests(PostgreSqlTestFixture fixture) : TestBase
{
    [Fact]
    public async Task should_accept_a_unit_on_the_configured_database()
    {
        var coordination = await _ResolveAsync(fixture.ConnectionString);

        coordination.Status.Should().Be(DeliveryCoordinationStatus.Compatible);
    }

    [Fact]
    public async Task should_accept_a_unit_when_the_configured_host_is_another_loopback_spelling()
    {
        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        builder.Host = _SwapLoopback(builder.Host);

        var coordination = await _ResolveAsync(builder.ConnectionString);

        coordination.Status.Should().Be(DeliveryCoordinationStatus.Compatible);
    }

    [Fact]
    public async Task should_refuse_a_unit_when_the_configured_database_differs_only_by_case()
    {
        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        builder.Database = builder.Database!.ToUpperInvariant();

        var coordination = await _ResolveAsync(builder.ConnectionString);

        coordination.Status.Should().Be(DeliveryCoordinationStatus.Incompatible);
        coordination.Mismatch.Should().Be(DeliveryCoordinationMismatch.Database);
    }

    [Fact]
    public async Task should_accept_a_unit_when_the_configured_source_lists_several_hosts()
    {
        var coordination = await _ResolveAsync(fixture.MultiHostConnectionString);

        coordination.Status.Should().Be(DeliveryCoordinationStatus.Compatible);
    }

    [Fact]
    public async Task should_accept_a_multi_host_unit_when_the_configured_source_lists_the_same_hosts()
    {
        var coordination = await _ResolveAsync(fixture.MultiHostConnectionString, fixture.MultiHostConnectionString);

        coordination.Status.Should().Be(DeliveryCoordinationStatus.Compatible);
    }

    [Fact]
    public async Task should_refuse_a_unit_when_the_multi_host_source_names_another_database()
    {
        var builder = new NpgsqlConnectionStringBuilder(fixture.MultiHostConnectionString) { Database = "other_db" };

        var coordination = await _ResolveAsync(builder.ConnectionString);

        coordination.Status.Should().Be(DeliveryCoordinationStatus.Incompatible);
        coordination.Mismatch.Should().Be(DeliveryCoordinationMismatch.Database);
    }

    [Fact]
    public async Task should_refuse_a_unit_when_the_multi_host_source_does_not_list_the_reached_host()
    {
        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Host = "pg1.invalid,pg2.invalid" };

        var coordination = await _ResolveAsync(builder.ConnectionString);

        coordination.Status.Should().Be(DeliveryCoordinationStatus.Incompatible);
        coordination.Mismatch.Should().Be(DeliveryCoordinationMismatch.Database);
    }

    private async Task<DeliveryCoordination> _ResolveAsync(
        string configuredConnectionString,
        string? unitConnectionString = null
    )
    {
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddLogging();
        services.AddEntityFrameworkUnitOfWork();
        services.AddDbContext<CoordinationDbContext>(options =>
            options.UseNpgsql(unitConnectionString ?? fixture.ConnectionString)
        );
        services.Configure<PostgreSqlOptions>(x => x.ConnectionString = configuredConnectionString);
        services.Configure<MessagingOptions>(x => x.Version = "v1");
        services.AddTestMessagingSchema();
        services.AddSingleton<IMessageSerializer, JsonUtf8Serializer>();
        services.AddSingleton(TimeProvider.System);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CoordinationDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        IDeliveryCoordinationResolver storage = new RelationalDataStorage(
            provider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value.ToStorage(),
            provider.GetRequiredService<IOptions<MessagingOptions>>(),
            TestStorageOptions.For(),
            provider.GetRequiredService<IStorageTableNames>(),
            provider.GetRequiredService<IMessageSerializer>(),
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            TimeProvider.System,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );

        await using var unit = await factory.BeginAsync(db, AbortToken);

        return storage.Resolve(unit);
    }

    private static string _SwapLoopback(string? host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return "127.0.0.1";
        }

        if (string.Equals(host, "127.0.0.1", StringComparison.Ordinal))
        {
            return "localhost";
        }

        // skip: needs a loopback container host, which has a second alias to connect through
        Assert.Skip($"The container host '{host}' is not a loopback address, so there is no alias to swap.");

        return host!;
    }

    /// <summary>A context with no model, used only to open the unit's connection and transaction.</summary>
    private sealed class CoordinationDbContext(DbContextOptions<CoordinationDbContext> options) : DbContext(options);
}
