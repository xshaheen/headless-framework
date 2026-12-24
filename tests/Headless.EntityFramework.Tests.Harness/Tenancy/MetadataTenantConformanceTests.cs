// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Tenancy;

public abstract class MetadataTenantConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : MetadataTenantFixture
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await fixture.ResetAsync(AbortToken);
    }

    [Fact]
    public async Task should_filter_clr_and_shadow_rows_using_current_context_and_renamed_column()
    {
        await _SeedAsync("tenant-a");
        await _SeedAsync("tenant-b");
        IModel? firstModel = null;
        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            fixture.CurrentTenant.Id = tenant;
            await using var scope = fixture.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataTenantContext>();
            (await db.Set<TenantRow>().SingleAsync(AbortToken)).Owner.Should().Be(tenant);
            (await db.Set<ShadowTenantRow>().Select(x => EF.Property<string>(x, "TenantId")).SingleAsync(AbortToken))
                .Should()
                .Be(tenant);
            if (firstModel is not null)
            {
                db.Model.Should().BeSameAs(firstModel);
            }

            firstModel = db.Model;
        }
    }

    [Fact]
    public async Task should_return_no_required_tenant_rows_without_tenant_when_read_guard_is_off()
    {
        await _SeedAsync("tenant-a");
        fixture.CurrentTenant.Id = null;
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataTenantContext>();

        (await db.Set<TenantRow>().ToListAsync(AbortToken)).Should().BeEmpty();
        (await db.Set<ShadowTenantRow>().ToListAsync(AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_disable_only_tenant_filter_and_keep_sibling_filter_and_guard()
    {
        await _SeedAsync("tenant-a");
        await _SeedAsync("tenant-b");
        await _SeedAsync("tenant-b", hidden: true);
        fixture.CurrentTenant.Id = "tenant-a";
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataTenantContext>();
        var visible = await db.Set<TenantRow>()
            .IgnoreQueryFilters([HeadlessQueryFilters.MultiTenancyFilter])
            .ToListAsync(AbortToken);
        visible.Should().HaveCount(2).And.OnlyContain(x => !x.Hidden);
        visible.Single(x => string.Equals(x.Owner, "tenant-b", StringComparison.Ordinal)).Name = "compromised";
        await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<CrossTenantWriteException>();
    }

    [Fact]
    public async Task should_stamp_required_shadow_alternate_key_before_add_and_reject_tenant_switch()
    {
        fixture.CurrentTenant.Id = "tenant-a";
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataTenantContext>();
        var row = new ShadowTenantRow();
        db.Add(row);
        db.Entry(row).Property("TenantId").CurrentValue.Should().Be("tenant-a");
        fixture.CurrentTenant.Id = "tenant-b";
        await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<CrossTenantWriteException>();
        db.Entry(row).Property("TenantId").CurrentValue.Should().Be("tenant-a");
        (await db.Set<ShadowTenantRow>().IgnoreQueryFilters().CountAsync(AbortToken)).Should().Be(0);
    }

    [Theory]
    [InlineData(false, false, "tenant-a", "tenant-b")]
    [InlineData(true, false, "tenant-a", "tenant-b")]
    [InlineData(false, true, "tenant-a", "tenant-b")]
    [InlineData(true, true, "tenant-a", "tenant-b")]
    public async Task should_fence_detached_writes_with_both_concurrency_tokens(
        bool delete,
        bool shadow,
        string attacker,
        string victim
    )
    {
        var id = await _SeedAsync(victim);
        fixture.CurrentTenant.Id = attacker;
        await using var scope = fixture.Services.CreateAsyncScope();
        var sql = new List<string>();
        await using var db = _Context(scope.ServiceProvider, sql);
        object crafted;
        if (shadow)
        {
            var row = new ShadowTenantRow { Id = id, Stamp = "victim-stamp" };
            db.Entry(row).Property("TenantId").CurrentValue = attacker;
            db.Attach(row);
            row.Name = "compromised";
            crafted = row;
        }
        else
        {
            var row = new TenantRow
            {
                Id = id,
                Owner = attacker,
                Stamp = "victim-stamp",
            };
            db.Attach(row);
            row.Name = "compromised";
            crafted = row;
        }

        if (delete)
        {
            db.Remove(crafted);
        }

        await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<DbUpdateConcurrencyException>();
        var command = sql.Single(x => x.Contains(delete ? "DELETE FROM" : "UPDATE ", StringComparison.Ordinal));
        var predicate = command[command.IndexOf("WHERE", StringComparison.Ordinal)..];
        predicate.Should().Contain("tenant_key").And.Contain("Stamp");
        db.ChangeTracker.Clear();
        if (shadow)
        {
            (await db.Set<ShadowTenantRow>().IgnoreQueryFilters().SingleAsync(AbortToken)).Name.Should().Be("original");
        }
        else
        {
            (await db.Set<TenantRow>().IgnoreQueryFilters().SingleAsync(AbortToken)).Name.Should().Be("original");
        }
    }

    [Fact]
    public async Task should_keep_tenants_separate_and_scope_selected_uniqueness()
    {
        await _SeedAsync("tenant-a", code: "shared");
        await _SeedAsync("tenant-b", code: "shared");
        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            fixture.CurrentTenant.Id = tenant;
            await using var scope = fixture.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataTenantContext>();
            (await db.Set<TenantRow>().SingleAsync(AbortToken)).Owner.Should().Be(tenant);
            db.Add(new TenantRow { Code = "shared" });
            await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<DbUpdateException>();
        }
    }

    [Fact]
    public async Task should_scope_uniqueness_of_a_complex_type_member()
    {
        await _SeedAsync("tenant-a", city: "Cairo");
        await _SeedAsync("tenant-b", city: "Cairo");
        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            fixture.CurrentTenant.Id = tenant;
            await using var scope = fixture.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataTenantContext>();
            (await db.Set<TenantRow>().SingleAsync(x => x.Address.City == "Cairo", AbortToken))
                .Owner.Should()
                .Be(tenant);
            db.Add(new TenantRow { Address = { City = "Cairo" } });
            var save = await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<DbUpdateException>();
            save.Which.InnerException!.Message.Should().Contain("IX_Rows_Address_City");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fence_owned_only_update_with_root_predicates(bool crafted)
    {
        var id = await _SeedAsync("tenant-b");
        fixture.CurrentTenant.Id = crafted ? "tenant-a" : "tenant-b";
        await using var scope = fixture.Services.CreateAsyncScope();
        var sql = new List<string>();
        await using var db = _Context(scope.ServiceProvider, sql);
        var row = crafted
            ? new TenantRow { Id = id, Owner = "tenant-a" }
            : await db.Set<TenantRow>().SingleAsync(AbortToken);
        if (crafted)
        {
            db.Attach(row);
        }

        row.Detail.Value = "changed";
        db.ChangeTracker.DetectChanges();
        db.Entry(row).State.Should().Be(EntityState.Unchanged);
        if (crafted)
        {
            await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<DbUpdateConcurrencyException>();
        }
        else
        {
            await db.SaveChangesAsync(AbortToken);
        }

        var update = sql.Single(x => x.Contains("UPDATE ", StringComparison.Ordinal));
        update[update.IndexOf("WHERE", StringComparison.Ordinal)..].Should().Contain("tenant_key").And.Contain("Stamp");
        db.ChangeTracker.Clear();
        (await db.Set<TenantRow>().IgnoreQueryFilters().SingleAsync(AbortToken))
            .Detail.Value.Should()
            .Be(crafted ? "original" : "changed");
    }

    [Fact]
    public async Task should_fence_detached_soft_delete_and_preserve_undeleted_victim()
    {
        var id = await _SeedAsync("tenant-b");
        fixture.CurrentTenant.Id = "tenant-a";
        await using var scope = fixture.Services.CreateAsyncScope();
        var sql = new List<string>();
        await using var db = _Context(scope.ServiceProvider, sql);
        var row = new TenantRow
        {
            Id = id,
            Owner = "tenant-a",
            Stamp = "victim-stamp",
        };
        db.Attach(row);
        row.IsDeleted = true;
        await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<DbUpdateConcurrencyException>();
        var update = sql.Single(x => x.Contains("UPDATE ", StringComparison.Ordinal));
        update[update.IndexOf("WHERE", StringComparison.Ordinal)..].Should().Contain("tenant_key").And.Contain("Stamp");
        db.ChangeTracker.Clear();
        var victim = await db.Set<TenantRow>().IgnoreQueryFilters().SingleAsync(AbortToken);
        victim.IsDeleted.Should().BeFalse();
        victim.DeletedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-a ")]
    public async Task should_preserve_consumer_tenant_id_during_stamping_and_persistence(string tenant)
    {
        await _SeedAsync(tenant);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataTenantContext>();
        (await db.Set<TenantRow>().SingleAsync(AbortToken)).Owner.Should().Be(tenant);
        (await db.Set<ShadowTenantRow>().Select(x => EF.Property<string>(x, "TenantId")).SingleAsync(AbortToken))
            .Should()
            .Be(tenant);
        var sql = db.GetService<ISqlGenerationHelper>();
        await db.Database.OpenConnectionAsync(AbortToken);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText =
            $"SELECT {sql.DelimitIdentifier("tenant_key")} FROM {sql.DelimitIdentifier("Rows", fixture.Placement.Schema)}";
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be("stored:" + tenant);
    }

    [Fact]
    public void should_generate_selected_index_without_imposing_tenant_storage_constraints()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataTenantContext>();
        var model = db.GetService<IDesignTimeModel>().Model;
        var operations = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel());
        var tables = operations.OfType<CreateTableOperation>().ToArray();
        tables.Should().HaveCount(3);
        foreach (var table in tables)
        {
            table
                .Columns.Single(x => x.Name is "tenant_key" or nameof(HostTenantRow.TenantId))
                .Collation.Should()
                .BeNull();
            table.CheckConstraints.Should().BeEmpty();
        }

        operations
            .OfType<CreateIndexOperation>()
            .Single(x => string.Equals(x.Name, "TenantCodeIndex", StringComparison.Ordinal))
            .Columns.Should()
            .Equal("Code", "tenant_key");
        operations
            .OfType<CreateIndexOperation>()
            .Single(x => string.Equals(x.Name, "IX_Rows_Address_City", StringComparison.Ordinal))
            .Columns.Should()
            .Equal("Address_City", "tenant_key");
        fixture.MigrationSql.Should().Contain("TenantCodeIndex");
    }

    private MetadataTenantContext _Context(IServiceProvider services, List<string> sql)
    {
        var options = new DbContextOptionsBuilder<MetadataTenantContext>();
        fixture.ConfigureOptions(options);
        options.LogTo(sql.Add, [RelationalEventId.CommandExecuted]);
        options.UseApplicationServiceProvider(services);
        return new MetadataTenantContext(options.Options, fixture.Placement);
    }

    private async Task<Guid> _SeedAsync(string tenant, bool hidden = false, string? code = null, string? city = null)
    {
        fixture.CurrentTenant.Id = tenant;
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataTenantContext>();
        var row = new TenantRow { Hidden = hidden, Code = code ?? Guid.NewGuid().ToString() };
        row.Address.City = city ?? row.Address.City;
        db.Add(row);
        db.Add(new ShadowTenantRow { Id = row.Id });
        await db.SaveChangesAsync(AbortToken);
        return row.Id;
    }
}
