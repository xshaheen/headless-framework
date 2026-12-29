// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.EntityFramework;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Proves on each engine that changes a rolled-back save left pending are stored by the next one. Neither engine hands
/// out a rolled-back key again, and SQL Server refuses a key the application sends for an identity column.
/// </summary>
public abstract class RepeatedSaveTests(IRepeatedSaveFixture fixture) : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_store_an_audited_entity_when_its_save_is_repeated_after_a_rollback(
        bool addsToSavingContext
    )
    {
        // given
        var store = new RecordingStore(addsToSavingContext);
        await using var provider = fixture.CreateProvider(store);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketDbContext>();
        await db.Database.EnsureCreatedAsync(AbortToken);
        var subject = $"adds to the saving context: {addsToSavingContext}";
        var ticket = new Ticket { Subject = subject };
        db.Add(ticket);

        await using (var transaction = await db.Database.BeginTransactionAsync(AbortToken))
        {
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, AbortToken);
            await transaction.RollbackAsync(AbortToken);
        }

        store.Saved.Clear();

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        var stored = await db.Tickets.AsNoTracking().SingleAsync(x => x.Subject == subject, AbortToken);
        var key = stored.Id.ToString(CultureInfo.InvariantCulture);
        ticket.Id.Should().Be(stored.Id);
        store.Saved.Should().ContainSingle().Which.EntityId.Should().Be(key);
        var auditRows = await db.TicketAudits.CountAsync(x => x.EntityId == key, AbortToken);
        auditRows.Should().Be(addsToSavingContext ? 1 : 0);
    }

    private sealed class RecordingStore(bool addsToSavingContext) : IAuditLogStore
    {
        public List<AuditLogEntryData> Saved { get; } = [];

        public bool AddsToSavingContext => addsToSavingContext;

        public IReadOnlyList<IAuditLogStoreEntry> Save(IReadOnlyList<AuditLogEntryData> entries, object savingContext)
        {
            Saved.AddRange(entries);

            if (!addsToSavingContext)
            {
                return [.. entries.Select(static _ => NoopEntry.Instance)];
            }

            var db = (TicketDbContext)savingContext;

            return [.. entries.Select(x => new AddedRow(db.Add(new TicketAudit { EntityId = x.EntityId ?? "" })))];
        }

        public Task<IReadOnlyList<IAuditLogStoreEntry>> SaveAsync(
            IReadOnlyList<AuditLogEntryData> entries,
            object savingContext,
            CancellationToken cancellationToken = default
        )
        {
            return Task.FromResult(Save(entries, savingContext));
        }
    }

    private sealed class AddedRow(EntityEntry<TicketAudit> row) : IAuditLogStoreEntry
    {
        public void DiscardPendingChanges()
        {
            row.State = EntityState.Detached;
        }

        public void ReleaseAfterCommit()
        {
            row.State = EntityState.Detached;
        }
    }

    private sealed class NoopEntry : IAuditLogStoreEntry
    {
        public static readonly NoopEntry Instance = new();

        public void DiscardPendingChanges() { }

        public void ReleaseAfterCommit() { }
    }
}

public interface IRepeatedSaveFixture
{
    ServiceProvider CreateProvider(IAuditLogStore store);
}

public sealed class Ticket
{
    public int Id { get; set; }

    public string Subject { get; set; } = "";
}

public sealed class TicketAudit
{
    public int Id { get; set; }

    public string EntityId { get; set; } = "";
}

public sealed class TicketDbContext(DbContextOptions<TicketDbContext> options) : HeadlessDbContext(options)
{
    public DbSet<Ticket> Tickets => Set<Ticket>();

    public DbSet<TicketAudit> TicketAudits => Set<TicketAudit>();

    public override string? DefaultSchema => null;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Ticket>().IsAudited();
    }

    internal static ServiceProvider CreateProvider(IAuditLogStore store, Action<DbContextOptionsBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<AuditLogOptions>(static options => options.IsEnabled = true);
        services.AddSingleton(store);
        services.AddHeadlessDbContext<TicketDbContext>(configure);

        return services.BuildServiceProvider();
    }
}

public sealed class PostgreSqlRepeatedSaveFixture : HeadlessPostgreSqlFixture, IRepeatedSaveFixture
{
    public ServiceProvider CreateProvider(IAuditLogStore store)
    {
        return TicketDbContext.CreateProvider(store, options => options.UseNpgsql(ConnectionString));
    }
}

public sealed class SqlServerRepeatedSaveFixture : HeadlessSqlServerFixture, IRepeatedSaveFixture
{
    public ServiceProvider CreateProvider(IAuditLogStore store)
    {
        return TicketDbContext.CreateProvider(store, options => options.UseSqlServer(ConnectionString));
    }
}

public sealed class PostgreSqlRepeatedSaveTests(PostgreSqlRepeatedSaveFixture fixture)
    : RepeatedSaveTests(fixture),
        IClassFixture<PostgreSqlRepeatedSaveFixture>;

public sealed class SqlServerRepeatedSaveTests(SqlServerRepeatedSaveFixture fixture)
    : RepeatedSaveTests(fixture),
        IClassFixture<SqlServerRepeatedSaveFixture>;
