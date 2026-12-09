// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless;
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Tests;

/// <summary>
/// Pins that each request attribute answers the same on a Minimal API handler under EnforceEndpointAttributes() as on
/// the MVC action that carries it.
/// </summary>
public sealed class EndpointAttributeParityTests : TestBase
{
    public static TheoryData<string> Stacks => ["/parity-minimal", "/parity-mvc"];

    [Theory]
    [MemberData(nameof(Stacks))]
    public async Task should_require_if_match_when_the_handler_is_marked_require_if_match(string stack)
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);
        using var tagged = new HttpRequestMessage(HttpMethod.Put, $"{stack}/if-match");
        tagged.Headers.TryAddWithoutValidation(HeaderNames.IfMatch, "\"revision-42\"");

        // when
        using var missing = await client.PutAsync($"{stack}/if-match", content: null, AbortToken);
        using var accepted = await client.SendAsync(tagged, AbortToken);

        // then
        missing.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        (await missing.Content.ReadAsStringAsync(AbortToken)).Should().Contain("g:if_match_required");
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await accepted.Content.ReadAsStringAsync(AbortToken)).Should().Contain("revision-42");
    }

    [Theory]
    [MemberData(nameof(Stacks))]
    public async Task should_answer_404_when_the_handler_requires_another_environment(string stack)
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync($"{stack}/development-only", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Theory]
    [MemberData(nameof(Stacks))]
    public async Task should_answer_404_when_the_handler_is_blocked_in_this_environment(string stack)
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        using var blocked = await client.GetAsync($"{stack}/not-in-test", AbortToken);
        using var allowed = await client.GetAsync($"{stack}/not-in-production", AbortToken);

        // then
        blocked.StatusCode.Should().Be(HttpStatusCode.NotFound);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [MemberData(nameof(Stacks))]
    public async Task should_vary_by_accept_language_when_the_handler_is_marked(string stack)
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        using var marked = await client.GetAsync($"{stack}/localized", AbortToken);
        using var plain = await client.GetAsync($"{stack}/not-in-production", AbortToken);

        // then
        marked.StatusCode.Should().Be(HttpStatusCode.OK);
        // The handler assigned Vary: Origin outright; the name it set stays, and Accept-Language joins it once.
        _Count(marked, HeaderNames.Origin).Should().Be(1);
        _Count(marked, HeaderNames.AcceptLanguage).Should().Be(1);
        _Count(plain, HeaderNames.AcceptLanguage).Should().Be(0);
    }

    [Fact]
    public async Task should_answer_404_when_a_map_controllers_convention_adds_an_environment_restriction()
    {
        // given
        await using var app = await _CreateAppAsync(controllers: application =>
            application
                .MapControllers()
                .WithMetadata(new RequireEnvironmentAttribute("Development"))
                .EnforceEndpointAttributes()
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/parity-mvc/not-in-production", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_vary_by_accept_language_when_a_map_controllers_convention_adds_the_attribute()
    {
        // given
        await using var app = await _CreateAppAsync(controllers: application =>
            application.MapControllers().WithMetadata(new VaryByAcceptLanguageAttribute()).EnforceEndpointAttributes()
        );
        using var client = _CreateClient(app);

        // when
        using var unmarked = await client.GetAsync("/parity-mvc/not-in-production", AbortToken);
        using var marked = await client.GetAsync("/parity-mvc/localized", AbortToken);

        // then
        unmarked.StatusCode.Should().Be(HttpStatusCode.OK);
        _Count(unmarked, HeaderNames.AcceptLanguage).Should().Be(1);
        _Count(marked, HeaderNames.AcceptLanguage).Should().Be(1);
    }

    [Fact]
    public async Task should_check_if_match_once_on_an_mvc_action_under_the_convention()
    {
        // given
        var checks = 0;
        await using var app = await _CreateAppAsync(
            controllers: application => application.MapControllers().EnforceEndpointAttributes(),
            ifMatchValidator: _ =>
            {
                Interlocked.Increment(ref checks);
                return true;
            }
        );
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/parity-mvc/if-match");
        request.Headers.TryAddWithoutValidation(HeaderNames.IfMatch, "\"revision-42\"");

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        checks.Should().Be(1);
    }

    private static int _Count(HttpResponseMessage response, string token)
    {
        return response.Headers.Vary.Count(value => value.Equals(token, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<WebApplication> _CreateAppAsync(
        Action<WebApplication>? controllers = null,
        Func<EntityTag, bool>? ifMatchValidator = null
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
        });
        builder.Services.AddAuthentication();
        builder.Services.AddControllers().AddApplicationPart(typeof(EndpointAttributeParityController).Assembly);
        builder.Services.AddHeadlessMvcEntityTagConcurrency();
        builder.Services.AddHeadlessMinimalApiEntityTagConcurrency(options =>
        {
            if (ifMatchValidator is not null)
            {
                options.IfMatchValidator = ifMatchValidator;
            }
        });

        var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
        });
        app.MapHeadlessEndpoints();

        var minimal = app.MapGroup("/parity-minimal").EnforceEndpointAttributes();
        minimal.MapPut("/if-match", [RequireIfMatch] (IIfMatchContext ifMatch) => ifMatch.EntityTag!.OpaqueValue);
        minimal.MapGet("/development-only", [RequireEnvironment("Development")] () => "ran");
        minimal.MapGet("/not-in-test", [BlockInEnvironment(EnvironmentNames.Test)] () => "ran");
        minimal.MapGet("/not-in-production", [BlockInEnvironment("Production")] () => "ran");
        minimal.MapGet(
            "/localized",
            [VaryByAcceptLanguage]
            (HttpContext context) =>
            {
                context.Response.Headers.Vary = HeaderNames.Origin;
                return "ran";
            }
        );

        (controllers ?? (static application => application.MapControllers()))(app);

        await app.StartAsync(AbortToken);
        return app;
    }

    private static HttpClient _CreateClient(WebApplication app)
    {
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }
}

[ApiController]
[Route("parity-mvc")]
public sealed class EndpointAttributeParityController : ControllerBase
{
    [HttpPut("if-match")]
    [RequireIfMatch]
    public IActionResult IfMatch([FromServices] IIfMatchContext ifMatch)
    {
        return Content(ifMatch.EntityTag!.OpaqueValue);
    }

    [HttpGet("development-only")]
    [RequireEnvironment("Development")]
    public IActionResult DevelopmentOnly()
    {
        return Content("ran");
    }

    [HttpGet("not-in-test")]
    [BlockInEnvironment(EnvironmentNames.Test)]
    public IActionResult NotInTest()
    {
        return Content("ran");
    }

    [HttpGet("not-in-production")]
    [BlockInEnvironment("Production")]
    public IActionResult NotInProduction()
    {
        return Content("ran");
    }

    [HttpGet("localized")]
    [VaryByAcceptLanguage]
    public IActionResult Localized()
    {
        Response.Headers.Vary = HeaderNames.Origin;
        return Content("ran");
    }
}
