// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Headless.OpenApi;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace Tests;

/// <summary>
/// Pins how a member typed by a generic type parameter is published: <c>G&lt;X&gt;</c> and <c>G&lt;X?&gt;</c> are one
/// runtime type, so only the use site can say whether the member may be null.
/// </summary>
public sealed class GenericNullabilityDocumentTests : TestBase
{
    private const string _Envelope = "#/components/schemas/DataEnvelopeOfEnvelopeUser";
    private const string _NullableEnvelope = "#/components/schemas/DataEnvelopeOfNullableEnvelopeUser";

    [Fact]
    public async Task should_publish_separate_envelopes_for_nullable_and_non_nullable_mvc_action_results()
    {
        var document = await _GetMvcDocumentAsync();

        document.ShouldBeValidOpenApi("the MVC envelopes");
        _ResponseReference(document, "/mvc/envelopes/user").Should().Be(_Envelope);
        _ResponseReference(document, "/mvc/envelopes/maybe-user").Should().Be(_NullableEnvelope);
        // A typeof() carries no annotation, so it reads as non-nullable, the way the generator reads an oblivious type.
        _ResponseReference(document, "/mvc/envelopes/declared").Should().Be(_Envelope);

        _ShouldBeNonNullableUser(document.Schema("DataEnvelopeOfEnvelopeUser"));
        _ShouldBeNullableUser(document.Schema("DataEnvelopeOfNullableEnvelopeUser"));
    }

    [Fact]
    public async Task should_resolve_a_json_request_body_from_the_annotation_of_its_parameter()
    {
        var document = await _GetMvcDocumentAsync();

        var body = document.Operation("/mvc/envelopes/maybe-user", "post")["requestBody"]!["content"]![
            "application/json"
        ]!["schema"]!;
        ((string?)body["$ref"]).Should().Be(_NullableEnvelope);
    }

    [Fact]
    public async Task should_publish_separate_envelopes_for_nullable_and_non_nullable_minimal_api_results()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                app.MapGet("/envelopes/user", () =>
                        new Headless.Primitives.DataEnvelope<EnvelopeUser>(new EnvelopeUser("Ada"))
                    )
                    .AllowAnonymous();
                app.MapGet(
                        "/envelopes/maybe-user",
                        Results<Ok<Headless.Primitives.DataEnvelope<EnvelopeUser?>>, NotFound> () =>
                            TypedResults.NotFound()
                    )
                    .AllowAnonymous();
                app.MapGet("/envelopes/count", () => new Headless.Primitives.DataEnvelope<int>(1)).AllowAnonymous();
                app.MapGet("/envelopes/maybe-count", () => new Headless.Primitives.DataEnvelope<int?>(null))
                    .AllowAnonymous();
                app.MapGet("/envelopes/only-nullable", Headless.Primitives.DataEnvelope<EnvelopeOrder?> () => new(null))
                    .AllowAnonymous();
            },
            "v1",
            AbortToken
        );

        document.ShouldBeValidOpenApi("the Minimal API envelopes");
        _ResponseReference(document, "/envelopes/user").Should().Be(_Envelope);
        _ResponseReference(document, "/envelopes/maybe-user").Should().Be(_NullableEnvelope);
        _ShouldBeNonNullableUser(document.Schema("DataEnvelopeOfEnvelopeUser"));
        _ShouldBeNullableUser(document.Schema("DataEnvelopeOfNullableEnvelopeUser"));

        // A Nullable<int> argument is part of the runtime type, which the default naming used to drop: both envelopes
        // were published as DataEnvelopeOfint, and the second one reused the first one's non-nullable schema.
        _ResponseReference(document, "/envelopes/count").Should().Be("#/components/schemas/DataEnvelopeOfint");
        _ResponseReference(document, "/envelopes/maybe-count")
            .Should()
            .Be("#/components/schemas/DataEnvelopeOfNullableint");
        document.Schema("DataEnvelopeOfint")["properties"]!["data"]!.Types().Should().Equal("integer");
        document.Schema("DataEnvelopeOfNullableint")["properties"]!["data"]!
            .Types()
            .Should()
            .BeEquivalentTo(["null", "integer"]);

        // A component only the nullable use referred to is not left behind with the wrong nullability.
        _ResponseReference(document, "/envelopes/only-nullable")
            .Should()
            .Be("#/components/schemas/DataEnvelopeOfNullableEnvelopeOrder");
        document["components"]!["schemas"]!["DataEnvelopeOfEnvelopeOrder"].Should().BeNull();
    }

    [Fact]
    public async Task should_resolve_generic_members_from_the_annotations_of_the_type_that_uses_them()
    {
        var document = await _GetMvcDocumentAsync();

        var holder = document.Schema("EnvelopeHolder");
        ((string?)holder["properties"]!["current"]!["$ref"]).Should().Be(_Envelope);
        ((string?)holder["properties"]!["previous"]!["$ref"]).Should().Be(_NullableEnvelope);
        holder.Required().Should().BeEquivalentTo(["current", "previous"]);
    }

    [Fact]
    public async Task should_carry_the_argument_into_nested_generic_and_inherited_members()
    {
        var document = await _GetMvcDocumentAsync();

        _ResponseReference(document, "/mvc/pairs/user").Should().Be("#/components/schemas/PairOfEnvelopeUser");
        _ResponseReference(document, "/mvc/pairs/maybe-user")
            .Should()
            .Be("#/components/schemas/PairOfNullableEnvelopeUser");

        var pair = document.Schema("PairOfEnvelopeUser");
        ((string?)pair["properties"]!["first"]!["$ref"]).Should().Be("#/components/schemas/EnvelopeUser");
        ((string?)pair["properties"]!["inner"]!["$ref"]).Should().Be(_Envelope);
        // A member declared T? may be null whatever the argument is.
        _ShouldBeNullableReference(pair["properties"]!["fallback"]!, "#/components/schemas/EnvelopeUser");
        pair.Required().Should().BeEquivalentTo(["first", "inner"]);

        var nullablePair = document.Schema("PairOfNullableEnvelopeUser");
        _ShouldBeNullableReference(nullablePair["properties"]!["first"]!, "#/components/schemas/EnvelopeUser");
        ((string?)nullablePair["properties"]!["inner"]!["$ref"]).Should().Be(_NullableEnvelope);
        // A required member stays required where it may be null.
        nullablePair.Required().Should().BeEquivalentTo(["first", "inner"]);

        // A member a generic base type declares follows the argument the derived type passes it.
        _ResponseReference(document, "/mvc/pages/maybe-user")
            .Should()
            .Be("#/components/schemas/NamedPageOfNullableEnvelopeUser");
        _ShouldBeNullableReference(
            document.Schema("NamedPageOfNullableEnvelopeUser")["properties"]!["head"]!,
            "#/components/schemas/EnvelopeUser"
        );
        ((string?)document.Schema("NamedPageOfEnvelopeUser")["properties"]!["head"]!["$ref"])
            .Should()
            .Be("#/components/schemas/EnvelopeUser");
    }

    [Theory]
    [InlineData("OptionalUserEnvelope")]
    [InlineData("OptionalUserPageOfEnvelopeOrder")]
    [InlineData("MostlyNullableUserEnvelope")]
    public async Task should_preserve_a_concrete_nullable_argument_in_a_generic_base_type(string schemaId)
    {
        var document = await _GetMvcDocumentAsync();

        document.ShouldBeValidOpenApi("the inherited envelopes");
        var envelope = document.Schema(schemaId);
        _ShouldBeNullableReference(envelope["properties"]!["data"]!, "#/components/schemas/EnvelopeUser");
        envelope.Required().Should().NotContain("data");
    }

    [Fact]
    public async Task should_keep_a_nullable_value_argument_in_a_generic_base_type_nullable()
    {
        var document = await _GetMvcDocumentAsync();

        var envelope = document.Schema("OptionalCountEnvelope");
        envelope["properties"]!["data"]!.Types().Should().BeEquivalentTo(["null", "integer"]);
        envelope.Required().Should().NotContain("data");
    }

    [Fact]
    public async Task should_require_a_concrete_non_nullable_argument_in_a_generic_base_type()
    {
        var document = await _GetMvcDocumentAsync();

        var envelope = document.Schema("UserEnvelope");
        ((string?)envelope["properties"]!["data"]!["$ref"]).Should().Be("#/components/schemas/EnvelopeUser");
        envelope["properties"]!["data"]!["oneOf"].Should().BeNull();
        envelope.Required().Should().Equal("data");
    }

    [Fact]
    public async Task should_reuse_the_plain_component_when_a_nullable_argument_changes_no_member()
    {
        var document = await _GetMvcDocumentAsync();

        // Batch<T> uses T only as a collection element, which is published non-nullable either way.
        _ResponseReference(document, "/mvc/batches/user").Should().Be("#/components/schemas/BatchOfEnvelopeUser");
        _ResponseReference(document, "/mvc/batches/maybe-user").Should().Be("#/components/schemas/BatchOfEnvelopeUser");
        document["components"]!["schemas"]!["BatchOfNullableEnvelopeUser"].Should().BeNull();
    }

    [Fact]
    public async Task should_resolve_recursive_and_polymorphic_members_and_avoid_taken_ids()
    {
        var document = await _GetMvcDocumentAsync();

        // A variant of a recursive type refers to itself, not to the plain component.
        _ResponseReference(document, "/mvc/chains/maybe-user")
            .Should()
            .Be("#/components/schemas/ChainOfNullableEnvelopeUser");
        var chain = document.Schema("ChainOfNullableEnvelopeUser")["properties"]!;
        _ShouldBeNullableReference(chain["value"]!, "#/components/schemas/EnvelopeUser");
        _ShouldBeNullableReference(chain["next"]!, "#/components/schemas/ChainOfNullableEnvelopeUser");

        // The members of each derived type of a polymorphic response are resolved from that type's own annotations; the
        // generator names a derived type's component after its base.
        ((string?)document.Schema("EnvelopeShapeEnvelopeCircle")["properties"]!["label"]!["$ref"])
            .Should()
            .Be(_NullableEnvelope);

        // A variant id another component already uses gets the first free numeric suffix.
        _ResponseReference(document, "/mvc/boxes/maybe-user")
            .Should()
            .Be("#/components/schemas/BoxOfNullableEnvelopeUser2");
        document.Schema("BoxOfNullableEnvelopeUser")["properties"]!["label"]!.Types().Should().Equal("string");
    }

    [Fact]
    public async Task should_prune_unreferenced_replaced_generic_components_and_retain_transitively_referenced_ones()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                // Both PairOfEnvelopeUser and DataEnvelopeOfEnvelopeUser are replaced by the nullable endpoint,
                // but PairOfEnvelopeUser is referenced by /pairs/user and transitively references
                // DataEnvelopeOfEnvelopeUser, so both must stay.
                app.MapGet("/pairs/user", Pair<EnvelopeUser> () => throw new NotSupportedException())
                    .AllowAnonymous();
                app.MapGet("/pairs/maybe-user", Pair<EnvelopeUser?> () => throw new NotSupportedException())
                    .AllowAnonymous();

                // Only nullable uses exist for EnvelopeOrder, so PairOfEnvelopeOrder, DataEnvelopeOfEnvelopeOrder,
                // and the self-recursive ChainOfEnvelopeOrder are all unreachable and must be pruned.
                app.MapGet("/pairs/maybe-order", Pair<EnvelopeOrder?> () => throw new NotSupportedException())
                    .AllowAnonymous();
                app.MapGet("/chains/maybe-order", Chain<EnvelopeOrder?> () => throw new NotSupportedException())
                    .AllowAnonymous();
            },
            "v1",
            AbortToken
        );

        document.ShouldBeValidOpenApi("transitive generic component pruning");

        var schemas = document["components"]!["schemas"]!;
        schemas["PairOfEnvelopeUser"].Should().NotBeNull();
        schemas["DataEnvelopeOfEnvelopeUser"].Should().NotBeNull();
        schemas["PairOfNullableEnvelopeUser"].Should().NotBeNull();
        schemas["DataEnvelopeOfNullableEnvelopeUser"].Should().NotBeNull();

        schemas["PairOfEnvelopeOrder"].Should().BeNull();
        schemas["DataEnvelopeOfEnvelopeOrder"].Should().BeNull();
        schemas["ChainOfEnvelopeOrder"].Should().BeNull();
        schemas["PairOfNullableEnvelopeOrder"].Should().NotBeNull();
        schemas["DataEnvelopeOfNullableEnvelopeOrder"].Should().NotBeNull();
        schemas["ChainOfNullableEnvelopeOrder"].Should().NotBeNull();
    }

    [Fact]
    public async Task should_retain_replaced_generic_components_referenced_by_pattern_properties_definitions_or_discriminator()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi("v1", options =>
                {
                    // Attach non-candidate schemas referencing replaced components only through PatternProperties,
                    // Definitions, and Discriminator.Mapping before GenericNullabilityTransformer prunes them.
                    options.AddOperationTransformer(
                        (_, context, _) =>
                        {
                            if (context.Document is not { } doc)
                            {
                                return Task.CompletedTask;
                            }

                            doc.Components ??= new OpenApiComponents();
                            doc.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal);
                            doc.Components.Schemas.TryAdd(
                                "PatternRefHolder",
                                new OpenApiSchema
                                {
                                    Type = JsonSchemaType.Object,
                                    PatternProperties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                                    {
                                        ["^x-"] = new OpenApiSchemaReference("DataEnvelopeOfEnvelopeOrder", doc),
                                    },
                                    Definitions = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                                    {
                                        ["pair"] = new OpenApiSchemaReference("PairOfEnvelopeOrder", doc),
                                    },
                                    Discriminator = new OpenApiDiscriminator
                                    {
                                        PropertyName = "kind",
                                        Mapping = new Dictionary<string, OpenApiSchemaReference>(StringComparer.Ordinal)
                                        {
                                            ["chain"] = new OpenApiSchemaReference("ChainOfEnvelopeOrder", doc),
                                        },
                                    },
                                }
                            );

                            return Task.CompletedTask;
                        }
                    );
                }),
            app =>
            {
                app.MapGet("/envelopes/maybe-order", Headless.Primitives.DataEnvelope<EnvelopeOrder?> () => new(null))
                    .AllowAnonymous();
                app.MapGet("/pairs/maybe-order", Pair<EnvelopeOrder?> () => throw new NotSupportedException())
                    .AllowAnonymous();
                app.MapGet("/chains/maybe-order", Chain<EnvelopeOrder?> () => throw new NotSupportedException())
                    .AllowAnonymous();
            },
            "v1",
            AbortToken
        );

        var schemas = document["components"]!["schemas"]!;
        schemas["DataEnvelopeOfEnvelopeOrder"].Should().NotBeNull();
        schemas["PairOfEnvelopeOrder"].Should().NotBeNull();
        schemas["ChainOfEnvelopeOrder"].Should().NotBeNull();
    }

    [Fact]
    public async Task should_reuse_derived_json_serializer_options_across_document_generations()
    {
        var inner = new DefaultJsonTypeInfoResolver();
        var resolver = new CountingJsonTypeInfoResolver(inner);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolver = resolver);
        builder.Services.AddHeadlessOpenApi("v1");

        await using var app = builder.Build();
        app.MapGet("/envelopes/maybe-user", Headless.Primitives.DataEnvelope<EnvelopeUser?> () => new(null))
            .AllowAnonymous();
        app.MapOpenApi().AllowAnonymous();

        await app.StartAsync(AbortToken);

        try
        {
            using var client = app.GetTestClient();

            using (var firstResponse = await client.GetAsync("/openapi/v1.json", AbortToken))
            {
                var firstJson = await firstResponse.Content.ReadAsStringAsync(AbortToken);
                firstResponse.IsSuccessStatusCode.Should().BeTrue(firstJson);
                JsonNode.Parse(firstJson)!.ShouldBeValidOpenApi("first document");
            }

            var countAfterFirst = resolver.CountFor(typeof(Headless.Primitives.DataEnvelope<EnvelopeUser>));
            countAfterFirst.Should().BePositive();

            using (var secondResponse = await client.GetAsync("/openapi/v1.json", AbortToken))
            {
                var secondJson = await secondResponse.Content.ReadAsStringAsync(AbortToken);
                secondResponse.IsSuccessStatusCode.Should().BeTrue(secondJson);
                JsonNode.Parse(secondJson)!.ShouldBeValidOpenApi("second document");
            }

            // Reusing the cached derived JsonSerializerOptions avoids re-resolving JsonTypeInfo on subsequent
            // generations of the document.
            resolver.CountFor(typeof(Headless.Primitives.DataEnvelope<EnvelopeUser>)).Should().Be(countAfterFirst);
        }
        finally
        {
            await app.StopAsync(AbortToken);
        }
    }

    [Fact]
    public async Task should_preserve_nullable_generic_variant_reached_through_a_non_generic_type_while_base_is_building()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
                app.MapGet("/mutual", MutualBox<EnvelopeUser> () => throw new NotSupportedException()).AllowAnonymous(),
            "v1",
            AbortToken
        );

        document.ShouldBeValidOpenApi("mutual recursive generic and non-generic types");
        var baseBox = document.Schema("MutualBoxOfEnvelopeUser");
        ((string?)baseBox["properties"]!["value"]!["$ref"]).Should().Be("#/components/schemas/EnvelopeUser");
        baseBox["properties"]!["value"]!["oneOf"].Should().BeNull();

        var wrapper = document.Schema("MutualWrapper");
        _ShouldBeNullableReference(
            wrapper["properties"]!["maybeBox"]!,
            "#/components/schemas/MutualBoxOfNullableEnvelopeUser"
        );
        _ShouldBeNullableReference(
            document.Schema("MutualBoxOfNullableEnvelopeUser")["properties"]!["value"]!,
            "#/components/schemas/EnvelopeUser"
        );
    }

    [Fact]
    public async Task should_preserve_explicit_nullable_type_parameter_on_nested_generic_members_and_generic_base_types()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                app.MapGet("/outer", OuterWithNullableInner<EnvelopeUser> () => throw new NotSupportedException())
                    .AllowAnonymous();
                app.MapGet("/base-nullable", NullableBaseWrapper<EnvelopeUser> () => throw new NotSupportedException())
                    .AllowAnonymous();
            },
            "v1",
            AbortToken
        );

        document.ShouldBeValidOpenApi("explicit T? in nested generic and generic base");
        var outer = document.Schema("OuterWithNullableInnerOfEnvelopeUser");
        ((string?)outer["properties"]!["maybeInner"]!["$ref"]).Should().Be(_NullableEnvelope);
        _ShouldBeNullableUser(document.Schema("DataEnvelopeOfNullableEnvelopeUser"));

        var baseWrapper = document.Schema("NullableBaseWrapperOfEnvelopeUser");
        _ShouldBeNullableReference(baseWrapper["properties"]!["data"]!, "#/components/schemas/EnvelopeUser");
        baseWrapper.Required().Should().NotContain("data");
    }

    [Fact]
    public async Task should_resolve_each_status_branch_nullability_independently_in_a_typed_results_union()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
                app.MapGet(
                        "/union",
                        Results<
                            Ok<Headless.Primitives.DataEnvelope<EnvelopeUser>>,
                            Accepted<Headless.Primitives.DataEnvelope<EnvelopeUser?>>
                        > () =>
                            TypedResults.Accepted(
                                (string?)null,
                                new Headless.Primitives.DataEnvelope<EnvelopeUser?>(null)
                            )
                    )
                    .AllowAnonymous(),
            "v1",
            AbortToken
        );

        document.ShouldBeValidOpenApi("typed results union with distinct generic nullability per status");
        var responses = document.Operation("/union", "get")["responses"]!;
        ((string?)responses["200"]!["content"]!["application/json"]!["schema"]!["$ref"]).Should().Be(_Envelope);
        ((string?)responses["202"]!["content"]!["application/json"]!["schema"]!["$ref"]).Should().Be(_NullableEnvelope);
    }

    [Fact]
    public async Task should_not_copy_target_component_description_onto_replaced_ref_siblings_and_should_preserve_ref_deprecated()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
                app.MapGet("/ref-siblings", RefSiblingEnvelopeHolder () => throw new NotSupportedException())
                    .AllowAnonymous(),
            "v1",
            AbortToken
        );

        document.ShouldBeValidOpenApi("replaced generic ref siblings");
        var holder = document.Schema("RefSiblingEnvelopeHolder")["properties"]!;
        ((string?)holder["previous"]!["$ref"]).Should().Be(_NullableEnvelope);
        holder["previous"]!["description"].Should().BeNull();
        holder["previous"]!["examples"].Should().BeNull();
        ((string?)holder["legacy"]!["$ref"]).Should().Be(_NullableEnvelope);
        ((bool?)holder["legacy"]!["deprecated"]).Should().BeTrue();
        holder["legacy"]!["description"].Should().BeNull();
    }

    [Fact]
    public async Task should_publish_valid_distinct_schema_ids_for_generic_array_arguments()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                app.MapGet("/arrays/ints", Headless.Primitives.DataEnvelope<int?[]> () => new([])).AllowAnonymous();
                app.MapGet("/arrays/guids", Headless.Primitives.DataEnvelope<Guid?[]> () => new([])).AllowAnonymous();
                app.MapGet("/arrays/nullable-users", Headless.Primitives.DataEnvelope<EnvelopeUser[]?> () => new(null))
                    .AllowAnonymous();
            },
            "v1",
            AbortToken
        );

        document.ShouldBeValidOpenApi("generic array arguments");
        _ResponseReference(document, "/arrays/ints")
            .Should()
            .Be("#/components/schemas/DataEnvelopeOfArrayOfNullableint");
        _ResponseReference(document, "/arrays/guids")
            .Should()
            .Be("#/components/schemas/DataEnvelopeOfArrayOfNullableGuid");
        _ResponseReference(document, "/arrays/nullable-users")
            .Should()
            .Be("#/components/schemas/DataEnvelopeOfNullableArrayOfEnvelopeUser");

        document.Schema("DataEnvelopeOfArrayOfNullableint")["properties"]!["data"]!["items"]!
            .Types()
            .Should()
            .BeEquivalentTo(["null", "integer"]);
        document.Schema("DataEnvelopeOfArrayOfNullableGuid")["properties"]!["data"]!["items"]!
            .Types()
            .Should()
            .BeEquivalentTo(["null", "string"]);
    }

    private sealed class CountingJsonTypeInfoResolver(IJsonTypeInfoResolver inner) : IJsonTypeInfoResolver
    {
        private readonly ConcurrentDictionary<Type, int> _counts = new();

        public int CountFor(Type type) => _counts.GetValueOrDefault(type);

        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            _counts.AddOrUpdate(type, 1, static (_, count) => count + 1);

            return inner.GetTypeInfo(type, options);
        }
    }

    private static readonly SharedDocuments _MvcDocuments = new(cancellationToken =>
        OpenApiTestHost.GetDocumentsAsync(
            builder =>
            {
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(EnvelopesController)))
                    );
                builder.Services.AddHeadlessOpenApi();
            },
            app => app.MapControllers(),
            ["v1"],
            cancellationToken
        )
    );

    private static Task<JsonNode> _GetMvcDocumentAsync() => _MvcDocuments.ReadAsync("v1", AbortToken);

    private static string? _ResponseReference(JsonNode document, string path)
    {
        return (string?)
            document.Operation(path, "get")["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["$ref"];
    }

    private static void _ShouldBeNonNullableUser(JsonNode envelope)
    {
        // The member's comment stays beside the reference.
        envelope["properties"]!["data"]!.ShouldBeJson(
            """{"$ref":"#/components/schemas/EnvelopeUser","description":"The wrapped value."}"""
        );
        envelope.Required().Should().Equal("data");
    }

    private static void _ShouldBeNullableUser(JsonNode envelope)
    {
        _ShouldBeNullableReference(envelope["properties"]!["data"]!, "#/components/schemas/EnvelopeUser");
        // The constructor parameter keeps the member required even where it may be null.
        envelope.Required().Should().Equal("data");
    }

    private static void _ShouldBeNullableReference(JsonNode property, string reference)
    {
        property["oneOf"].ShouldBeJson($$"""[{"$ref":"{{reference}}"},{"type":"null"}]""");
    }
}

public sealed record EnvelopeUser(string Name);

public sealed record EnvelopeOrder(string Number);

public sealed class EnvelopeHolder
{
    public required Headless.Primitives.DataEnvelope<EnvelopeUser> Current { get; init; }

    public required Headless.Primitives.DataEnvelope<EnvelopeUser?> Previous { get; init; }
}

public sealed class Pair<T>
{
    public required T First { get; init; }

    public required Headless.Primitives.DataEnvelope<T> Inner { get; init; }

    public T? Fallback { get; init; }
}

public class Page<T>
{
    public required T Head { get; init; }
}

public sealed class NamedPage<T> : Page<T>
{
    public required string Name { get; init; }
}

public class BaseEnvelope<T>
{
    public T Data { get; init; } = default!;
}

public sealed class OptionalUserEnvelope : BaseEnvelope<EnvelopeUser?>;

public sealed class UserEnvelope : BaseEnvelope<EnvelopeUser>;

public sealed class OptionalCountEnvelope : BaseEnvelope<int?>;

// Mostly nullable members give the type a nullable NullableContext, the case where the compiler is most likely to
// fold the base list into the context instead of writing it on the type.
public sealed class MostlyNullableUserEnvelope : BaseEnvelope<EnvelopeUser?>
{
    public string? First { get; init; }

    public string? Second { get; init; }

    public string? Third { get; init; }
}

public sealed class OptionalUserPage<T> : BaseEnvelope<EnvelopeUser?>
{
    public required T Item { get; init; }
}

public sealed class Batch<T>
{
    public required IReadOnlyList<T> Items { get; init; }
}

public sealed class Chain<T>
{
    public required T Value { get; init; }

    public Chain<T>? Next { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(EnvelopeCircle), "circle")]
public abstract class EnvelopeShape;

public sealed class EnvelopeCircle : EnvelopeShape
{
    public required Headless.Primitives.DataEnvelope<EnvelopeUser?> Label { get; init; }
}

public sealed class Box<T>
{
    public required T Value { get; init; }
}

public sealed class BoxOfNullableEnvelopeUser
{
    public required string Label { get; init; }
}

public sealed class MutualBox<T>
{
    public required T Value { get; init; }

    public MutualWrapper? Other { get; init; }
}

public sealed class MutualWrapper
{
    public MutualBox<EnvelopeUser?>? MaybeBox { get; init; }
}

public sealed class OuterWithNullableInner<T>
{
    public required Headless.Primitives.DataEnvelope<T?> MaybeInner { get; init; }
}

public sealed class NullableBaseWrapper<T> : BaseEnvelope<T?>;

public sealed class RefSiblingEnvelopeHolder
{
    public required Headless.Primitives.DataEnvelope<EnvelopeUser?> Previous { get; init; }

    [Obsolete("Use Previous instead.")]
    public Headless.Primitives.DataEnvelope<EnvelopeUser?> Legacy { get; init; } = new(null);
}

[NonController]
[ApiController]
[Route("mvc")]
public sealed class EnvelopesController : ControllerBase
{
    [HttpGet("envelopes/user")]
    public Task<ActionResult<Headless.Primitives.DataEnvelope<EnvelopeUser>>> ReadUser() =>
        throw new NotSupportedException();

    [HttpGet("envelopes/maybe-user")]
    public Task<ActionResult<Headless.Primitives.DataEnvelope<EnvelopeUser?>>> ReadMaybeUser() =>
        throw new NotSupportedException();

    [HttpPost("envelopes/maybe-user")]
    public string PostMaybeUser([FromBody] Headless.Primitives.DataEnvelope<EnvelopeUser?> envelope) =>
        envelope.Data?.Name ?? "";

    [HttpGet("envelopes/declared")]
    [ProducesResponseType(typeof(Headless.Primitives.DataEnvelope<EnvelopeUser>), StatusCodes.Status200OK)]
    public IActionResult ReadDeclared() => throw new NotSupportedException();

    [HttpGet("holders")]
    public ActionResult<EnvelopeHolder> ReadHolder() => throw new NotSupportedException();

    [HttpGet("pairs/user")]
    public ActionResult<Pair<EnvelopeUser>> ReadPair() => throw new NotSupportedException();

    [HttpGet("pairs/maybe-user")]
    public ActionResult<Pair<EnvelopeUser?>> ReadMaybePair() => throw new NotSupportedException();

    [HttpGet("batches/user")]
    public ActionResult<Batch<EnvelopeUser>> ReadBatch() => throw new NotSupportedException();

    [HttpGet("batches/maybe-user")]
    public ActionResult<Batch<EnvelopeUser?>> ReadMaybeBatch() => throw new NotSupportedException();

    [HttpGet("chains/maybe-user")]
    public ActionResult<Chain<EnvelopeUser?>> ReadMaybeChain() => throw new NotSupportedException();

    [HttpGet("shapes")]
    public ActionResult<EnvelopeShape> ReadShape() => throw new NotSupportedException();

    [HttpGet("boxes/taken")]
    public ActionResult<BoxOfNullableEnvelopeUser> ReadTakenBox() => throw new NotSupportedException();

    [HttpGet("boxes/maybe-user")]
    public ActionResult<Box<EnvelopeUser?>> ReadMaybeBox() => throw new NotSupportedException();

    [HttpGet("pages/user")]
    public ActionResult<NamedPage<EnvelopeUser>> ReadPage() => throw new NotSupportedException();

    [HttpGet("pages/maybe-user")]
    public ActionResult<NamedPage<EnvelopeUser?>> ReadMaybePage() => throw new NotSupportedException();

    [HttpGet("envelopes/inherited/maybe-user")]
    public ActionResult<OptionalUserEnvelope> ReadInheritedMaybeUser() => throw new NotSupportedException();

    [HttpGet("envelopes/inherited/mostly-nullable")]
    public ActionResult<MostlyNullableUserEnvelope> ReadMostlyNullableUser() => throw new NotSupportedException();

    [HttpGet("envelopes/inherited/maybe-count")]
    public ActionResult<OptionalCountEnvelope> ReadInheritedMaybeCount() => throw new NotSupportedException();

    [HttpGet("envelopes/inherited/user")]
    public ActionResult<UserEnvelope> ReadInheritedUser() => throw new NotSupportedException();

    [HttpGet("pages/concrete-maybe-user")]
    public ActionResult<OptionalUserPage<EnvelopeOrder>> ReadConcreteMaybeUserPage() =>
        throw new NotSupportedException();
}
