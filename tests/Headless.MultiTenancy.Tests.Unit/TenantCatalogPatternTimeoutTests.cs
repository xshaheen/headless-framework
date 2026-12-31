// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Caching;
using Headless.MultiTenancy;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed partial class TenantCatalogPatternTimeoutTests : TestBase
{
    // Overlapping alternatives over a run that cannot match: over 10^12 backtracking paths, so the timeout fires
    // however fast or idle the machine is.
    [GeneratedRegex("^(a|aa)+$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1)]
    private static partial Regex _CatastrophicPattern { get; }

    private static readonly string _Identifier = new string('a', 60) + "!";

    [Fact]
    public async Task should_return_invalid_and_warn_once_per_host_without_the_identifier_when_the_pattern_times_out()
    {
        // given
        using var logs = new RecordingLoggerProvider();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().AddProvider(logs);
        builder.Services.AddHeadlessCaching(caching => caching.UseInMemory());
        builder.AddHeadlessTenancy(tenancy =>
            tenancy.Catalog(catalog =>
                catalog
                    .ConfigureOptions(options => options.IdentifierPattern = _CatastrophicPattern)
                    .UseInMemory(_ => { })
            )
        );
        using var host = builder.Build();

        async Task<TenantResolutionOutcome> resolveInNewScopeAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();

            return await scope
                .ServiceProvider.GetRequiredService<ITenantCatalogService>()
                .ResolveAsync(_Identifier, AbortToken);
        }

        // when — the service is scoped, so two scopes stand for two requests
        var first = await resolveInNewScopeAsync();
        var second = await resolveInNewScopeAsync();

        // then
        first.Kind.Should().Be(TenantResolutionKind.Invalid);
        second.Kind.Should().Be(TenantResolutionKind.Invalid);

        var entry = logs
            .Entries.Should()
            .ContainSingle(e => e.EventId.Name == "HEADLESS_TENANT_IDENTIFIER_PATTERN_TIMEOUT")
            .Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Message.Should().Contain(_CatastrophicPattern.ToString()).And.NotContain("aaa");
        entry.Exception.Should().BeNull();
    }
}
