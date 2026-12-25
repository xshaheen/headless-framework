// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Claims;
using System.Text;
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Caching;
using Headless.DistributedLocks;
using Headless.EntityFramework;
using Headless.Features;
using Headless.Hosting;
using Headless.Idempotency;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Security;
using Headless.Settings;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Headless.Request.Benchmarks;

internal enum CacheMode
{
    Memory,
    Redis,
    Hybrid,
}

/// <summary>
/// One application host with every feature a typical request uses. Each endpoint reads and writes the same JSON and
/// adds one component to <c>/authenticated</c>, so a component's cost is the difference between two endpoints of one
/// host. <c>/order</c> is the whole request.
/// </summary>
internal static class RequestHost
{
    private const string _Issuer = "https://benchmark.invalid";

    private static readonly SymmetricSecurityKey _Key = new(Encoding.ASCII.GetBytes(new string('k', 64)));

    private static readonly CacheEntryOptions _CatalogCache = new() { Duration = TimeSpan.FromHours(1) };

    public static async Task<WebApplication> StartAsync(CacheMode mode, BenchmarkServers servers, int tenants)
    {
        // Test keeps HTTPS redirection and HSTS out: loopback serves plain HTTP.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.Configuration.AddInMemoryCollection([new("Logging:LogLevel:Default", "Warning")]);
        builder.WebHost.ConfigureKestrel(static kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.AddHeadless(options =>
        {
            options.Validation.RequireMapHeadlessEndpoints = false;
            options.Validation.RequireStatusCodesRewriter = false;
        });
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Http(http => http.ResolveFromClaims()).EntityFramework(ef => ef.GuardTenantWrites())
        );
        _AddServices(builder.Services, mode, servers);

        var app = builder.Build();
        app.UseHeadless();
        app.UseRouting();
        app.UseAuthentication();
        app.UseHeadlessTenancy();
        app.UseAuthorization();
        app.UseHeadlessHttpIdempotency();
        _MapEndpoints(app);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PlainOrdersDbContext>().Database.EnsureCreatedAsync();
        }

        await app.StartAsync();
        await _GrantAsync(app.Services, tenants);

        return app;
    }

    public static int Port(WebApplication app)
    {
        var address = app
            .Services.GetRequiredService<IServer>()
            .Features.GetRequiredFeature<IServerAddressesFeature>()
            .Addresses.Single();

        return new Uri(address).Port;
    }

    /// <summary>A signed token for a user of <paramref name="tenant"/>, who holds the role the grants name.</summary>
    public static string Token(int tenant)
    {
        return new JsonWebTokenHandler().CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = _Issuer,
                Audience = _Issuer,
                Subject = new ClaimsIdentity([
                    new Claim(UserClaimTypes.UserId, "user-" + _TenantId(tenant)),
                    new Claim(UserClaimTypes.Roles, Names.Role),
                    new Claim(UserClaimTypes.TenantId, _TenantId(tenant)),
                ]),
                SigningCredentials = new SigningCredentials(_Key, SecurityAlgorithms.HmacSha256),
            }
        );
    }

    private static string _TenantId(int tenant) => string.Create(CultureInfo.InvariantCulture, $"tenant-{tenant}");

    private static void _AddServices(IServiceCollection services, CacheMode mode, BenchmarkServers servers)
    {
        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = _Issuer,
                    ValidAudience = _Issuer,
                    IssuerSigningKey = _Key,
                    NameClaimType = UserClaimTypes.UserId,
                    RoleClaimType = UserClaimTypes.Roles,
                };
            });
        services.AddAuthorization();

        services.AddSingleton(servers.Redis);
        services.AddHeadlessCaching(setup =>
        {
            switch (mode)
            {
                case CacheMode.Memory:
                    setup.UseInMemory();
                    break;
                case CacheMode.Redis:
                    setup.UseRedis(options => options.ConnectionMultiplexer = servers.Redis);
                    break;
                default:
                    setup.AddMemoryTier();
                    setup.AddRedisTier(options => options.ConnectionMultiplexer = servers.Redis);
                    setup.UseHybrid();
                    setup.UseRedisBackplane();
                    break;
            }
        });
        services.AddHeadlessDistributedLocks(setup => setup.UseRedis());

        services.AddPostgreSqlSql(servers.ConnectionString);
        services.AddHeadlessPermissions(setup => setup.UsePostgreSql());
        services.AddHeadlessFeatures(setup => setup.UsePostgreSql());
        services.AddHeadlessSettings(setup => setup.UsePostgreSql());
        services.AddHeadlessIdempotency(setup => setup.UsePostgreSql());
        services.AddHeadlessHttpIdempotency(_ => { });
        services.AddPermissionDefinitionProvider<OrderDefinitions>();
        services.AddFeatureDefinitionProvider<OrderDefinitions>();
        services.AddSettingDefinitionProvider<OrderDefinitions>();

        services.AddEntityFrameworkUnitOfWork();
        services
            .AddHeadlessDbContext<OrdersDbContext>(options => options.UseNpgsql(servers.ConnectionString))
            .AddDomainEvents();
        services
            .AddHeadlessDbContextPool<PooledOrdersDbContext>(options => options.UseNpgsql(servers.ConnectionString))
            .AddDomainEvents();
        services.AddDbContext<PlainOrdersDbContext>(options => options.UseNpgsql(servers.ConnectionString));
        services.AddDeployStepsOnStartup();
    }

    private static async Task _GrantAsync(IServiceProvider services, int tenants)
    {
        await using var scope = services.CreateAsyncScope();
        var permissions = scope.ServiceProvider.GetRequiredService<IPermissionManager>();
        var features = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        var currentTenant = scope.ServiceProvider.GetRequiredService<ICurrentTenant>();

        for (var i = 0; i < tenants; i++)
        {
            var tenant = _TenantId(i);

            using (currentTenant.Change(tenant))
            {
                await permissions.GrantToRoleAsync([Names.ReadPermission, Names.EditPermission], Names.Role);
                await features.GrantToTenantAsync(Names.Feature, tenant);
                await settings.SetForTenantAsync(Names.Setting, "EUR", tenant);
            }
        }
    }

    private static void _MapEndpoints(IEndpointRouteBuilder app)
    {
        app.MapPost("/anonymous", (CreateOrder order) => TypedResults.Ok(_View(order)));
        app.MapPost("/authenticated", (CreateOrder order) => TypedResults.Ok(_View(order))).RequireAuthorization();
        app.MapPost("/idempotent", (CreateOrder order) => TypedResults.Ok(_View(order))).RequireAuthorization();
        app.MapPost("/permissions", (CreateOrder order) => TypedResults.Ok(_View(order)))
            .RequireAuthorization(Names.ReadPermission, Names.EditPermission);
        app.MapPost("/feature", (CreateOrder order) => TypedResults.Ok(_View(order)))
            .RequireAuthorization(policy => policy.RequireAuthenticatedUser().RequireFeatures(Names.Feature));

        app.MapPost("/setting", async (CreateOrder order, ISettingManager settings, CancellationToken ct) =>
            {
                var currency = await settings.GetAsync(Names.Setting, cancellationToken: ct);

                return TypedResults.Ok(_View(order, currency.Value));
            })
            .RequireAuthorization();

        app.MapPost("/cached", async (CreateOrder order, ICache cache, ICurrentTenant tenant, CancellationToken ct) =>
            {
                await _ReadCatalogAsync(cache, tenant, ct);

                return TypedResults.Ok(_View(order));
            })
            .RequireAuthorization();

        app.MapPost("/locked", async (CreateOrder order, IDistributedLock locks, CancellationToken ct) =>
            {
                await using var lease = await locks.AcquireAsync("orders", cancellationToken: ct);

                return TypedResults.Ok(_View(order));
            })
            .RequireAuthorization();

        app.MapPost(
                "/save",
                async (CreateOrder order, OrdersDbContext db, IUnitOfWorkFactory factory, CancellationToken ct) =>
                    TypedResults.Ok(await _SaveAsync(order, db, factory, ct))
            )
            .RequireAuthorization();

        app.MapPost(
                "/save-pooled",
                async (CreateOrder order, PooledOrdersDbContext db, IUnitOfWorkFactory factory, CancellationToken ct) =>
                    TypedResults.Ok(await _SaveAsync(order, db, factory, ct))
            )
            .RequireAuthorization();

        app.MapPost("/save-without-unit", async (CreateOrder order, OrdersDbContext db, CancellationToken ct) =>
            {
                db.Add(_Entity(order));
                await db.SaveChangesAsync(ct);

                return TypedResults.Ok(_View(order));
            })
            .RequireAuthorization();

        app.MapPost(
                "/save-plain",
                async (
                    CreateOrder order,
                    PlainOrdersDbContext db,
                    ICurrentTenant tenant,
                    TimeProvider clock,
                    CancellationToken ct
                ) =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(ct);
                    var entity = _Entity(order);
                    entity.TenantId = tenant.Id;
                    entity.CreatedAt = clock.GetUtcNow();
                    db.Add(entity);
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);

                    return TypedResults.Ok(_View(order));
                }
            )
            .RequireAuthorization();

        app.MapPost(
                "/order",
                async (
                    CreateOrder order,
                    ISettingManager settings,
                    ICache cache,
                    ICurrentTenant tenant,
                    OrdersDbContext db,
                    IUnitOfWorkFactory factory,
                    CancellationToken ct
                ) =>
                {
                    var currency = await settings.GetAsync(Names.Setting, cancellationToken: ct);
                    await _ReadCatalogAsync(cache, tenant, ct);

                    return TypedResults.Ok(
                        await _SaveAsync(order, db, factory, ct) with
                        {
                            Currency = currency.Value!,
                        }
                    );
                }
            )
            .RequireAuthorization(Names.ReadPermission, Names.EditPermission)
            .RequireAuthorization(policy => policy.RequireFeatures(Names.Feature));
    }

    private static async Task _ReadCatalogAsync(
        ICache cache,
        ICurrentTenant tenant,
        CancellationToken cancellationToken
    )
    {
        await cache.GetOrAddAsync(
            "catalog:" + tenant.Id,
            static _ => ValueTask.FromResult<Catalog?>(new Catalog("Standard", [1.5m, 2.5m, 3.5m, 4.5m])),
            _CatalogCache,
            cancellationToken
        );
    }

    private static Task<OrderView> _SaveAsync(
        CreateOrder order,
        HeadlessOrdersDbContext db,
        IUnitOfWorkFactory factory,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync(
            db,
            async (_, ct) =>
            {
                db.Add(_Entity(order));
                await db.SaveChangesAsync(ct);

                return _View(order);
            },
            cancellationToken
        );
    }

    private static Order _Entity(CreateOrder order)
    {
        return new Order
        {
            Id = Guid.CreateVersion7(),
            CustomerName = order.CustomerName,
            Amount = order.Amount,
        };
    }

    private static OrderView _View(CreateOrder order, string? currency = null)
    {
        return new OrderView(Guid.Empty, order.CustomerName, order.Amount, order.Tags, currency ?? "USD");
    }
}
