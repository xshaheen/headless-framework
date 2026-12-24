// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Tests;

public sealed class TenantModelConventionTests : TestBase
{
    [Fact]
    public async Task should_fail_the_model_build_naming_the_entity_when_the_app_declares_its_own_tenant_filter()
    {
        // given
        await using var connection = await _OpenAsync();

        // when: the context builds its model when it is constructed
        var build = async () =>
        {
            await using var db = new OwnTenantFilterDbContext(_Options<OwnTenantFilterDbContext>(connection));
            _ = db.Model;
        };

        // then
        await build
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(TenantLedger)}*{HeadlessQueryFilters.MultiTenancyFilter}*another name*");
    }

    [Fact]
    public async Task should_keep_the_tenant_filter_when_the_convention_runs_twice_on_one_model()
    {
        // given
        await using var connection = await _OpenAsync();
        await using var db = new TwiceConventionDbContext(_Options<TwiceConventionDbContext>(connection));

        // when
        var filter = db
            .Model.FindEntityType(typeof(TenantLedger))!
            .FindDeclaredQueryFilter(HeadlessQueryFilters.MultiTenancyFilter);

        // then
        filter.Should().NotBeNull();
        filter!.Expression!.Body.ToString().Should().Contain("TenantId");
    }

    private static async Task<SqliteConnection> _OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private static DbContextOptions<TContext> _Options<TContext>(SqliteConnection connection)
        where TContext : DbContext
    {
        return new DbContextOptionsBuilder<TContext>().UseSqlite(connection).Options;
    }

    public sealed class TenantLedger : Entity<Guid>
    {
        public decimal Balance { get; set; }
    }

    private sealed class OwnTenantFilterDbContext(DbContextOptions options) : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<TenantLedger>()
                .IsTenantOwned()
                .HasQueryFilter(HeadlessQueryFilters.MultiTenancyFilter, x => x.Balance >= 0);
        }
    }

    // Registering the Headless conventions twice runs the tenant convention twice on the same model.
    private sealed class TwiceConventionDbContext(DbContextOptions options) : HeadlessDbContext(options)
    {
        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<TenantLedger>().IsTenantOwned();
        }

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            base.ConfigureConventions(configurationBuilder);
            base.ConfigureConventions(configurationBuilder);
        }
    }
}
