// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Headless.Api;
using Headless.Context;
using Headless.OpenApi;
using Headless.Primitives;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class ProblemDetailsTransformerTests : TestBase
{
    private const string _Diagnostics = """
        "traceId": "<trace-id>",
        "buildNumber": "<version>",
        "commitNumber": "<commit>",
        "timestamp": "2024-01-01T12:00:00+00:00"
        """;

    public static TheoryData<string, string, string, string> Examples =>
        new()
        {
            {
                "/orders",
                "post",
                "400",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                  "title": "bad-request",
                  "status": 400,
                  "detail": "The request could not be read. Its body is empty or malformed.",
                  "instance": "/public/some-endpoint",
                  "error": { "code": "g:invalid_request", "message": "The request could not be read. Its body is empty or malformed." },
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/orders/{id}",
                "get",
                "401",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.2",
                  "title": "unauthorized",
                  "status": 401,
                  "detail": "You must be authenticated to access this resource.",
                  "instance": "/public/some-endpoint",
                  "error": { "code": "g:unauthenticated", "message": "You must be authenticated to access this resource." },
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/orders/{id}",
                "get",
                "403",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.4",
                  "title": "forbidden",
                  "status": 403,
                  "detail": "You do not have permission to access this resource.",
                  "instance": "/public/some-endpoint",
                  "error": { "code": "g:forbidden", "message": "You do not have permission to access this resource." },
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/api/products/{id}",
                "get",
                "404",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.5",
                  "title": "entity-not-found",
                  "status": 404,
                  "detail": "The requested resource was not found.",
                  "instance": "/public/some-endpoint",
                  "error": { "code": "g:not_found", "message": "The requested resource was not found." },
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/orders",
                "post",
                "409",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                  "title": "conflict-request",
                  "status": 409,
                  "detail": "The order is already closed.",
                  "instance": "/public/some-endpoint",
                  "error": { "code": "order:closed", "message": "The order is already closed." },
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/orders",
                "post",
                "422",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc4918#section-11.2",
                  "title": "validation-problem",
                  "status": 422,
                  "detail": "One or more validation errors occurred.",
                  "instance": "/public/some-endpoint",
                  "errors": {
                    "email": [
                      { "code": "auth:invalid_email_format", "message": "The email address format is invalid." },
                      { "code": "auth:email_domain_not_allowed", "message": "The domain of the email address is not allowed." }
                    ],
                    "username": [
                      { "code": "auth:username_too_short", "message": "The username must be at least 6 characters long." }
                    ]
                  },
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/orders/{id}",
                "put",
                "428",
                $$"""
                {
                  "type": "https://datatracker.ietf.org/doc/html/rfc6585#section-3",
                  "title": "precondition-required",
                  "status": 428,
                  "detail": "A strong If-Match entity tag is required.",
                  "instance": "/public/some-endpoint",
                  "error": { "code": "g:if_match_required", "message": "A strong If-Match entity tag is required." },
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/orders",
                "post",
                "429",
                $$"""
                {
                  "type": "https://datatracker.ietf.org/doc/html/rfc6585#section-4",
                  "title": "too-many-requests",
                  "status": 429,
                  "detail": "Too many requests. Try again later.",
                  "instance": "/public/some-endpoint",
                  "error": { "code": "g:rate_limited", "message": "Too many requests. Try again later." },
                  "retryAfter": 60,
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/errors",
                "get",
                "408",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.9",
                  "title": "request-timeout",
                  "status": 408,
                  "detail": "The request timed out.",
                  "instance": "/public/some-endpoint",
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/errors",
                "get",
                "413",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.14",
                  "title": "payload-too-large",
                  "status": 413,
                  "detail": "The request payload is too large to process.",
                  "instance": "/public/some-endpoint",
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/errors",
                "get",
                "500",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                  "title": "unhandled-exception",
                  "status": 500,
                  "detail": "An error occurred while processing your request.",
                  "instance": "/public/some-endpoint",
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/errors",
                "get",
                "501",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.6.2",
                  "title": "not-implemented",
                  "status": 501,
                  "detail": "This functionality is not implemented.",
                  "instance": "/public/some-endpoint",
                  {{_Diagnostics}}
                }
                """
            },
            {
                "/errors",
                "get",
                "503",
                $$"""
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.6.4",
                  "title": "service-unavailable",
                  "status": 503,
                  "detail": "The service is temporarily unavailable. Try again later.",
                  "instance": "/public/some-endpoint",
                  "retryAfter": 30,
                  "error": { "code": "g:unavailable", "message": "The service is temporarily unavailable. Try again later." },
                  {{_Diagnostics}}
                }
                """
            },
        };

    [Theory]
    [MemberData(nameof(Examples))]
    public async Task should_publish_the_worked_problem_example_for_each_error_status(
        string path,
        string method,
        string status,
        string expectedExample
    )
    {
        var document = await SampleApi.Documents.ReadAsync("v1", AbortToken);

        var example = document.Operation(path, method)["responses"]![status]!["content"]!["application/problem+json"]![
            "example"
        ];

        var expected = JsonNode.Parse(expectedExample);
        JsonNode.DeepEquals(example, expected).Should().BeTrue($"the {status} example is {example?.ToJsonString()}");
    }

    [Theory]
    [InlineData("/orders/{id}", "get", StatusCodes.Status401Unauthorized)]
    [InlineData("/orders/{id}", "get", StatusCodes.Status403Forbidden)]
    [InlineData("/api/products/{id}", "get", StatusCodes.Status404NotFound)]
    [InlineData("/orders/{id}", "put", StatusCodes.Status412PreconditionFailed)]
    [InlineData("/orders", "post", StatusCodes.Status429TooManyRequests)]
    [InlineData("/errors", "get", StatusCodes.Status503ServiceUnavailable)]
    public async Task should_publish_the_body_the_framework_writes_for_a_failure_that_names_no_error(
        string path,
        string method,
        int status
    )
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        services.AddHeadlessProblemDetails();
        await using var provider = services.BuildServiceProvider();
        var creator = provider.GetRequiredService<IProblemDetailsCreator>();

        // when
        var written = status switch
        {
            StatusCodes.Status401Unauthorized => creator.Unauthorized(),
            StatusCodes.Status403Forbidden => creator.Forbidden(),
            StatusCodes.Status404NotFound => creator.EntityNotFound(),
            StatusCodes.Status412PreconditionFailed => creator.PreconditionFailed(),
            StatusCodes.Status429TooManyRequests => creator.TooManyRequests(60),
            _ => creator.ServiceUnavailable(30),
        };

        // then
        var document = await SampleApi.Documents.ReadAsync("v1", AbortToken);
        var code = status.ToString(CultureInfo.InvariantCulture);
        var example = document.Operation(path, method)["responses"]![code]!["content"]!["application/problem+json"]![
            "example"
        ]!;
        var body = JsonSerializer.SerializeToNode(written, JsonSerializerOptions.Web)!;

        foreach (var member in new[] { "title", "status", "detail", "error", "retryAfter" })
        {
            JsonNode
                .DeepEquals(example[member], body[member])
                .Should()
                .BeTrue($"{member}: the example has {example[member]} and the body has {body[member]}");
        }
    }

    [Fact]
    public async Task should_keep_a_problem_type_the_endpoint_declared_and_type_the_generic_ones()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
                app.MapPost("/reservations", () => TypedResults.NoContent())
                    .Produces<SeatTakenProblem>(StatusCodes.Status409Conflict, "application/problem+json")
                    .ProducesProblem(StatusCodes.Status404NotFound)
                    .AllowAnonymous(),
            "v1",
            AbortToken
        );

        var responses = document.Operation("/reservations", "post")["responses"]!;

        responses["409"]!
            ["content"]
            .ShouldBeJson(
                """
                {
                  "application/problem+json": {
                    "schema": { "$ref": "#/components/schemas/SeatTakenProblem" }
                  }
                }
                """
            );
        document.Schema("SeatTakenProblem")["properties"]!["seat"].Should().NotBeNull();

        var notFound = responses["404"]!["content"]!["application/problem+json"]!;
        ((string?)notFound["schema"]!["$ref"]).Should().Be("#/components/schemas/EntityNotFoundProblemDetails");
        notFound["example"].Should().NotBeNull();
    }

    [Fact]
    public async Task should_build_each_problem_component_schema_once_per_document_generation()
    {
        var counts = new ConcurrentDictionary<Type, int>();

        var documents = await OpenApiTestHost.GetDocumentsAsync(
            builder =>
            {
                void Configure(Microsoft.AspNetCore.OpenApi.OpenApiOptions options) =>
                    options.AddSchemaTransformer(
                        (_, context, _) =>
                        {
                            counts.AddOrUpdate(context.JsonTypeInfo.Type, 1, static (_, count) => count + 1);
                            return Task.CompletedTask;
                        }
                    );

                builder.Services.AddHeadlessOpenApi("v1", Configure);
                builder.Services.AddHeadlessOpenApi("v2", Configure);
            },
            app =>
            {
                for (var i = 1; i <= 4; i++)
                {
                    app.MapGet($"/items/{i}", () => TypedResults.NoContent())
                        .ProducesProblem(StatusCodes.Status400BadRequest)
                        .ProducesProblem(StatusCodes.Status404NotFound)
                        .AllowAnonymous();
                }
            },
            ["v1", "v2"],
            AbortToken
        );

        foreach (var (name, document) in documents)
        {
            document.ShouldBeValidOpenApi($"problem component caching ({name})");
            document.Schema("EntityNotFoundProblemDetails").Should().NotBeNull();
            document.Schema("BadRequestProblemDetails").Should().NotBeNull();
            document.Schema("HeadlessProblemDetails").Should().NotBeNull();

            for (var i = 1; i <= 4; i++)
            {
                var responses = document.Operation($"/items/{i}", "get")["responses"]!;
                ((string?)responses["404"]!["content"]!["application/problem+json"]!["schema"]!["$ref"])
                    .Should()
                    .Be("#/components/schemas/EntityNotFoundProblemDetails");
                ((string?)responses["4XX"]!["content"]!["application/problem+json"]!["schema"]!["$ref"])
                    .Should()
                    .Be("#/components/schemas/HeadlessProblemDetails");
                ((string?)responses["5XX"]!["content"]!["application/problem+json"]!["schema"]!["$ref"])
                    .Should()
                    .Be("#/components/schemas/HeadlessProblemDetails");
            }
        }

        // One schema build per document generation (2 documents total), regardless of the 4 operations and 2 ranges.
        counts[typeof(EntityNotFoundProblemDetails)].Should().Be(2);
        counts[typeof(BadRequestProblemDetails)].Should().Be(2);
        counts[typeof(HeadlessProblemDetails)].Should().Be(2);
    }

    [Fact]
    public async Task should_conform_runtime_problem_responses_to_openapi_schemas_when_build_info_is_null()
    {
        // given - a host whose entry assembly has no commit hash or file version
        var buildInfo = Substitute.For<IBuildInformationAccessor>();
        buildInfo.GetVersion().Returns((string?)null);
        buildInfo.GetCommitNumber().Returns((string?)null);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(options =>
            JsonConstants.ConfigureWebJsonOptions(options.SerializerOptions)
        );
        builder
            .Services.AddControllers()
            .AddJsonOptions(options => JsonConstants.ConfigureWebJsonOptions(options.JsonSerializerOptions))
            .ConfigureApplicationPartManager(manager =>
                manager.FeatureProviders.Add(
                    new SingleControllerFeatureProvider(typeof(NullBuildInfoProblemController))
                )
            );
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(buildInfo);
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.AddHeadlessOpenApi();

        await using var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseRouting();

        app.MapControllers();
        app.MapGet("/conflict", () =>
                ((Result)new ConflictError("order:closed", "The order is already closed.")).ToHttpResult()
            )
            .AllowAnonymous();
        app.MapGet("/not-found", () =>
                ((Result)new NotFoundError("order:not_found", "The order was not found.")).ToHttpResult()
            )
            .AllowAnonymous();
        app.MapPost("/validated", () =>
                TypedResults.ValidationProblem(
                    new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["name"] = ["The name field is required."],
                    }
                )
            )
            .AllowAnonymous();
        app.MapOpenApi().AllowAnonymous();

        await app.StartAsync(AbortToken);

        try
        {
            using var client = app.GetTestClient();

            using var documentResponse = await client.GetAsync("/openapi/v1.json", AbortToken);
            documentResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var document = JsonNode.Parse(await documentResponse.Content.ReadAsStringAsync(AbortToken))!;
            document.ShouldBeValidOpenApi("problem details nullability");

            // when / then - each runtime error body with null build/commit info conforms to its emitted schema
            (string Path, HttpMethod Method, HttpStatusCode Status, string ExpectedSchema)[] cases =
            [
                ("/conflict", HttpMethod.Get, HttpStatusCode.Conflict, "ConflictProblemDetails"),
                ("/mvc/null-build-info/conflict", HttpMethod.Get, HttpStatusCode.Conflict, "ConflictProblemDetails"),
                ("/not-found", HttpMethod.Get, HttpStatusCode.NotFound, "EntityNotFoundProblemDetails"),
                ("/validated", HttpMethod.Post, HttpStatusCode.BadRequest, "BadRequestValidationProblemDetails"),
            ];

            foreach (var (path, method, status, expectedSchema) in cases)
            {
                using var request = new HttpRequestMessage(method, path);
                using var response = await client.SendAsync(request, AbortToken);
                response.StatusCode.Should().Be(status, path);

                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(AbortToken))!.AsObject();
                body.ContainsKey("buildNumber").Should().BeTrue(path);
                body["buildNumber"].Should().BeNull(path);
                body.ContainsKey("commitNumber").Should().BeTrue(path);
                body["commitNumber"].Should().BeNull(path);
                ((string?)body["traceId"]).Should().NotBeNullOrWhiteSpace(path);

                var statusCode = ((int)status).ToString(CultureInfo.InvariantCulture);
                var responseSchemaRef = (string?)
                    document.Operation(path, method.Method.ToLowerInvariant())["responses"]![statusCode]!["content"]![
                        "application/problem+json"
                    ]!["schema"]!["$ref"];
                responseSchemaRef.Should().Be($"#/components/schemas/{expectedSchema}", path);

                _AssertConformsToSchema(document, document.Schema(expectedSchema), body, path);
            }

            foreach (var schemaName in new[] { "HeadlessProblemDetails", "BadRequestValidationProblemDetails" })
            {
                var schema = document.Schema(schemaName);
                schema.Required().Should().Contain(["traceId", "buildNumber", "commitNumber", "timestamp"]);
                schema["properties"]!["traceId"]!.Types().Should().Equal("string");
                schema["properties"]!["buildNumber"]!.Types().Should().BeEquivalentTo(["null", "string"]);
                schema["properties"]!["commitNumber"]!.Types().Should().BeEquivalentTo(["null", "string"]);
            }
        }
        finally
        {
            await app.StopAsync(AbortToken);
        }
    }

    private static void _AssertConformsToSchema(JsonNode document, JsonNode schema, JsonNode? value, string path)
    {
        if (schema["$ref"] is JsonValue reference && reference.GetValue<string>() is var pointer)
        {
            var targetName = pointer["#/components/schemas/".Length..];
            _AssertConformsToSchema(document, document.Schema(targetName), value, path);
            return;
        }

        if (value is null)
        {
            schema.Types().Should().Contain("null", $"{path} serialized null but schema is {schema.ToJsonString()}");
            return;
        }

        var allowedTypes = schema.Types();

        switch (value)
        {
            case JsonObject obj:
                allowedTypes.Should().Contain("object", $"{path} must allow object");

                foreach (var required in schema.Required())
                {
                    obj.ContainsKey(required).Should().BeTrue($"{path} is missing required property '{required}'");
                }

                var properties = schema["properties"]?.AsObject();
                var additionalProperties = schema["additionalProperties"];

                foreach (var (key, memberValue) in obj)
                {
                    if (properties is not null && properties.TryGetPropertyValue(key, out var propertySchema))
                    {
                        _AssertConformsToSchema(document, propertySchema!, memberValue, $"{path}.{key}");
                    }
                    else if (additionalProperties is JsonObject additionalSchema)
                    {
                        _AssertConformsToSchema(document, additionalSchema, memberValue, $"{path}.{key}");
                    }
                    else
                    {
                        (properties?.Select(x => x.Key) ?? [])
                            .Should()
                            .Contain(key, $"{path}.{key} is not declared in schema {schema.ToJsonString()}");
                    }
                }

                break;

            case JsonArray array:
                allowedTypes.Should().Contain("array", $"{path} must allow array");
                var itemSchema = schema["items"]!;

                for (var i = 0; i < array.Count; i++)
                {
                    _AssertConformsToSchema(document, itemSchema, array[i], $"{path}[{i}]");
                }

                break;

            case JsonValue scalar:
                var kind = scalar.GetValueKind();
                var expectedType = kind switch
                {
                    JsonValueKind.String => "string",
                    JsonValueKind.Number => allowedTypes.Contains("integer", StringComparer.Ordinal)
                        ? "integer"
                        : "number",
                    JsonValueKind.True or JsonValueKind.False => "boolean",
                    _ => kind.ToString(),
                };
                allowedTypes
                    .Should()
                    .Contain(expectedType, $"{path} has kind {kind} but schema is {schema.ToJsonString()}");
                break;
        }
    }
}

/// <summary>A problem body an endpoint writes itself, which the document must not replace.</summary>
public sealed class SeatTakenProblem
{
    public required string Type { get; init; }

    public required string Seat { get; init; }
}

[NonController]
[ApiController]
[Route("mvc/null-build-info")]
public sealed class NullBuildInfoProblemController(IProblemDetailsCreator problemDetailsCreator) : ControllerBase
{
    [HttpGet("conflict")]
    [AllowAnonymous]
    public ApiActionResult GetConflict() =>
        ((Result)new ConflictError("order:closed", "The order is already closed.")).ToActionResult(
            this,
            problemDetailsCreator
        );
}
