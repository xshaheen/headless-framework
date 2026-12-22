// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tests.Fixture;

namespace Tests;

/// <summary>
/// Pins the host's enum naming in the columns of a real engine, where a collection is a native array (PostgreSQL) or JSON
/// (SQL Server) and a filter is compared by the database.
/// </summary>
public abstract class EnumNamingIntegrationTestBase : TestBase
{
    protected abstract string ReadRowSql { get; }

    /// <summary>The raw text of a collection column holding <c>InProgress</c> and <c>Done</c>.</summary>
    protected abstract string StoredCollection(EnumStorageNaming storage);

    protected abstract Task<Action<DbContextOptionsBuilder>> CreateDatabaseAsync(CancellationToken cancellationToken);

    [Theory]
    [InlineData(EnumStorageNaming.SamePolicy, "in_progress")]
    [InlineData(EnumStorageNaming.MemberName, "InProgress")]
    public async Task should_store_filter_and_read_back_the_spelling_the_host_chose(
        EnumStorageNaming storage,
        string expected
    )
    {
        // given
        var configure = await CreateDatabaseAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDbContext<ParcelDbContext>(options =>
        {
            configure(options);
            // Each naming needs its own EF Core internal provider, and EF Core fails the process past twenty cached ones.
            options.EnableServiceProviderCaching(false);
        });
        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, storage);
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<ParcelDbContext>();
            await writer.Database.EnsureCreatedAsync(AbortToken);
            writer.Add(
                new Parcel
                {
                    Id = Guid.NewGuid(),
                    State = ParcelState.InProgress,
                    States = [ParcelState.InProgress, ParcelState.Done],
                    Kind = EnumStorageNaming.SamePolicy,
                    Document = new ParcelDocument { State = ParcelState.InProgress },
                }
            );

            // when
            await writer.SaveChangesAsync(AbortToken);
        }

        // then
        await using var readScope = provider.CreateAsyncScope();
        var db = readScope.ServiceProvider.GetRequiredService<ParcelDbContext>();
        var row = await db.Database.SqlQueryRaw<string>(ReadRowSql).SingleAsync(AbortToken);
        row.Should().Be($"{expected}|{StoredCollection(storage)}|SamePolicy|{expected}");

        var parcels = db.Set<Parcel>();
        ParcelState[] wanted = [ParcelState.InProgress, ParcelState.Done];
        (await parcels.CountAsync(x => x.State == ParcelState.InProgress, AbortToken)).Should().Be(1);
        (await parcels.CountAsync(x => x.State == ParcelState.Done, AbortToken)).Should().Be(0);
        (await parcels.CountAsync(x => wanted.Contains(x.State), AbortToken)).Should().Be(1);
        (await parcels.CountAsync(x => x.States.Contains(ParcelState.Done), AbortToken)).Should().Be(1);
        (await parcels.CountAsync(x => x.Document.State == ParcelState.InProgress, AbortToken)).Should().Be(1);

        var parcel = await parcels.SingleAsync(AbortToken);
        parcel.State.Should().Be(ParcelState.InProgress);
        parcel.States.Should().Equal(ParcelState.InProgress, ParcelState.Done);
        parcel.Kind.Should().Be(EnumStorageNaming.SamePolicy);
        parcel.Document.State.Should().Be(ParcelState.InProgress);
    }

    public enum ParcelState
    {
        Done = 0,
        InProgress = 1,
    }

    public sealed class ParcelDocument
    {
        public ParcelState State { get; set; }
    }

    public sealed class Parcel : Entity<Guid>
    {
        public ParcelState State { get; set; }

        public List<ParcelState> States { get; set; } = [];

        public EnumStorageNaming Kind { get; set; }

        public ParcelDocument Document { get; set; } = new();
    }

    public sealed class ParcelDbContext(DbContextOptions<ParcelDbContext> options) : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Parcel>().ComplexProperty(x => x.Document, document => document.ToJson());
        }
    }
}

[Collection<HeadlessDbContextTestFixture>]
public sealed class PostgreSqlEnumNamingIntegrationTests(HeadlessDbContextTestFixture fixture)
    : EnumNamingIntegrationTestBase
{
    protected override string ReadRowSql =>
        """SELECT concat_ws('|', "State", "States"::text, "Kind", "Document"->>'State') AS "Value" FROM "Parcel" """;

    protected override string StoredCollection(EnumStorageNaming storage) =>
        storage == EnumStorageNaming.SamePolicy ? "{in_progress,done}" : "{1,0}";

    protected override async Task<Action<DbContextOptionsBuilder>> CreateDatabaseAsync(
        CancellationToken cancellationToken
    )
    {
        var database = fixture.PostgreSql.DerivedDatabaseName($"enum_{Guid.NewGuid():N}");
        await fixture.PostgreSql.CreateDatabaseAsync(database, cancellationToken);
        var connectionString = fixture.PostgreSql.ConnectionStringFor(database);

        return options => options.UseNpgsql(connectionString);
    }
}

[Collection<SqlServerLocalizedTextCollection>]
public sealed class SqlServerEnumNamingIntegrationTests(SqlServerLocalizedTextFixture fixture)
    : EnumNamingIntegrationTestBase
{
    protected override string ReadRowSql =>
        """SELECT CONCAT_WS('|', [State], [States], [Kind], JSON_VALUE([Document], '$.State')) AS [Value] FROM [Parcel]""";

    protected override string StoredCollection(EnumStorageNaming storage) =>
        storage == EnumStorageNaming.SamePolicy ? """["in_progress","done"]""" : "[1,0]";

    protected override async Task<Action<DbContextOptionsBuilder>> CreateDatabaseAsync(
        CancellationToken cancellationToken
    )
    {
        var database = fixture.DerivedDatabaseName($"enum_{Guid.NewGuid():N}");
        await fixture.CreateDatabaseAsync(database, cancellationToken);
        var connectionString = fixture.ConnectionStringFor(database);

        return options => options.UseSqlServer(connectionString);
    }
}
