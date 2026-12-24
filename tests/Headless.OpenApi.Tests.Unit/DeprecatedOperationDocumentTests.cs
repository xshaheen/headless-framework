// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.OpenApi;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Pins that the native generator deprecates an obsolete endpoint, for an MVC action and a minimal one.</summary>
public sealed class DeprecatedOperationDocumentTests : TestBase
{
    [Fact]
    public async Task should_mark_only_obsolete_mvc_actions_and_minimal_endpoints_deprecated()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(RetiredController)))
                    );
                builder.Services.AddHeadlessOpenApi();
            },
            app =>
            {
                app.MapControllers();
                app.MapGet("/minimal/current", () => TypedResults.Ok("current"));
                app.MapGet("/minimal/legacy", () => TypedResults.Ok("legacy")).WithMetadata(new ObsoleteAttribute());
            },
            "v1",
            AbortToken
        );

        ((bool?)document.Operation("/retired/legacy", "get")["deprecated"]).Should().BeTrue();
        document.Operation("/retired/current", "get")["deprecated"].Should().BeNull();
        ((bool?)document.Operation("/minimal/legacy", "get")["deprecated"]).Should().BeTrue();
        document.Operation("/minimal/current", "get")["deprecated"].Should().BeNull();
    }
}

[ApiController]
[Route("retired")]
internal sealed class RetiredController : ControllerBase
{
    [HttpGet("current")]
    public string Current() => "current";

    [HttpGet("legacy")]
    [Obsolete("Use the current action.")]
    public string Legacy() => "legacy";
}
