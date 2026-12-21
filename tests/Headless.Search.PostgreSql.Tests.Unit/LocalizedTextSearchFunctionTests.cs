// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Search;
using Headless.Search.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class LocalizedTextSearchFunctionTests : TestBase
{
    [Fact]
    public void should_render_immutable_idempotent_localized_text_ddl()
    {
        var sql = PostgreSqlLocalizedTextSearchFunction.CreateSql("headless");

        sql.Should().Contain("\"headless\".localized_text_v1(input jsonb) RETURNS text");
        sql.Should().Contain("IMMUTABLE STRICT PARALLEL SAFE");
        sql.Should().Contain("jsonb_typeof(input) = 'object'");
        sql.Should().Contain("ORDER BY e.key COLLATE \"C\"");
        sql.Should().NotContain("CREATE OR REPLACE");

        // Deterministic across repeated calls
        PostgreSqlLocalizedTextSearchFunction.CreateSql("headless").Should().Be(sql);
        PostgreSqlLocalizedTextSearchFunction
            .Call("headless", "Name")
            .Should()
            .Be("\"headless\".localized_text_v1(\"Name\")");
    }

    [Fact]
    public void should_register_localized_text_search_schema_contribution_and_readiness_probe()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSearch(setup =>
            setup.UsePostgreSql("Host=localhost;Database=app;Username=u;Password=p").AddLocalizedTextSearch()
        );

        using var provider = services.BuildServiceProvider();
        var contributions = provider.GetServices<SchemaContribution>().ToList();

        contributions.Should().ContainSingle(c => c.Feature == "LocalizedTextSearch");

        var readiness = new PostgreSqlSearchReadinessOptions().RequireLocalizedTextSearch("custom");
        readiness.Functions.Should().ContainSingle();
        readiness.Functions[0].FunctionName.Should().Be("localized_text_v1");
        readiness.Functions[0].Schema.Should().Be("custom");
        readiness.Functions[0].IsJsonbInput.Should().BeTrue();
    }
}
