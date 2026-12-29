// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Http;
using Headless.Testing;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class ProblemDetailsTests : TestBase
{
    private static readonly DateTimeOffset _ServerNow = new(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);

    #region Endpoint Not Found (Middleware rewriter)

    /*
     * {
     *   "type" : "https://tools.ietf.org/html/rfc9110#section-15.5.5",
     *   "title" : "endpoint-not-found",
     *   "status" : 404,
     *   "detail" : "The requested endpoint '/minimal/12345678' was not found.",
     *   "instance" : "/minimal/12345678",
     *   "error" : {
     *     "code" : "g:not_found",
     *     "message" : "The requested endpoint '/minimal/12345678' was not found."
     *   },
     *   "traceId" : "00-f67982d0996492c0607b5cb52cc5fd8b-97a0db435cd3152d-00",
     *   "buildNumber" : "2.16.1.109",
     *   "commitNumber" : "2.16.1.109",
     *   "timestamp" : "2025-01-29T20:58:22.4696294+00:00"
     * }
     */

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task endpoint_not_found(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var stringContent = new StringContent(string.Empty);
        using var response = await client.PostAsync("/12345678", stringContent, AbortToken);
        await _VerifyEndpointNotFound(response);
    }

    private static async Task _VerifyEndpointNotFound(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        var jsonElement = JsonElement.Parse(json);

        _ValidateCoreProblemDetails(
            jsonElement,
            response,
            HeadlessProblemDetailsConstants.Types.EndpointNotFound,
            HeadlessProblemDetailsConstants.Titles.EndpointNotFound,
            StatusCodes.Status404NotFound,
            ApiMessagesText.Problem.EndpointNotFound("/12345678")
        );

        _ValidateDefaultError(jsonElement, "g:not_found");
        jsonElement.EnumerateObject().Should().HaveCount(10);
    }

    #endregion

    #region Malformed Syntax

    /*
     * {
     *   "type" : "https://tools.ietf.org/html/rfc9110#section-15.5.1",
     *   "title" : "bad-request",
     *   "status" : 400,
     *   "detail" : "The request could not be read. Its body is empty or malformed.",
     *   "instance" : "/minimal/malformed-syntax",
     *   "error" : {
     *     "code" : "g:invalid_request",
     *     "message" : "The request could not be read. Its body is empty or malformed."
     *   },
     *   "traceId" : "00-1402a1325f82be1e9277e334c617d122-5a8c02fbde4b5d93-00",
     *   "buildNumber" : "2.16.1.109",
     *   "commitNumber" : "2.16.1.109",
     *   "timestamp" : "2025-01-28T15:20:52.9121154+00:00"
     * }
     */

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task mvc_bad_request(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/mvc/malformed-syntax", AbortToken);
        await _VerifyMalformedSyntax(response);
    }

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task minimal_api_bad_request(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/minimal/malformed-syntax", AbortToken);
        await _VerifyMalformedSyntax(response);
    }

    [Theory]
    [InlineData("/mvc/malformed-syntax")]
    [InlineData("/minimal/malformed-syntax")]
    public async Task should_apply_customize_problem_details_once_when_direct_problem_details(string path)
    {
        var customizeCount = 0;
        await using var factory = new CustomWebApplicationFactory(
            LoggerProvider,
            configureServices: (_, services) =>
                services.Configure<ProblemDetailsOptions>(options =>
                    options.CustomizeProblemDetails = context =>
                    {
                        customizeCount++;
                        context.ProblemDetails.Extensions["x-custom"] = "problem-marker";
                        context.ProblemDetails.Extensions["x-customize-count"] = customizeCount;
                    }
                ),
            environment: EnvironmentNames.Production
        );
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("x-custom").GetString().Should().Be("problem-marker");
        doc.RootElement.GetProperty("x-customize-count").GetInt32().Should().Be(1);
        customizeCount.Should().Be(1);
    }

    // Minimal APIs answer a body they cannot bind with a bare 400 when ThrowOnBadRequest is off (the default outside
    // Development), and throw BadHttpRequestException when it is on. Both must reach the same problem response.
    [Theory]
    [InlineData(false, "{")]
    [InlineData(false, "{}")]
    [InlineData(true, "{")]
    [InlineData(true, "{}")]
    public async Task minimal_api_unbindable_body(bool throwOnBadRequest, string body)
    {
        await using var factory = new CustomWebApplicationFactory(LoggerProvider, configureServices: (_, services) =>
            services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = throwOnBadRequest)
        );
        using var client = factory.CreateClient();
        using var content = new StringContent(body, Encoding.UTF8, ContentTypes.Applications.Json);

        using var response = await client.PostAsync("/minimal/bound-body", content, AbortToken);

        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);
        await _VerifyMalformedSyntax(response);
    }

    private static async Task _VerifyMalformedSyntax(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        var jsonElement = JsonElement.Parse(json);

        _ValidateCoreProblemDetails(
            jsonElement,
            response,
            HeadlessProblemDetailsConstants.Types.BadRequest,
            HeadlessProblemDetailsConstants.Titles.BadRequest,
            StatusCodes.Status400BadRequest,
            ApiMessagesText.Problem.BadRequest()
        );

        _ValidateDefaultError(jsonElement, "g:invalid_request");
        jsonElement.EnumerateObject().Should().HaveCount(10);
    }

    #endregion

    #region Entity Not Found

    /*
     * {
     *   "type" : "https://tools.ietf.org/html/rfc9110#section-15.5.5",
     *   "title" : "entity-not-found",
     *   "status" : 404,
     *   "detail" : "The entity does not exist.",
     *   "instance" : "/minimal/entity-not-found",
     *   "error" : {
     *     "code" : "demo:entity_not_found",
     *     "message" : "The entity does not exist."
     *   },
     *   "traceId" : "00-4782502e77808f3d0eff63531d30c35b-49c15b7ba6e935a6-00",
     *   "buildNumber" : "2.16.1.109",
     *   "commitNumber" : "2.16.1.109",
     *   "timestamp" : "2025-01-29T20:20:27.8143466+00:00"
     * }
     */

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task minimal_api_entity_not_found(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var stringContent = new StringContent(string.Empty);
        using var response = await client.PostAsync("/minimal/entity-not-found", stringContent, AbortToken);
        await _VerifyEntityNotFound(response);
    }

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task mvc_entity_not_found(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var stringContent = new StringContent(string.Empty);
        using var response = await client.PostAsync("/mvc/entity-not-found", stringContent, AbortToken);
        await _VerifyEntityNotFound(response);
    }

    private static async Task _VerifyEntityNotFound(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        var jsonElement = JsonElement.Parse(json);

        _ValidateCoreProblemDetails(
            jsonElement,
            response,
            HeadlessProblemDetailsConstants.Types.EntityNotFound,
            HeadlessProblemDetailsConstants.Titles.EntityNotFound,
            StatusCodes.Status404NotFound,
            "The entity does not exist."
        );

        // The body says what is missing and never the key it was looked up by.
        _ValidateDefaultError(jsonElement, "demo:entity_not_found");
        jsonElement.EnumerateObject().Should().HaveCount(10);
    }

    #endregion

    #region Conflict

    /*
     * {
     *   "type" : "https://tools.ietf.org/html/rfc9110#section-15.5.10",
     *   "title" : "conflict-request",
     *   "status" : 409,
     *   "detail" : "Error message",
     *   "instance" : "/minimal/conflict",
     *   "error" : {
     *     "code" : "error-code",
     *     "message" : "Error message"
     *   },
     *   "traceId" : "00-4cb6fa7facd9168e5149073bc3fdea78-ac6a26b9cf09c4fa-00",
     *   "buildNumber" : "2.16.1.109",
     *   "commitNumber" : "2.16.1.109",
     *   "timestamp" : "2025-01-29T18:57:39.2293695+00:00"
     * }
     */

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task minimal_api_conflict(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var stringContent = new StringContent(string.Empty);
        using var response = await client.PostAsync("/minimal/conflict", stringContent, AbortToken);
        await _VerifyConflict(response);
    }

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task mvc_conflict(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var stringContent = new StringContent(string.Empty);
        using var response = await client.PostAsync("/mvc/conflict", stringContent, AbortToken);
        await _VerifyConflict(response);
    }

    private static async Task _VerifyConflict(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        var jsonElement = JsonElement.Parse(json);

        _ValidateCoreProblemDetails(
            jsonElement,
            response,
            HeadlessProblemDetailsConstants.Types.Conflict,
            HeadlessProblemDetailsConstants.Titles.Conflict,
            StatusCodes.Status409Conflict,
            "Error message"
        );

        _ValidateError(jsonElement.GetProperty("error"));
        jsonElement.TryGetProperty("errors", out _).Should().BeFalse();
        jsonElement.EnumerateObject().Should().HaveCount(10);
    }

    #endregion

    #region Unprocessable

    /*
     * {
     *   "type" : "https://tools.ietf.org/html/rfc4918#section-11.2",
     *   "title" : "validation-problem",
     *   "status" : 422,
     *   "detail" : "One or more validation errors occurred.",
     *   "errors" : {
     *     "property" : [ {
     *       "code" : "error-code",
     *       "message" : "Error message"
     *     } ]
     *   },
     *   "traceId" : "00-b9a104ec955015318f70edcdf19819ce-73494e5484f1a67f-00",
     *   "buildNumber" : "2.16.1.109",
     *   "commitNumber" : "2.16.1.109",
     *   "timestamp" : "2025-01-29T19:37:06.4937153+00:00"
     * }
     */

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task minimal_api_unprocessable(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var stringContent = new StringContent(string.Empty);
        using var response = await client.PostAsync("/minimal/unprocessable", stringContent, AbortToken);
        await _VerifyUnprocessable(response);
    }

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task mvc_unprocessable(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var stringContent = new StringContent(string.Empty);
        using var response = await client.PostAsync("/mvc/unprocessable-entity", stringContent, AbortToken);
        await _VerifyUnprocessable(response);
    }

    private static async Task _VerifyUnprocessable(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        var jsonElement = JsonElement.Parse(json);

        _ValidateCoreProblemDetails(
            jsonElement,
            response,
            HeadlessProblemDetailsConstants.Types.UnprocessableEntity,
            HeadlessProblemDetailsConstants.Titles.UnprocessableEntity,
            StatusCodes.Status422UnprocessableEntity,
            ApiMessagesText.Problem.UnprocessableEntity()
        );

        var errorsObject = jsonElement.GetProperty("errors").EnumerateObject().ToList();
        errorsObject.Should().ContainSingle();
        errorsObject[0].Name.Should().Be("property");
        var propertyErrorsArray = errorsObject[0].Value.EnumerateArray().ToList();
        propertyErrorsArray.Should().ContainSingle();
        var error = propertyErrorsArray[0];
        _ValidateError(error);
        jsonElement.EnumerateObject().Should().HaveCount(10);
    }

    #endregion

    #region Internal Error (UseExceptionHandler)

    // UseExceptionHandler (Production)

    /*
     * {
     *   "type" : "https://tools.ietf.org/html/rfc9110#section-15.6.1",
     *   "title" : "unhandled-exception",
     *   "status" : 500,
     *   "detail" : "An error occurred while processing your request.",
     *   "instance" : "/minimal/internal-error",
     *   "traceId" : "00-eb923ba0d504831499a6fa0e0bfc56da-a2246692e80f630e-00",
     *   "buildNumber" : "2.16.1.109",
     *   "commitNumber" : "2.16.1.109",
     *   "timestamp" : "2025-01-29T20:50:45.1595209+00:00"
     * }
     */

    [Theory]
    [InlineData(EnvironmentNames.Development)]
    [InlineData(EnvironmentNames.Production)]
    public async Task minimal_api_internal_error(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/minimal/internal-error");
        request.Headers.Add("Accept", ContentTypes.Applications.Json);
        request.Content = new StringContent(string.Empty);
        using var response = await client.SendAsync(request, AbortToken);
        await _VerifyInternalServerError(response, environment);
    }

    [Theory]
    [InlineData(EnvironmentNames.Development)]
    [InlineData(EnvironmentNames.Production)]
    public async Task mvc_internal_error(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mvc/internal-error");
        request.Headers.Add("Accept", ContentTypes.Applications.Json);
        request.Content = new StringContent(string.Empty);
        using var response = await client.SendAsync(request, AbortToken);
        await _VerifyInternalServerError(response, environment);
    }

    private static async Task _VerifyInternalServerError(HttpResponseMessage response, string environment)
    {
        // Behavior is uniform across environments. Demo registers UseDeveloperExceptionPage in
        // Development, but UseExceptionHandler runs inside it and writes the normalized 500
        // ProblemDetails via IProblemDetailsService before the dev page sees the exception.
        _ = environment;
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        var jsonElement = JsonElement.Parse(json);

        _ValidateCoreProblemDetails(
            jsonElement,
            response,
            HeadlessProblemDetailsConstants.Types.InternalError,
            HeadlessProblemDetailsConstants.Titles.InternalError,
            StatusCodes.Status500InternalServerError,
            ApiMessagesText.Problem.InternalError()
        );

        jsonElement.EnumerateObject().Should().HaveCount(9);
    }

    #endregion

    #region Unauthorized

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task mvc_unauthorized_request(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/minimal/authorized");
        request.Headers.Add("Accept", ContentTypes.Applications.Json);
        using var response = await client.SendAsync(request, AbortToken);
        await _ValidateUnauthorized(response);
    }

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task minimal_unauthorized_request(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/minimal/authorized", AbortToken);
        await _ValidateUnauthorized(response);
    }

    private static async Task _ValidateUnauthorized(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        var jsonElement = JsonElement.Parse(json);

        _ValidateCoreProblemDetails(
            jsonElement,
            response,
            HeadlessProblemDetailsConstants.Types.Unauthorized,
            HeadlessProblemDetailsConstants.Titles.Unauthorized,
            StatusCodes.Status401Unauthorized,
            ApiMessagesText.Problem.Unauthorized()
        );

        _ValidateDefaultError(jsonElement, "g:unauthenticated");
        jsonElement.EnumerateObject().Should().HaveCount(10);
    }

    #endregion

    #region Forbidden

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task mvc_forbidden_request(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/mvc/policy-authorized");
        request.Headers.Authorization = AuthenticationHeaderFactory.CreateBasic("test", "p@ssw0rd");
        request.Headers.Add("Accept", ContentTypes.Applications.Json);
        using var response = await client.SendAsync(request, AbortToken);
        await _ValidateForbidden(response);
    }

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task minimal_forbidden_request(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/minimal/policy-authorized");
        request.Headers.Authorization = AuthenticationHeaderFactory.CreateBasic("test", "p@ssw0rd");
        request.Headers.Add("Accept", ContentTypes.Applications.Json);
        using var response = await client.SendAsync(request, AbortToken);
        await _ValidateForbidden(response);
    }

    private static async Task _ValidateForbidden(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        var jsonElement = JsonElement.Parse(json);

        _ValidateCoreProblemDetails(
            jsonElement,
            response,
            HeadlessProblemDetailsConstants.Types.Forbidden,
            HeadlessProblemDetailsConstants.Titles.Forbidden,
            StatusCodes.Status403Forbidden,
            ApiMessagesText.Problem.Forbidden()
        );

        _ValidateDefaultError(jsonElement, "g:forbidden");
        jsonElement.EnumerateObject().Should().HaveCount(10);
    }

    #endregion

    #region Method Not Allowed

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task mvc_method_not_allowed_request(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/mvc/malformed-syntax", "{}", AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (response.Content.Headers.ContentType?.MediaType).Should().Be("application/problem+json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("status").GetInt32().Should().Be(405);
        body.RootElement.GetProperty("title").GetString().Should().Be("Method Not Allowed");
        body.RootElement.GetProperty("instance").GetString().Should().Be("/mvc/malformed-syntax");
    }

    [Theory]
    [InlineData(EnvironmentNames.Production)]
    public async Task minimal_method_not_allowed_request(string environment)
    {
        await using var factory = _CreateDefaultFactory(environment);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/minimal/malformed-syntax", "{}", AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (response.Content.Headers.ContentType?.MediaType).Should().Be("application/problem+json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("status").GetInt32().Should().Be(405);
        body.RootElement.GetProperty("title").GetString().Should().Be("Method Not Allowed");
        body.RootElement.GetProperty("instance").GetString().Should().Be("/minimal/malformed-syntax");
    }

    #endregion

    #region Problem assertion

    // ProblemDetailsHttpAssertions reads these bodies as the framework serializes them, so a change to the wire shape
    // (the camelCase field key, the error object, the problem content type) breaks the assertion here first.

    [Fact]
    public async Task problem_assertion_should_read_a_validation_field_error()
    {
        await using var factory = _CreateDefaultFactory(EnvironmentNames.Production);
        using var client = factory.CreateClient();
        using var stringContent = new StringContent(string.Empty);
        using var response = await client.PostAsync("/minimal/unprocessable", stringContent, AbortToken);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.UnprocessableEntity,
            "error-code",
            "property",
            AbortToken
        );

        var failure = await _ProblemAssertionFailure(
            response,
            HttpStatusCode.UnprocessableEntity,
            "error-code",
            "Property"
        );

        failure.Should().Contain("property: [error-code]");
    }

    [Fact]
    public async Task problem_assertion_should_read_a_conflict_error()
    {
        await using var factory = _CreateDefaultFactory(EnvironmentNames.Production);
        using var client = factory.CreateClient();
        using var stringContent = new StringContent(string.Empty);
        using var response = await client.PostAsync("/minimal/conflict", stringContent, AbortToken);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.Conflict,
            "error-code",
            cancellationToken: AbortToken
        );
    }

    private static async Task<string> _ProblemAssertionFailure(
        HttpResponseMessage response,
        HttpStatusCode statusCode,
        string errorCode,
        string field
    )
    {
        var act = () =>
            ProblemDetailsHttpAssertions.ShouldBeProblemAsync(response, statusCode, errorCode, field, AbortToken);

        var failure = await act.Should().ThrowAsync<Exception>();

        return failure.Which.Message;
    }

    #endregion

    #region Declared codes

    [Fact]
    public async Task should_declare_every_error_code_the_mvc_and_minimal_endpoints_answer()
    {
        await using var factory = _CreateDefaultFactory(EnvironmentNames.Production);

        var act = () =>
            EndpointAssertions.ShouldBeValid(factory.Services, static options =>
                options.RequireErrorCodes(typeof(Program).Assembly)
            );

        act.Should().NotThrow();
    }

    #endregion

    #region Helpers

    private static void _ValidateError(JsonElement error)
    {
        error.GetProperty("code").GetString().Should().Be("error-code");
        error.GetProperty("message").GetString().Should().Be("Error message");
        error.TryGetProperty("params", out _).Should().BeFalse();
        error.EnumerateObject().Should().HaveCount(2);
    }

    // A failure that names no error of its own still answers with its kind's code and the text the detail shows.
    private static void _ValidateDefaultError(JsonElement body, string code)
    {
        var error = body.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(code);
        error.GetProperty("message").GetString().Should().Be(body.GetProperty("detail").GetString());
        error.EnumerateObject().Should().HaveCount(2);
    }

    private static void _ValidateCoreProblemDetails(
        JsonElement jsonElement,
        HttpResponseMessage response,
        string type,
        string title,
        int status,
        string detail
    )
    {
        jsonElement.GetProperty("type").GetString().Should().Be(type);
        jsonElement.GetProperty("title").GetString().Should().Be(title);
        jsonElement.GetProperty("status").GetInt32().Should().Be(status);
        jsonElement.GetProperty("detail").GetString().Should().Be(detail);
        jsonElement.GetProperty("instance").GetString().Should().Be(response.RequestMessage!.RequestUri!.PathAndQuery);
        jsonElement.GetProperty("traceId").GetString().Should().NotBeNullOrWhiteSpace();
        jsonElement.GetProperty("buildNumber").GetString().Should().NotBeNullOrWhiteSpace();
        jsonElement.GetProperty("commitNumber").GetString().Should().NotBeNullOrWhiteSpace();
        jsonElement.GetProperty("timestamp").GetDateTimeOffset().Should().Be(_ServerNow);
    }

    private WebApplicationFactory<Program> _CreateDefaultFactory(string environment)
    {
        return new CustomWebApplicationFactory(LoggerProvider, environment: environment);
    }

    private sealed class CustomWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly ILoggerProvider? _loggerProvider;
        private readonly Action<WebHostBuilderContext, IServiceCollection>? _configureServices;
        private readonly Action<IWebHostBuilder>? _configureHost;
        private readonly string _environment;

        public CustomWebApplicationFactory(
            ILoggerProvider? loggerProvider = null,
            Action<WebHostBuilderContext, IServiceCollection>? configureServices = null,
            Action<IWebHostBuilder>? configureHost = null,
            string environment = EnvironmentNames.Production
        )
        {
            _loggerProvider = loggerProvider;
            _configureServices = configureServices;
            _configureHost = configureHost;
            _environment = environment;
            ClientOptions.AllowAutoRedirect = false;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            builder.UseEnvironment(_environment);

            builder.ConfigureLogging(loggingBuilder =>
            {
                loggingBuilder.ClearProviders();

                if (_loggerProvider is not null)
                {
                    loggingBuilder.AddProvider(_loggerProvider);
                }
            });

            builder.ConfigureServices(
                (ctx, services) =>
                {
                    services.AddSingleton<TimeProvider>(new FakeTimeProvider(_ServerNow));
                    services.AddSingleton<Headless.Context.IBuildInformationAccessor>(
                        new TestBuildInformationAccessor()
                    );
                    _configureServices?.Invoke(ctx, services);
                }
            );

            _configureHost?.Invoke(builder);
        }
    }

    private sealed class TestBuildInformationAccessor : Headless.Context.IBuildInformationAccessor
    {
        public string? GetTitle() => "Headless.Api.Tests.Integration";

        public string? GetProduct() => "Headless";

        public string? GetDescription() => null;

        public string? GetCompany() => null;

        public string? GetVersion() => "1.0.0";

        public string? GetCommitNumber() => "abc1234";
    }

    #endregion
}
