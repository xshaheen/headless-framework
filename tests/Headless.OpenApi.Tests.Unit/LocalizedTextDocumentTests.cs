// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using FluentValidation;
using Headless.Api;
using Headless.OpenApi;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Pins how <see cref="LocalizedText"/> is published in OpenAPI documents: as a named object-map component with
/// string values, supporting nullability, collections, dictionaries, generic envelopes, FluentValidation, XML
/// documentation comments, API surfaces, and custom inline reference-id policies.
/// </summary>
public sealed class LocalizedTextDocumentTests : TestBase
{
    private static readonly SharedDocuments _Documents = new(cancellationToken =>
        OpenApiTestHost.GetDocumentsAsync(
            builder =>
            {
                builder.Services.AddScoped<IValidator<CatalogItemView>, CatalogItemViewValidator>();
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                        manager.FeatureProviders.Add(
                            new SingleControllerFeatureProvider(typeof(CatalogItemsController))
                        )
                    );
                builder.Services.AddHeadlessOpenApi();
            },
            app =>
            {
                app.MapControllers();
                app.MapPost("/catalog-items", (CreateCatalogItemRequest request) => TypedResults.Ok(request))
                    .AllowAnonymous();
                app.MapPost("/catalog-items/view", (CatalogItemView view) => TypedResults.Ok(view)).AllowAnonymous();
                app.MapGet("/catalog-items/plain-envelope", () =>
                        TypedResults.Ok(new Headless.Primitives.DataEnvelope<LocalizedText>(LocalizedText.Empty))
                    )
                    .AllowAnonymous();
                app.MapGet(
                        "/catalog-items/nullable-envelope",
                        Ok<Headless.Primitives.DataEnvelope<LocalizedText?>> () =>
                            TypedResults.Ok(new Headless.Primitives.DataEnvelope<LocalizedText?>(null))
                    )
                    .AllowAnonymous();
            },
            ["v1"],
            cancellationToken
        )
    );

    private static Task<JsonNode> _GetDocumentAsync() => _Documents.ReadAsync("v1", AbortToken);

    [Fact]
    public async Task should_publish_localized_text_component_as_object_map_of_strings_with_xml_summary()
    {
        var document = await _GetDocumentAsync();

        document.ShouldBeValidOpenApi("the LocalizedText document");

        var localizedText = document.Schema("LocalizedText");
        localizedText.Types().Should().Equal("object");
        localizedText["properties"].Should().BeNull();
        localizedText["additionalProperties"].ShouldBeJson("""{"type":"string"}""");
        ((string?)localizedText["description"]).Should().Contain("BCP-47");
    }

    [Fact]
    public async Task should_publish_non_nullable_and_nullable_localized_text_properties_with_xml_comments()
    {
        var document = await _GetDocumentAsync();

        // Class with init properties: RequiredSchemaTransformer requires only non-nullable (and NotNull-validated) members.
        var view = document.Schema("CatalogItemView");
        view.Required().Should().BeEquivalentTo(["name", "labels", "nestedLabels", "sections", "requiredNote"]);

        var viewProperties = view["properties"]!;
        viewProperties["name"]
            .ShouldBeJson(
                """{"$ref":"#/components/schemas/LocalizedText","description":"The localized display name."}"""
            );

        // Nullable property stays out of required, keeps null last, and lifts its property summary onto the oneOf.
        var description = viewProperties["description"]!;
        ((string?)description["description"]).Should().Be("Optional localized description.");
        var alternatives = description["oneOf"]!.AsArray();
        alternatives.Should().HaveCount(2);
        alternatives[0].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");
        alternatives[1].ShouldBeJson("""{"type":"null"}""");

        // FluentValidation NotNull collapses the nullable reference into a required $ref.
        viewProperties["requiredNote"]
            .ShouldBeJson(
                """{"$ref":"#/components/schemas/LocalizedText","description":"A note enforced non-null by validation."}"""
            );

        // Positional record: param comments carry through; required constructor parameters stay required while defaulted nullable ones stay optional and admit null last.
        var recordSchema = document.Schema("CreateCatalogItemRequest");
        recordSchema.Required().Should().BeEquivalentTo(["name", "description"]);

        var recordProperties = recordSchema["properties"]!;
        recordProperties["name"]
            .ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText","description":"The item title."}""");
        var recordDescription = recordProperties["description"]!;
        ((string?)recordDescription["description"]).Should().Be("Optional item summary.");
        var recordAlternatives = recordDescription["oneOf"]!.AsArray();
        recordAlternatives.Should().HaveCount(2);
        recordAlternatives[0].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");
        recordAlternatives[1].ShouldBeJson("""{"type":"null"}""");

        var recordSubtitle = recordProperties["subtitle"]!;
        ((string?)recordSubtitle["description"]).Should().Be("Optional localized subtitle.");
        var subtitleAlternatives = recordSubtitle["oneOf"]!.AsArray();
        subtitleAlternatives.Should().HaveCount(2);
        subtitleAlternatives[0].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");
        subtitleAlternatives[1].ShouldBeJson("""{"type":"null"}""");
    }

    [Fact]
    public async Task should_publish_typed_items_for_collections_and_dictionaries_of_localized_text()
    {
        var document = await _GetDocumentAsync();

        var properties = document.Schema("CatalogItemView")["properties"]!;

        var labels = properties["labels"]!;
        labels.Types().Should().Equal("array");
        ((string?)labels["description"]).Should().Be("Localized labels for the item.");
        labels["items"].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");

        var nestedLabels = properties["nestedLabels"]!;
        nestedLabels.Types().Should().Equal("array");
        nestedLabels["items"]!["items"].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");

        var sections = properties["sections"]!;
        sections.Types().Should().Equal("object");
        sections["additionalProperties"].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");

        var optionalLabels = properties["optionalLabels"]!;
        optionalLabels.Types().Should().BeEquivalentTo(["null", "array"]);
        optionalLabels["items"].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");
        document.Schema("CatalogItemView").Required().Should().NotContain("optionalLabels");
    }

    [Fact]
    public async Task should_register_localized_text_component_when_only_collections_or_dictionaries_use_it()
    {
        var listDocument = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
                app.MapPost("/labels", (IReadOnlyList<LocalizedText> labels) => TypedResults.Ok(labels))
                    .AllowAnonymous(),
            "v1",
            AbortToken
        );

        listDocument.ShouldBeValidOpenApi("the collection-only LocalizedText document");
        listDocument.Schema("LocalizedText")["additionalProperties"].ShouldBeJson("""{"type":"string"}""");
        var listBody = listDocument.Operation("/labels", "post")["requestBody"]!["content"]!["application/json"]![
            "schema"
        ]!;
        listBody.Types().Should().Equal("array");
        listBody["items"].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");

        var dictionaryDocument = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
                app.MapPost("/sections", (IReadOnlyDictionary<string, LocalizedText> sections) =>
                        TypedResults.Ok(sections)
                    )
                    .AllowAnonymous(),
            "v1",
            AbortToken
        );

        dictionaryDocument.ShouldBeValidOpenApi("the dictionary-only LocalizedText document");
        dictionaryDocument.Schema("LocalizedText")["additionalProperties"].ShouldBeJson("""{"type":"string"}""");
        var dictBody = dictionaryDocument.Operation("/sections", "post")["requestBody"]!["content"]![
            "application/json"
        ]!["schema"]!;
        dictBody.Types().Should().Equal("object");
        dictBody["additionalProperties"].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");
    }

    [Fact]
    public async Task should_publish_localized_text_in_mvc_endpoints_and_generic_envelopes()
    {
        var document = await _GetDocumentAsync();

        var mvcResponse = document.Operation("/mvc/catalog-items", "post")["responses"]!["200"]!["content"]![
            "application/json"
        ]!["schema"]!;
        mvcResponse.ShouldBeJson("""{"$ref":"#/components/schemas/CreateCatalogItemRequest"}""");

        var plainEnvelope = document.Schema("DataEnvelopeOfLocalizedText");
        plainEnvelope.Required().Should().Equal("data");
        ((string?)plainEnvelope["properties"]!["data"]!["$ref"]).Should().Be("#/components/schemas/LocalizedText");

        var nullableEnvelope = document.Schema("DataEnvelopeOfNullableLocalizedText");
        var dataAlternatives = nullableEnvelope["properties"]!["data"]!["oneOf"]!.AsArray();
        dataAlternatives.Should().HaveCount(2);
        dataAlternatives[0].ShouldBeJson("""{"$ref":"#/components/schemas/LocalizedText"}""");
        dataAlternatives[1].ShouldBeJson("""{"type":"null"}""");
    }

    [Fact]
    public async Task should_work_through_surface_documents_and_direct_add_headless_transformers()
    {
        var surfaceDocument = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder.Services.AddHeadlessApiSurfaces(surfaces => surfaces.Add("catalog"));
                builder.Services.AddHeadlessApiSurfaceDocuments();
            },
            app =>
                app.MapApiSurface("catalog")
                    .MapPost("/items", (CreateCatalogItemRequest request) => TypedResults.Ok(request))
                    .AllowAnonymous(),
            "catalog",
            AbortToken
        );

        surfaceDocument.ShouldBeValidOpenApi("the surface LocalizedText document");
        surfaceDocument.Schema("LocalizedText")["additionalProperties"].ShouldBeJson("""{"type":"string"}""");

        var nativeDocument = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddOpenApi("v1", options => options.AddHeadlessTransformers()),
            app =>
                app.MapPost("/items", (CreateCatalogItemRequest request) => TypedResults.Ok(request)).AllowAnonymous(),
            "v1",
            AbortToken
        );

        nativeDocument.ShouldBeValidOpenApi("the native AddHeadlessTransformers LocalizedText document");
        nativeDocument.Schema("LocalizedText")["additionalProperties"].ShouldBeJson("""{"type":"string"}""");
    }

    [Fact]
    public async Task should_inline_localized_text_cleanly_when_reference_ids_are_disabled_for_it()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
                builder.Services.AddHeadlessOpenApi(configure: options =>
                {
                    var previous = options.CreateSchemaReferenceId;
                    options.CreateSchemaReferenceId = typeInfo =>
                        typeInfo.Type == typeof(LocalizedText) ? null : previous(typeInfo);
                }),
            app => app.MapPost("/items", (CatalogItemView view) => TypedResults.Ok(view)).AllowAnonymous(),
            "v1",
            AbortToken
        );

        document.ShouldBeValidOpenApi("the inlined LocalizedText document");
        document["components"]!["schemas"]!["LocalizedText"].Should().BeNull();

        var view = document.Schema("CatalogItemView");
        view.Required().Should().Contain("name").And.NotContain("description");

        var properties = view["properties"]!;
        properties["name"]!.Types().Should().Equal("object");
        properties["name"]!["additionalProperties"].ShouldBeJson("""{"type":"string"}""");
        properties["description"]!.Types().Should().BeEquivalentTo(["object", "null"]);
        properties["description"]!["additionalProperties"].ShouldBeJson("""{"type":"string"}""");
        properties["labels"]!["items"]!.Types().Should().Equal("object");
        properties["labels"]!["items"]!["additionalProperties"].ShouldBeJson("""{"type":"string"}""");
    }
}

/// <summary>Creates a catalog item.</summary>
/// <param name="Name">The item title.</param>
/// <param name="Description">Optional item summary.</param>
/// <param name="Subtitle">Optional localized subtitle.</param>
public sealed record CreateCatalogItemRequest(
    LocalizedText Name,
    LocalizedText? Description,
    LocalizedText? Subtitle = null
);

/// <summary>A catalog item view with localized fields.</summary>
public sealed class CatalogItemView
{
    /// <summary>The localized display name.</summary>
    public LocalizedText Name { get; init; } = LocalizedText.Empty;

    /// <summary>Optional localized description.</summary>
    public LocalizedText? Description { get; init; }

    /// <summary>Localized labels for the item.</summary>
    public IReadOnlyList<LocalizedText> Labels { get; init; } = [];

    /// <summary>Nested localized label groups.</summary>
    public IReadOnlyList<IReadOnlyList<LocalizedText>> NestedLabels { get; init; } = [];

    /// <summary>Localized sections keyed by section id.</summary>
    public Dictionary<string, LocalizedText> Sections { get; init; } = [];

    /// <summary>Optional localized labels.</summary>
    public IReadOnlyList<LocalizedText>? OptionalLabels { get; init; }

    /// <summary>A note enforced non-null by validation.</summary>
    public LocalizedText? RequiredNote { get; init; }
}

public sealed class CatalogItemViewValidator : AbstractValidator<CatalogItemView>
{
    public CatalogItemViewValidator()
    {
        RuleFor(x => x.RequiredNote).NotNull();
    }
}

[NonController]
[ApiController]
[AllowAnonymous]
[Route("mvc/catalog-items")]
public sealed class CatalogItemsController : ControllerBase
{
    [HttpPost]
    public ActionResult<CreateCatalogItemRequest> Create(CreateCatalogItemRequest request) => Ok(request);
}
