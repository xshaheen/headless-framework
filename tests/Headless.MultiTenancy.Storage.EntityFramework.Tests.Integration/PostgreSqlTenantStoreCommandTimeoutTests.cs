// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Tests;

/// <summary>
/// The EF tenant store on a context whose application turned on <c>EnableRetryOnFailure</c>: EF's strategy repeats a
/// transient fault, but no store read that ran past its timeout.
/// </summary>
[Collection<PostgreSqlTenantCatalogFixture>]
public sealed class PostgreSqlTenantStoreCommandTimeoutTests(PostgreSqlTenantCatalogFixture fixture) : TestBase
{
    [Theory]
    [InlineData("identifier")]
    [InlineData("id")]
    [InlineData("all")]
    public async Task should_send_a_read_that_ran_past_its_timeout_once(string operation)
    {
        // given
        await fixture.ResetAsync(AbortToken);
        var interceptor = new CommandTimeoutInterceptor(timeout => new NpgsqlException("Reading failed", timeout));
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddDbContextFactory<TenantCatalogDbContext>(options =>
            options
                .UseNpgsql(fixture.ConnectionString, npgsql => npgsql.EnableRetryOnFailure())
                .AddInterceptors(interceptor)
        );
        builder.Services.AddHeadlessCaching(caching => caching.UseInMemory());
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Catalog(catalog => catalog.UseEntityFramework<TenantCatalogDbContext>())
        );
        using var host = builder.Build();
        var store = host.Services.GetRequiredService<ITenantStore>();
        var directory = host.Services.GetRequiredService<ITenantDirectory>();

        // when
        interceptor.Arm();
        Func<Task> act = operation switch
        {
            "identifier" => async () => await store.FindByIdentifierAsync("acme", AbortToken),
            "id" => async () => await store.FindByIdAsync("ten_1", AbortToken),
            "all" => async () => await directory.GetAllAsync(AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, message: null),
        };

        // then
        (await act.Should().ThrowAsync<NpgsqlException>()).Which.InnerException.Should().BeOfType<TimeoutException>();
        interceptor.Commands.Should().Be(1);
    }
}
