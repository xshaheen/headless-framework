// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable ASP0029 // Experimental, but the resolver chain is what decides whether an endpoint gets a validation filter.

using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Headless;
using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Validation;

namespace Tests;

/// <summary>Proves which endpoints keep ASP.NET Core's validation filter under <c>AddHeadless</c>.</summary>
public sealed class ValidationFilterTests : TestBase
{
    [Theory]
    [InlineData(nameof(_PlainHandler), false)]
    [InlineData(nameof(_RequiredHandler), true)]
    [InlineData(nameof(_RangeHandler), true)]
    public async Task should_offer_a_parameter_for_validation_only_when_an_attribute_on_it_can_be_checked(
        string handler,
        bool expected
    )
    {
        // given - the application never calls AddValidation(), so nothing knows the members of its types
        await using var app = _CreateBuilder().Build();
        var options = app.Services.GetRequiredService<IOptions<ValidationOptions>>().Value;

        // when
        var offered = options.TryGetValidatableParameterInfo(_ParameterOf(handler), out _);

        // then
        offered.Should().Be(expected);
    }

    [Fact]
    public async Task should_check_an_attribute_on_a_handler_parameter()
    {
        // given
        await using var app = await _StartAsync(_CreateBuilder());
        using var client = _CreateClient(app);

        // when
        using var valid = await client.GetAsync("/range?size=10", AbortToken);
        using var invalid = await client.GetAsync("/range?size=11", AbortToken);

        // then
        valid.StatusCode.Should().Be(HttpStatusCode.OK);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("errors").TryGetProperty("size", out _).Should().BeTrue();
        // The body was read, so nothing in the answer may say it could not be.
        body.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        body.RootElement.TryGetProperty("detail", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_check_the_members_of_a_type_when_the_application_adds_validation(bool beforeHeadless)
    {
        // given
        var builder = beforeHeadless ? _CreateBuilder(_AddValidation) : _CreateBuilder();

        if (!beforeHeadless)
        {
            _AddValidation(builder.Services);
        }

        await using var app = await _StartAsync(builder);
        using var client = _CreateClient(app);

        // when
        using var valid = await client.PostAsJsonAsync("/members", new { name = "Contoso" }, AbortToken);
        using var invalid = await client.PostAsJsonAsync("/members", new { name = "" }, AbortToken);

        // then
        valid.StatusCode.Should().Be(HttpStatusCode.OK);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static WebApplicationBuilder _CreateBuilder(Action<IServiceCollection>? before = null)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        before?.Invoke(builder.Services);
        builder.AddHeadless(options => options.OpenTelemetry.Enabled = false);

        return builder;
    }

    // One call site for the whole project: ASP.NET Core's generator stops on a second one.
    private static void _AddValidation(IServiceCollection services) => services.AddValidation();

    private async Task<WebApplication> _StartAsync(WebApplicationBuilder builder)
    {
        var app = builder.Build();
        app.UseHeadless();
        app.MapHeadlessEndpoints();
        app.MapGet("/range", ([Range(1, 10)] int size) => TypedResults.Ok(size));
        app.MapPost("/members", (ValidatedMembers members) => TypedResults.Ok(members.Name));
        await app.StartAsync(AbortToken);

        return app;
    }

    private static HttpClient _CreateClient(WebApplication app) => new() { BaseAddress = new Uri(app.Urls.Single()) };

    private static ParameterInfo _ParameterOf(string handler) =>
        typeof(ValidationFilterTests)
            .GetMethod(handler, BindingFlags.NonPublic | BindingFlags.Static)!
            .GetParameters()
            .Single();

    private static void _PlainHandler(ValidatedMembers members) => _ = members;

    private static void _RequiredHandler([Required] ValidatedMembers members) => _ = members;

    private static void _RangeHandler([Range(1, 10)] int size) => _ = size;

    public sealed record ValidatedMembers
    {
        [Required]
        public string? Name { get; init; }
    }
}
