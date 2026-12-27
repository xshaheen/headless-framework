// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Headless.Api;
using Headless.Caching;
using Headless.DistributedLocks;
using Headless.Permissions;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tests.Grants;

namespace Tests.Requirements;

/// <summary>
/// One stored grant decides the same permission on a Minimal API endpoint, which names it with a key, and on an MVC
/// action, which names it with a string. The host uses the real registration, manager, and store.
/// </summary>
public sealed class PermissionAuthorizationHttpTests : TestBase
{
    private const string _EditName = "Orders.Edit";
    private const string _User = "alice";
    private const string _SignedIn = "signed-in";

    private static readonly Permission _Edit = new(_EditName);
    private static readonly Permission _Undefined = new("Orders.NobodyDefinedThis");

    private readonly SqliteConnection _database = new(
        $"Data Source=permissions-http-{Guid.NewGuid():N};Mode=Memory;Cache=Shared"
    );

    [Theory]
    [InlineData("/minimal/orders")]
    [InlineData("/mvc/orders")]
    public async Task should_answer_a_granted_caller(string path)
    {
        // given
        await using var app = await _StartAsync();
        await app.Services.GetRequiredService<IPermissionManager>().GrantToUserAndCommitAsync(_Edit, _User, AbortToken);

        // when
        using var response = await _GetAsync(app, path, _User);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/minimal/orders", false)]
    [InlineData("/minimal/orders", true)]
    [InlineData("/minimal/group/orders", false)]
    [InlineData("/mvc/orders", false)]
    [InlineData("/mvc/orders", true)]
    public async Task should_refuse_a_caller_without_the_permission(string path, bool prohibited)
    {
        // given a caller nobody granted the permission, or one it is prohibited for
        await using var app = await _StartAsync();

        if (prohibited)
        {
            await app
                .Services.GetRequiredService<IPermissionManager>()
                .RevokeFromUserAndCommitAsync(_Edit, _User, AbortToken);
        }

        // when
        using var response = await _GetAsync(app, path, _User);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("/minimal/orders")]
    [InlineData("/mvc/orders")]
    public async Task should_challenge_an_anonymous_caller(string path)
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _GetAsync(app, path, user: null);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_refuse_everyone_when_the_permission_is_not_defined()
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _GetAsync(app, "/minimal/undefined", _User);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task should_keep_a_typed_requirement_independent_of_the_policy_name_prefix()
    {
        // given policy names carry a prefix that a permission name does not
        await using var app = await _StartAsync(services =>
            services.Configure<PermissionManagementOptions>(x => x.PolicyNamePrefix = "permission:")
        );
        using var refused = await _GetAsync(app, "/minimal/orders", _User);
        await app.Services.GetRequiredService<IPermissionManager>().GrantToUserAndCommitAsync(_Edit, _User, AbortToken);

        // when
        using var response = await _GetAsync(app, "/minimal/orders", _User);

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/minimal/orders", HttpStatusCode.Forbidden)]
    [InlineData("/minimal/group/orders", HttpStatusCode.Forbidden)]
    [InlineData("/minimal/policy-first/orders", HttpStatusCode.OK)]
    [InlineData("/minimal/policy-last/orders", HttpStatusCode.OK)]
    public async Task should_apply_the_default_policy_unless_the_endpoint_names_one(
        string path,
        HttpStatusCode expected
    )
    {
        // given a caller with the permission and without the tenant the default policy asks for
        await using var app = await _StartAsync(services =>
            services
                .AddAuthorizationBuilder()
                .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireClaim(UserClaimTypes.TenantId).Build())
        );
        await app.Services.GetRequiredService<IPermissionManager>().GrantToUserAndCommitAsync(_Edit, _User, AbortToken);

        // when
        using var response = await _GetAsync(app, path, _User);

        // then
        response.StatusCode.Should().Be(expected);
    }

    [Theory]
    [InlineData("/minimal/policy-first/orders")]
    [InlineData("/minimal/policy-last/orders")]
    public async Task should_require_the_permission_beside_the_policy_the_endpoint_names(string path)
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _GetAsync(app, path, _User);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _database.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    private async Task<WebApplication> _StartAsync(Action<IServiceCollection>? configure = null)
    {
        // The shared in-memory database lives as long as this connection.
        await _database.OpenAsync(AbortToken);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDbContextFactory<EfPermissionGrantRepositoryUnitOfWorkTests.GrantsDbContext>(options =>
            options.UseSqlite(_database.ConnectionString)
        );
        builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
        // The dynamic definition store is off; its lock is never taken.
        builder.Services.AddSingleton(Substitute.For<IDistributedLock>());
        builder.Services.AddPermissionDefinitionProvider<OrdersDefinitionProvider>();
        builder.Services.AddHeadlessPermissions(setup =>
            setup.UseEntityFramework<EfPermissionGrantRepositoryUnitOfWorkTests.GrantsDbContext>()
        );
        builder
            .Services.AddAuthentication(HeaderAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, HeaderAuthenticationHandler>(
                HeaderAuthenticationHandler.SchemeName,
                _ => { }
            );
        builder.Services.AddAuthorizationBuilder().AddPolicy(_SignedIn, policy => policy.RequireAuthenticatedUser());
        builder
            .Services.AddControllers()
            .ConfigureApplicationPartManager(manager =>
            {
                manager.ApplicationParts.Clear();
                manager.FeatureProviders.Add(new OnlyOrdersController());
            });
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.MapGet("/minimal/orders", () => "orders").RequirePermission(_Edit);
        app.MapGroup("/minimal/group").RequirePermission(_Edit).MapGet("/orders", () => "orders");
        app.MapGet("/minimal/undefined", () => "undefined").RequirePermission(_Undefined);
        app.MapGet("/minimal/policy-first/orders", () => "orders")
            .RequireAuthorization(_SignedIn)
            .RequirePermission(_Edit);
        app.MapGet("/minimal/policy-last/orders", () => "orders")
            .RequirePermission(_Edit)
            .RequireAuthorization(_SignedIn);

        if (configure is null)
        {
            app.MapControllers();
        }

        try
        {
            var databases = app.Services.GetRequiredService<
                IDbContextFactory<EfPermissionGrantRepositoryUnitOfWorkTests.GrantsDbContext>
            >();
            await using var database = await databases.CreateDbContextAsync(AbortToken);
            await database.Database.EnsureCreatedAsync(AbortToken);
            await app.StartAsync(AbortToken);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return app;
    }

    private static async Task<HttpResponseMessage> _GetAsync(WebApplication app, string path, string? user)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));

        if (user is not null)
        {
            request.Headers.Add(HeaderAuthenticationHandler.UserHeader, user);
        }

        return await app.GetTestClient().SendAsync(request, AbortToken);
    }

    private sealed class OrdersDefinitionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            context.AddGroup("Orders").AddChild(_Edit);
        }
    }

    private sealed class OnlyOrdersController : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(MvcOrdersController).GetTypeInfo());
        }
    }

    [Route("mvc/orders")]
    public sealed class MvcOrdersController : ControllerBase
    {
        [HttpGet]
        [Authorize(_EditName)]
        public string Get()
        {
            return "orders";
        }
    }

    private sealed class HeaderAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";
        public const string UserHeader = "X-Test-User";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserHeader, out var user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(UserClaimTypes.UserId, user.ToString())], SchemeName);

            return Task.FromResult(
                AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName))
            );
        }
    }
}
