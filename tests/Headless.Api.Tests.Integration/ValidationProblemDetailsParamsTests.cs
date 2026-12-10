// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Headless;
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class ValidationProblemDetailsParamsTests : TestBase
{
    private const string _SubmittedNationalId = "submitted-9f3c-x";

    [Theory]
    [InlineData("/profile")]
    [InlineData("/profile-mvc")]
    public async Task should_return_the_nested_property_error_when_a_validator_refuses_a_nested_object(string path)
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var body = new StringContent(
            """{"name":{},"nationalId":"12345678901234"}""",
            Encoding.UTF8,
            "application/json"
        );

        // when
        using var response = await client.PostAsync(path, body, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        var nameErrors = problem.RootElement.GetProperty("errors").GetProperty("name").EnumerateArray().ToList();
        nameErrors.Should().ContainSingle();
        var parameters = nameErrors[0].GetProperty("params");
        parameters.TryGetProperty("propertyValue", out _).Should().BeFalse();
        parameters.EnumerateObject().Should().OnlyContain(p => p.Value.ValueKind != JsonValueKind.Object);
    }

    [Theory]
    [InlineData("/profile")]
    [InlineData("/profile-mvc")]
    public async Task should_not_echo_the_submitted_value_when_a_validator_refuses_a_field(string path)
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var body = new StringContent(
            $$"""{"name":{"first":"Ada"},"nationalId":"{{_SubmittedNationalId}}"}""",
            Encoding.UTF8,
            "application/json"
        );

        // when
        using var response = await client.PostAsync(path, body, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        var error = problem.RootElement.GetProperty("errors").GetProperty("nationalId").EnumerateArray().Single();
        var parameters = error.GetProperty("params");
        parameters.TryGetProperty("propertyValue", out _).Should().BeFalse();
        parameters.GetProperty("maxLength").GetInt32().Should().Be(14);
        parameters.GetRawText().Should().NotContain(_SubmittedNationalId);
    }

    private async Task<WebApplication> _CreateAppAsync()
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
        // MVC treats a non-nullable property as required and answers 400 before any validator runs; turning that
        // off lets the empty nested object reach the validator, as it does on the Minimal API endpoint.
        builder
            .Services.AddControllers(options =>
                options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true
            )
            .AddApplicationPart(typeof(ProfileController).Assembly);
        builder.Services.AddHeadlessMvcArgumentValidation();
        builder.Services.AddSingleton<IValidator<ProfileRequest>, ProfileRequestValidator>();

        var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
        });
        app.MapHeadlessEndpoints();
        app.MapPost("/profile", (ProfileRequest _) => Results.NoContent()).ValidateArguments();
        app.MapControllers();

        await app.StartAsync(AbortToken);
        return app;
    }
}

public sealed class ProfileName
{
    // Non-nullable on purpose: an empty object binds it to null, and the response serializer refuses to write a null
    // for a non-nullable property, which is how a refused nested object used to break the whole 422 body.
    public string First { get; set; } = null!;
}

public sealed class ProfileRequest
{
    public ProfileName Name { get; set; } = null!;

    public string NationalId { get; set; } = null!;
}

public sealed class ProfileRequestValidator : AbstractValidator<ProfileRequest>
{
    public ProfileRequestValidator()
    {
        RuleFor(x => x.Name).Must(name => name.First is not null);
        RuleFor(x => x.NationalId).Length(14);
    }
}

[ApiController]
[Route("profile-mvc")]
public sealed class ProfileController : ControllerBase
{
    [HttpPost]
    public IActionResult Post(ProfileRequest _)
    {
        return NoContent();
    }
}
