// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Caching;
using Headless.Coordination;
using Headless.DistributedLocks;
using Headless.EntityFramework;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Permissions;
using Headless.Settings;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// The guide card shows its host on in-process providers, and a table gives the replacement of each for a deployed
/// host. This host makes every call of that table, so a renamed or removed member fails the build of this project.
/// </summary>
public sealed partial class DeployedHostTests : TestBase
{
    [Fact]
    public async Task should_build_the_host_of_the_cards_deployment_table()
    {
        // given
        var builder = WebApplication.CreateBuilder();
        _ConfigureDeployedHost(builder);

        // when: nothing connects before the start
        await using var app = builder.Build();

        // then
        app.Services.GetRequiredService<ICache>().Should().NotBeNull();
        app.Services.GetRequiredService<IDistributedLock>().Should().NotBeNull();
        app.Services.GetRequiredService<IBus>().Should().NotBeNull();
        app.Services.GetRequiredService<IDbContextFactory<ShopDbContext>>().Should().NotBeNull();
    }

    [Fact]
    public async Task should_make_every_call_that_the_cards_deployment_table_names()
    {
        // given
        var card = await File.ReadAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "Docs", "card.md"), AbortToken);
        var source = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Docs", "DeployedHostTests.cs"),
            AbortToken
        );

        // when: the second column of the rows below the header
        var calls = card.SkipWhile(line => !line.StartsWith("| Above | A deployed host", StringComparison.Ordinal))
            .Skip(2)
            .TakeWhile(line => line is ['|', ..])
            .SelectMany(row => _Call.Matches(row.Split('|')[2]))
            .Select(match => match.Groups["name"].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // then
        calls.Should().HaveCountGreaterThan(8);
        calls.Should().AllSatisfy(call => source.Should().Contain($".{call}"));
    }

    private static void _ConfigureDeployedHost(WebApplicationBuilder builder)
    {
        builder
            .Services.AddHeadlessDbContext<ShopDbContext>(
                (services, options) =>
                    options.UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("Shop"))
            )
            .AddDomainEvents();
        builder.Services.AddPostgreSqlSql(services =>
            services.GetRequiredService<IConfiguration>().GetConnectionString("Shop") ?? "Host=localhost;Database=shop"
        );
        builder.Services.AddDbContextMigrations<ShopDbContext>();

        // A real one connects as soon as the cache is resolved.
        builder.Services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        builder.Services.AddHeadlessCaching(setup =>
            setup.AddMemoryTier().AddRedisTier(options => options.KeyPrefix = "shop:").UseHybrid().UseRedisBackplane()
        );
        builder.Services.AddHeadlessDistributedLocks(setup => setup.UseRedis());
        builder.Services.AddHeadlessPermissions(setup => setup.UsePostgreSql());
        builder.Services.AddHeadlessSettings(setup => setup.UsePostgreSql());

        builder.Services.AddHeadlessCoordination(coordination =>
        {
            coordination.ConfigureOptions(o => o.ClusterName = "shop");
            coordination.UsePostgreSql();
        });
        builder.Services.AddHeadlessJobs(jobs => jobs.UsePostgreSql());
        builder.Services.AddHeadlessMessaging(setup =>
        {
            setup.UseRabbitMq(options => options.HostName = "localhost");
            setup.UsePostgreSqlEntityFramework<ShopDbContext>();
        });
    }

    private sealed class ShopDbContext(DbContextOptions<ShopDbContext> options) : HeadlessDbContext(options)
    {
        public override string? DefaultSchema => null;
    }

    [GeneratedRegex(@"(?<name>[A-Z]\w+)(?:<\w+>)?\(", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _Call { get; }
}
