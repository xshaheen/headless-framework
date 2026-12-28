// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless;
using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Proves what a host answers when a handler or middleware sets an error status and writes no body.</summary>
public sealed class BareStatusProblemDetailsTests : TestBase
{
    [Theory]
    [InlineData(405, "Method Not Allowed", null)]
    [InlineData(408, "Request Timeout", "The request timed out.")]
    [InlineData(415, "Unsupported Media Type", null)]
    [InlineData(418, "I'm a teapot", null)]
    [InlineData(422, "Unprocessable Entity", null)]
    [InlineData(429, "Too Many Requests", "Too many requests. Try again later.", "g:rate_limited")]
    [InlineData(500, "unhandled-exception", "An error occurred while processing your request.")]
    [InlineData(
        503,
        "Service Unavailable",
        "The service is temporarily unavailable. Try again later.",
        "g:unavailable"
    )]
    public async Task should_answer_a_problem_with_the_title_of_its_status(
        int status,
        string title,
        string? detail,
        string? code = null
    )
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        foreach (var path in new[] { $"/minimal/{status}", $"/mvc/{status}" })
        {
            // when
            using var response = await client.GetAsync(path, AbortToken);

            // then
            response.StatusCode.Should().Be((HttpStatusCode)status, path);
            (response.Content.Headers.ContentType?.MediaType).Should().Be("application/problem+json", path);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
            var problem = body.RootElement;
            problem.GetProperty("status").GetInt32().Should().Be(status, path);
            problem.GetProperty("title").GetString().Should().Be(title, path);
            problem.GetProperty("instance").GetString().Should().Be(path);
            problem.TryGetProperty("traceId", out _).Should().BeTrue(path);
            problem.TryGetProperty("timestamp", out _).Should().BeTrue(path);
            (problem.TryGetProperty("detail", out var value) ? value.GetString() : null).Should().Be(detail, path);
            (problem.TryGetProperty("error", out var error) ? error.GetProperty("code").GetString() : null)
                .Should()
                .Be(code, path);
        }
    }

    [Theory]
    [InlineData("/minimal/skip")]
    [InlineData("/mvc/skip")]
    public async Task should_keep_the_empty_body_of_an_endpoint_that_skips_status_code_pages(string path)
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // when
        using var response = await client.GetAsync(path, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsByteArrayAsync(AbortToken)).Should().BeEmpty();
    }

    private async Task<WebApplication> _CreateAppAsync()
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddHeadless(options => options.OpenTelemetry.Enabled = false);
        builder.Services.AddControllers().AddApplicationPart(typeof(BareStatusController).Assembly);

        var app = builder.Build();
        app.UseHeadless();
        app.MapHeadlessEndpoints();
        app.MapGet("/minimal/{status:int}", (int status) => TypedResults.StatusCode(status));
        app.MapGet("/minimal/skip", () => TypedResults.StatusCode(404))
            .WithMetadata(new SkipStatusCodePagesAttribute());
        app.MapControllers();
        await app.StartAsync(AbortToken);

        return app;
    }
}

[ApiController]
[Route("mvc")]
public sealed class BareStatusController : ControllerBase
{
    [HttpGet("{status:int}")]
    public void Get(int status)
    {
        Response.StatusCode = status;
    }

    [HttpGet("skip")]
    [SkipStatusCodePages]
    public void Skip()
    {
        Response.StatusCode = StatusCodes.Status404NotFound;
    }
}
