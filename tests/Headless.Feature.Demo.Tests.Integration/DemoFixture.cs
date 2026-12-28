// Copyright (c) Mahmoud Shaheen. All rights reserved.

#region fixture
using System.Net.Http.Headers;
using Headless.Hosting;
using Headless.Messaging.Testing;
using Headless.Permissions;
using Headless.Security;
using Headless.Testing.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shop.Orders;

namespace Tests;

[CollectionDefinition(nameof(DemoCollection))]
public sealed class DemoCollection : ICollectionFixture<DemoFixture>;

/// <summary>Runs the demo host as it ships, on its own SQLite file. Each test works in a tenant of its own.</summary>
public sealed class DemoFixture : IAsyncLifetime
{
    public const string ClerkRole = "clerk";

    private const string _Issuer = "tests";
    private static readonly SymmetricSecurityKey _SigningKey = new(new byte[32]);

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("headless-feature-demo-");

    public DemoFixture()
    {
        App = new HeadlessTestServer<Program>(
            services =>
            {
                services.AddMessagingTestHarness();
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidIssuer = _Issuer,
                        ValidAudience = _Issuer,
                        IssuerSigningKey = _SigningKey,
                        RoleClaimType = UserClaimTypes.Roles,
                    }
                );
            },
            web => web.UseSetting("ConnectionStrings:Shop", $"Data Source={Path.Join(_directory.FullName, "shop.db")}")
        )
        {
            // The job store compares a due time with the database's clock, which is the real one.
            InitialTimeProvider = TimeProvider.System,
        };
    }

    public HeadlessTestServer<Program> App { get; }

    public async ValueTask InitializeAsync() => await App.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }

    /// <summary>A client of a user who holds both order permissions.</summary>
    public async Task<HttpClient> CreateClerkAsync(string? tenantId, CancellationToken cancellationToken)
    {
        await App.ExecuteScopeAsync(
            services =>
                services
                    .GetRequiredService<IPermissionManager>()
                    .SetAndCommitAsync(
                        [OrderPermissions.View, OrderPermissions.Place],
                        PermissionGrantProviderNames.Role,
                        ClerkRole,
                        isGranted: true,
                        cancellationToken
                    ),
            tenantId
        );

        return CreateClient(tenantId, ClerkRole);
    }

    public HttpClient CreateClient(string? tenantId, string? role = null)
    {
        Dictionary<string, object> claims = new(StringComparer.Ordinal)
        {
            [UserClaimTypes.UserId] = Guid.NewGuid().ToString(),
        };

        if (tenantId is not null)
        {
            claims[UserClaimTypes.TenantId] = tenantId;
        }

        if (role is not null)
        {
            claims[UserClaimTypes.Roles] = role;
        }

        var token = new JsonWebTokenHandler().CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = _Issuer,
                Audience = _Issuer,
                Claims = claims,
                SigningCredentials = new SigningCredentials(_SigningKey, SecurityAlgorithms.HmacSha256),
            }
        );

        var client = App.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return client;
    }
}

#endregion
