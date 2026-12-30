// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentValidation;
using Headless.Api;
using Headless.OpenApi;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Pins that the document lists the enum names the host's naming binds and writes, for a body and for every parameter.
/// </summary>
public sealed class EnumNamingDocumentTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_list_the_names_of_the_naming_for_the_body_and_the_parameters(bool named)
    {
        string[] expected = named ? ["not_started", "in_progress"] : ["NotStarted", "InProgress"];

        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder.Services.AddHeadlessOpenApi();
                builder.Services.ConfigureHeadlessMinimalApi();

                if (named)
                {
                    builder.Services.AddHeadlessEnumNaming(
                        JsonNamingPolicy.SnakeCaseLower,
                        EnumStorageNaming.SamePolicy
                    );
                }
            },
            app =>
            {
                app.MapGet(
                    "/tasks/{state}",
                    (
                        TaskState state,
                        TaskState required,
                        TaskState? filter,
                        TaskState[] many,
                        TaskState?[] manyOptional,
                        [FromQuery(Name = "named")] TaskState? named,
                        [FromHeader(Name = "X-State")] TaskState header,
                        [FromHeader(Name = "X-Optional")] TaskState? optionalHeader,
                        [AsParameters] TaskQuery query
                    ) => Results.Ok()
                );
                app.MapPost("/tasks", (TaskBody body) => TypedResults.Ok(body));
            },
            "v1",
            AbortToken
        );

        _Names(document, document.Schema(nameof(TaskState))).Should().Equal(expected);
        var operation = document.Operation("/tasks/{state}", "get");

        operation["parameters"]!
            .AsArray()
            .ToDictionary(x => (string)x!["name"]!, x => string.Join(',', _Names(document, x!["schema"]!)))
            .Should()
            .BeEquivalentTo(
                (
                    (string[])
                        [
                            "state",
                            "required",
                            "filter",
                            "many",
                            "manyOptional",
                            "named",
                            "X-State",
                            "X-Optional",
                            "nested",
                            "nestedOptional",
                        ]
                ).ToDictionary(
                    x => x,
                    // Without a naming a header stays a plain string, as every header is documented.
                    x => named || !x.StartsWith("X-", StringComparison.Ordinal) ? string.Join(',', expected) : ""
                ),
                operation["parameters"]!.ToJsonString()
            );
    }

    [Fact]
    public async Task should_keep_a_header_enum_typed_as_a_string()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder.Services.AddHeadlessOpenApi();
                builder.Services.ConfigureHeadlessMinimalApi();
                builder.Services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);
            },
            app => app.MapGet("/tasks", ([FromHeader(Name = "X-State")] TaskState state) => Results.Ok()),
            "v1",
            AbortToken
        );

        document
            .Operation("/tasks", "get")
            .Parameter("X-State")["schema"]
            .ShouldBeJson("""{ "type": "string", "enum": ["not_started", "in_progress"] }""");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_describe_every_enum_shape_as_the_platform_converter_does(bool nullableFirst)
    {
        var named = await _ShapesAsync(services =>
            services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy)
        );
        var platform = await _ShapesAsync(services =>
            services.ConfigureHttpJsonOptions(options =>
                options.SerializerOptions.Converters.Insert(
                    0,
                    new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false)
                )
            )
        );

        named["components"]!["schemas"]!.ToJsonString().Should().Contain("in_progress");
        named["components"]!["schemas"]!.ToJsonString().Should().Be(platform["components"]!["schemas"]!.ToJsonString());

        Task<JsonNode> _ShapesAsync(Action<IServiceCollection> configure) =>
            OpenApiTestHost.GetDocumentAsync(
                builder =>
                {
                    builder.Services.AddHeadlessOpenApi();
                    builder.Services.ConfigureHeadlessMinimalApi();
                    configure(builder.Services);
                },
                app =>
                {
                    if (nullableFirst)
                    {
                        app.MapPost("/nullable", (NullableTaskShapes body) => TypedResults.Ok(body));
                    }

                    app.MapPost("/shapes", (TaskShapes body) => TypedResults.Ok(body));
                },
                "v1",
                AbortToken
            );
    }

    [Fact]
    public async Task should_describe_default_valued_enum_properties_as_the_platform_converter_does()
    {
        var named = await _DefaultsAsync(services =>
            services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy)
        );
        var platform = await _DefaultsAsync(services =>
            services.ConfigureHttpJsonOptions(options =>
                options.SerializerOptions.Converters.Insert(
                    0,
                    new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false)
                )
            )
        );

        named["components"]!["schemas"]!.ToJsonString().Should().Be(platform["components"]!["schemas"]!.ToJsonString());

        var schema = named.Schema(nameof(TaskWithDefaults));
        schema.Required().Should().BeEquivalentTo(["id", "mode", "access"]);
        _Names(named, named.Schema(nameof(DefaultOnlyState))).Should().Equal("idle", "busy");
        named.Schema(nameof(DefaultOnlyAccess)).Types().Should().Equal("string");

        var optional = schema["properties"]!["optionalWithDefault"]!;
        ((string?)optional["description"]).Should().Be("Optional state filter.");
        optional["oneOf"]!
            .AsArray()
            .Should()
            .SatisfyRespectively(
                first => first.ShouldBeJson("""{"$ref":"#/components/schemas/DefaultOnlyState"}"""),
                second => second.ShouldBeJson("""{"type":"null"}""")
            );

        var mode = schema["properties"]!["mode"]!;
        ((string?)mode["$ref"]).Should().Be("#/components/schemas/DefaultOnlyState");
        ((string?)mode["description"]).Should().Be("Execution mode.");

        var optionalAccess = schema["properties"]!["optionalAccess"]!;
        ((string?)optionalAccess["description"]).Should().Be("Attribute description for optional access.");
        optionalAccess["oneOf"]!
            .AsArray()
            .Should()
            .SatisfyRespectively(
                first => first.ShouldBeJson("""{"$ref":"#/components/schemas/DefaultOnlyAccess"}"""),
                second => second.ShouldBeJson("""{"type":"null"}""")
            );

        var access = schema["properties"]!["access"]!;
        ((string?)access["$ref"]).Should().Be("#/components/schemas/DefaultOnlyAccess");
        ((string?)access["description"]).Should().Be("Granted access.");
        ((string?)access["default"]).Should().Be("can_read");

        Task<JsonNode> _DefaultsAsync(Action<IServiceCollection> configure) =>
            OpenApiTestHost.GetDocumentAsync(
                builder =>
                {
                    builder.Services.AddHeadlessOpenApi();
                    builder.Services.ConfigureHeadlessMinimalApi();
                    configure(builder.Services);
                },
                app => app.MapPost("/tasks", (TaskWithDefaults body) => TypedResults.Ok(body)),
                "v1",
                AbortToken
            );
    }

    [Fact]
    public async Task should_honor_not_null_rules_and_inlined_nullable_enums_with_default_values()
    {
        var validated = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder.Services.AddScoped<IValidator<TaskWithDefaults>, RequireOptionalStateValidator>();
                builder.Services.AddHeadlessOpenApi();
                builder.Services.ConfigureHeadlessMinimalApi();
                builder.Services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);
            },
            app => app.MapPost("/tasks", (TaskWithDefaults body) => TypedResults.Ok(body)),
            "v1",
            AbortToken
        );

        var validatedSchema = validated.Schema(nameof(TaskWithDefaults));
        validatedSchema.Required().Should().BeEquivalentTo(["id", "optionalWithDefault", "mode", "access"]);
        validatedSchema["properties"]!["optionalWithDefault"]!.ShouldBeJson(
            """{"$ref":"#/components/schemas/DefaultOnlyState","description":"Optional state filter."}"""
        );
        validated.Schema(nameof(DefaultOnlyState))["enum"]!
            .AsArray()
            .Select(x => (string?)x)
            .Should()
            .Equal("idle", "busy");

        var inlined = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder.Services.AddHeadlessOpenApi(configure: options =>
                {
                    var previous = options.CreateSchemaReferenceId;
                    options.CreateSchemaReferenceId = typeInfo =>
                        (Nullable.GetUnderlyingType(typeInfo.Type) ?? typeInfo.Type) == typeof(DefaultOnlyState)
                            ? null
                            : previous(typeInfo);
                });
                builder.Services.ConfigureHeadlessMinimalApi();
                builder.Services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);
            },
            app => app.MapPost("/tasks", (TaskWithDefaults body) => TypedResults.Ok(body)),
            "v1",
            AbortToken
        );

        inlined["components"]!["schemas"]![nameof(DefaultOnlyState)].Should().BeNull();
        inlined.Schema(nameof(TaskWithDefaults)).Required().Should().BeEquivalentTo(["id", "mode", "access"]);
    }

    private static string[] _Names(JsonNode document, JsonNode schema)
    {
        var target = schema["items"] ?? schema;
        // An array of nullable enums describes its element as the enum's schema or null.
        target = target["oneOf"]?.AsArray().Single(x => x!["$ref"] is not null) ?? target;
        target = (string?)target["$ref"] is { } reference ? document.Schema(reference.Split('/')[^1]) : target;

        return [.. (target["enum"]?.AsArray() ?? []).Where(x => x is not null).Select(x => x!.GetValue<string>())];
    }

    public enum TaskState
    {
        NotStarted = 0,
        InProgress = 1,
    }

    [Flags]
    public enum TaskAccess
    {
        None = 0,
        CanRead = 1,
        CanWrite = 2,
    }

    public sealed record NullableTaskShapes(
        TaskState? State,
        TaskAccess? Access,
        TaskAccess?[] Many,
        Dictionary<string, TaskAccess?> ByName
    );

    public sealed record TaskShapes(
        TaskState State,
        TaskState? Optional,
        TaskState[] Many,
        List<TaskState?> ManyOptional,
        Dictionary<string, TaskState> ByName,
        Dictionary<TaskState, int> Counts,
        TaskAccess Access,
        TaskAccess? OptionalAccess
    );

    public sealed record TaskBody(TaskState State);

    public sealed record TaskQuery(TaskState Nested, TaskState? NestedOptional);

    public enum DefaultOnlyState
    {
        Idle = 0,
        Busy = 1,
    }

    [Flags]
    [Description("Flags only reached via default-valued properties.")]
    public enum DefaultOnlyAccess
    {
        None = 0,
        CanRead = 1,
        CanWrite = 2,
    }

    /// <summary>Task request with default-valued enum parameters.</summary>
    /// <param name="Id">Task identifier.</param>
    /// <param name="OptionalWithDefault">Optional state filter.</param>
    /// <param name="Mode">Execution mode.</param>
    /// <param name="OptionalAccess">Optional access flags.</param>
    /// <param name="Access">Granted access.</param>
    public sealed record TaskWithDefaults(
        string Id,
        DefaultOnlyState? OptionalWithDefault = null,
        DefaultOnlyState Mode = DefaultOnlyState.Idle,
        [property: Description("Attribute description for optional access.")] DefaultOnlyAccess? OptionalAccess = null,
        [property: DefaultValue(DefaultOnlyAccess.CanRead)] DefaultOnlyAccess Access = DefaultOnlyAccess.CanRead
    );

    private sealed class RequireOptionalStateValidator : AbstractValidator<TaskWithDefaults>
    {
        public RequireOptionalStateValidator()
        {
            RuleFor(x => x.OptionalWithDefault).NotNull();
        }
    }
}
