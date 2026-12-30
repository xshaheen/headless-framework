// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework.Testing;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Tenancy;

/// <summary>Proves tenant ownership over strongly typed tenant keys that store the tenant id as a string.</summary>
public abstract class TypedTenantConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : TypedTenantFixture
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await fixture.ResetAsync(AbortToken);
    }

    [Fact]
    public async Task should_insert_principal_before_dependents_when_dependents_are_added_first()
    {
        fixture.CurrentTenant.Id = "tenant-a";
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();

        // No navigation links them: only the modeled relationship can order the inserts.
        db.Add(new TypedMember());
        db.Add(new TypedSetting());
        db.Add(new GenericTypedOrder { TenantId = default });
        db.Add(new GenericTypedHostSetting());
        db.Add(new TypedOrganization { Id = new OrganizationKey("tenant-a") });
        await db.SaveChangesAsync(AbortToken);

        db.ChangeTracker.Clear();
        var member = await db.Set<TypedMember>().Include(x => x.Organization).SingleAsync(AbortToken);
        member.OrganizationId.Should().Be(new OrganizationKey("tenant-a"));
        member.Organization!.Id.Should().Be(member.OrganizationId);
        (await db.Set<TypedSetting>().SingleAsync(AbortToken)).TenantId.Should().Be(new OrganizationKey("tenant-a"));
        (await db.Set<GenericTypedOrder>().SingleAsync(AbortToken))
            .TenantId.Should()
            .Be(new OrganizationKey("tenant-a"));
        (await db.Set<GenericTypedHostSetting>().SingleAsync(AbortToken))
            .TenantId.Should()
            .Be(new OrganizationKey("tenant-a"));
    }

    [Fact]
    public async Task should_reject_dependent_when_its_organization_does_not_exist()
    {
        fixture.CurrentTenant.Id = "tenant-a";
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();
        db.Add(new TypedMember());

        await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task should_change_results_when_tenant_scope_changes_on_one_context()
    {
        await _SeedAsync("tenant-a");
        await _SeedAsync("tenant-b");
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();

        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            fixture.CurrentTenant.Id = tenant;
            (await db.Set<TypedMember>().AsNoTracking().Select(x => x.OrganizationId).ToListAsync(AbortToken))
                .Should()
                .Equal(new OrganizationKey(tenant));
            (await db.Set<TypedSetting>().AsNoTracking().Select(x => x.TenantId).ToListAsync(AbortToken))
                .Should()
                .Equal(new OrganizationKey(tenant));
            (await db.Set<TypedDocument>().AsNoTracking().Select(x => x.Account).ToListAsync(AbortToken))
                .Should()
                .Equal(new AccountId(tenant));
        }
    }

    [Fact]
    public async Task should_return_only_host_rows_without_tenant()
    {
        await _SeedAsync("tenant-a");
        fixture.CurrentTenant.Id = null;
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();
        var host = new TypedSetting();
        var genericHost = new GenericTypedHostSetting();

        using (scope.ServiceProvider.GetRequiredService<ITenantWriteGuardBypass>().BeginBypass())
        {
            db.Add(host);
            db.Add(genericHost);
            await db.SaveChangesAsync(AbortToken);
        }

        db.ChangeTracker.Clear();
        (await db.Set<TypedSetting>().SingleAsync(AbortToken)).Id.Should().Be(host.Id);
        host.TenantId.Should().BeNull();
        (await db.Set<GenericTypedHostSetting>().SingleAsync(AbortToken)).Id.Should().Be(genericHost.Id);
        genericHost.TenantId.Should().BeNull();
        (await db.Set<TypedMember>().ToListAsync(AbortToken)).Should().BeEmpty();
        (await db.Set<GenericTypedOrder>().ToListAsync(AbortToken)).Should().BeEmpty();
        (await db.Set<TypedDocument>().ToListAsync(AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_confine_bulk_operations_to_the_current_tenant()
    {
        await _SeedAsync("tenant-a");
        await _SeedAsync("tenant-b");
        fixture.CurrentTenant.Id = "tenant-a";
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();

        var updated = await db.Set<TypedMember>()
            .ExecuteUpdateAsync(x => x.SetProperty(member => member.Name, "changed"), AbortToken);
        var deleted = await db.Set<TypedDocument>().ExecuteDeleteAsync(AbortToken);

        updated.Should().Be(1);
        deleted.Should().Be(1);
        fixture.CurrentTenant.Id = "tenant-b";
        (await db.Set<TypedMember>().SingleAsync(AbortToken)).Name.Should().Be("original");
        (await db.Set<TypedDocument>().CountAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_reject_adds_that_name_another_tenant()
    {
        await _SeedAsync("tenant-b");
        fixture.CurrentTenant.Id = "tenant-a";

        foreach (
            var entity in new object[]
            {
                new TypedMember { OrganizationId = new OrganizationKey("tenant-b") },
                new TypedSetting { TenantId = new OrganizationKey("tenant-b") },
                new GenericTypedOrder { TenantId = new OrganizationKey("tenant-b") },
                new GenericTypedHostSetting { TenantId = new OrganizationKey("tenant-b") },
                new TypedDocument { Account = new AccountId("tenant-b") },
            }
        )
        {
            await using var scope = fixture.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();
            db.Add(entity);
            await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<CrossTenantWriteException>();
        }
    }

    [Fact]
    public async Task should_reject_unset_struct_key_without_tenant()
    {
        fixture.CurrentTenant.Id = null;
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();

        var save = async () =>
        {
            db.Add(new TypedMember());
            await db.SaveChangesAsync(AbortToken);
        };

        await save.Should().ThrowAsync<MissingTenantContextException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fence_forged_detached_writes_in_sql(bool delete)
    {
        var id = await _SeedAsync("tenant-b");
        fixture.CurrentTenant.Id = "tenant-a";
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();

        // Claiming the current tenant satisfies the in-memory guard, so the generated predicate has to refuse it.
        foreach (
            var forged in new object[]
            {
                new TypedMember { Id = id, OrganizationId = new OrganizationKey("tenant-a") },
                new TypedDocument { Id = id, Account = new AccountId("tenant-a") },
            }
        )
        {
            db.Attach(forged);
            db.Entry(forged).State = delete ? EntityState.Deleted : EntityState.Modified;
            await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<DbUpdateConcurrencyException>();
            db.ChangeTracker.Clear();
        }

        fixture.CurrentTenant.Id = "tenant-b";
        (await db.Set<TypedMember>().SingleAsync(AbortToken)).Name.Should().Be("original");
        (await db.Set<TypedDocument>().SingleAsync(AbortToken)).Name.Should().Be("original");
    }

    [Fact]
    public async Task should_refuse_moving_a_row_to_another_tenant()
    {
        await _SeedAsync("tenant-a");
        await _SeedAsync("tenant-b");
        fixture.CurrentTenant.Id = "tenant-a";
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();
        var member = await db.Set<TypedMember>().SingleAsync(AbortToken);
        member.OrganizationId = new OrganizationKey("tenant-b");

        await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<CrossTenantWriteException>();
    }

    [Fact]
    public async Task should_scope_unique_index_by_the_typed_key()
    {
        await _SeedAsync("tenant-a", code: "shared");
        await _SeedAsync("tenant-b", code: "shared");
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();
        db.GetService<IDesignTimeModel>()
            .Model.FindEntityType(typeof(TypedMember))!
            .GetIndexes()
            .Single(x => x.IsUnique)
            .Properties.Select(x => x.Name)
            .Should()
            .Equal(nameof(TypedMember.Code), nameof(TypedMember.OrganizationId));

        fixture.CurrentTenant.Id = "tenant-a";
        db.Add(new TypedMember { Code = "shared" });
        await db.Invoking(x => x.SaveChangesAsync(AbortToken)).Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task should_pass_the_isolation_assertions()
    {
        var id = await _SeedAsync("tenant-a");
        var world = new TenantWorld(fixture.CurrentTenant);
        await using var scope = fixture.Services.CreateAsyncScope();

        TypedTenantContext create()
        {
            var options = new DbContextOptionsBuilder<TypedTenantContext>();
            fixture.ConfigureOptions(options);
            options.UseApplicationServiceProvider(scope.ServiceProvider);
            return new TypedTenantContext(options.Options);
        }

        await TenantIsolationDbAssertions.ShouldNotSeeAcrossTenantsAsync<TypedMember>(world, create, id, AbortToken);
        await TenantIsolationDbAssertions.ShouldNotSeeAcrossTenantsAsync<TypedSetting>(world, create, id, AbortToken);
        await TenantIsolationDbAssertions.ShouldNotSeeAcrossTenantsAsync<GenericTypedOrder>(
            world,
            create,
            id,
            AbortToken
        );
        await TenantIsolationDbAssertions.ShouldNotSeeAcrossTenantsAsync<GenericTypedHostSetting>(
            world,
            create,
            id,
            AbortToken
        );
        await TenantIsolationDbAssertions.ShouldNotSeeAcrossTenantsAsync<TypedDocument>(world, create, id, AbortToken);
    }

    private async Task<Guid> _SeedAsync(string tenant, string? code = null)
    {
        fixture.CurrentTenant.Id = tenant;
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TypedTenantContext>();
        var id = Guid.NewGuid();
        db.Add(new TypedMember { Id = id, Code = code ?? id.ToString() });
        db.Add(new TypedSetting { Id = id });
        db.Add(new GenericTypedOrder { Id = id, TenantId = default });
        db.Add(new GenericTypedHostSetting { Id = id });
        db.Add(new TypedDocument { Id = id });
        db.Add(new TypedOrganization { Id = new OrganizationKey(tenant) });
        await db.SaveChangesAsync(AbortToken);
        return id;
    }
}
