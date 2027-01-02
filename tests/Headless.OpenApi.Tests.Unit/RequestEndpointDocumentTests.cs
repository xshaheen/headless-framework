// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using FluentValidation;
using Headless.Api;
using Headless.Mediator;
using Headless.OpenApi;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Pins what a route mapped for a mediator request documents: its success status with the value's schema, where each
/// member binds, and the problem responses.
/// </summary>
public sealed class RequestEndpointDocumentTests : TestBase
{
    private static readonly SharedDocuments _Documents = new(cancellationToken =>
        OpenApiTestHost.GetDocumentsAsync(
            builder =>
            {
                builder.Services.AddHeadlessOpenApi();
                builder.Services.ConfigureHeadlessMinimalApi();
                builder.Services.AddUnusedHandler<FindItem, Result<ItemView>>();
                builder.Services.AddUnusedHandler<FindWrappedItem, Result<ItemView>>();
                builder.Services.AddUnusedHandler<CreateItem, Result<ItemView>>();
                builder.Services.AddUnusedHandler<DeleteItem, Result>();
                builder.Services.AddUnusedHandler<RenameItem, Result<ItemView>>();
                builder.Services.AddUnusedHandler<RenameMarkedItem, Result<ItemView>>();
                builder.Services.AddUnusedHandler<CloseItem, Result>();
                builder.Services.AddUnusedHandler<PlaceItem, Result>();
                builder.Services.AddUnusedHandler<RenameTaggedItem, Result>();
                builder.Services.AddUnusedHandler<CloseTaggedItem, Result>();
                builder.Services.AddUnusedHandler<DeleteTaggedItem, Result>();
                builder.Services.AddSingleton<IValidator<RenameItem>, RenameItemValidator>();
            },
            app =>
            {
                var items = app.MapGroup("/items").AllowAnonymous();
                items.MapGet<FindItem>("/{id}");
                items.MapPost<CreateItem>("/body");
                items.MapPost<CreateItem>("/created").Created((ItemView item) => $"/items/{item.Id}");
                items.MapPost<CreateItem>("/accepted").Accepted();
                items.MapPost<CreateItem>("/queued").Accepted((ItemView item) => $"/items/{item.Id}");
                items.MapDelete<DeleteItem>("/{id}");
                items.MapPut<RenameItem>("/{id}/name");
                items.MapPut<RenameMarkedItem>("/{id}/marked");
                items.MapPost<CloseItem>("/{id}/close");
                items.MapPost<PlaceItem>("/placed");
                items.MapPut<PlaceItem>("/placed/{shelf:int}");
                var tagged = app.MapGroup("/tagged").AllowAnonymous();
                tagged.MapPut<RenameTaggedItem>("/{id}").RequireIfMatch((RenameTaggedItem x) => x.Version);
                tagged.MapPost<CloseTaggedItem>("/{id}/close").RequireIfMatch((CloseTaggedItem x) => x.Version);
                tagged.MapDelete<DeleteTaggedItem>("/{id}").RequireIfMatch((DeleteTaggedItem x) => x.Version);
                items.MapGroup("/wrapped").WithDataEnvelope().MapGet<FindWrappedItem>("/{id}");
                items.MapPost("/import", ([FromForm] string name) => TypedResults.Ok(name)).WithName("ImportItem");
            },
            ["v1"],
            cancellationToken
        )
    );

    private static Task<JsonNode> _GetDocumentAsync() => _Documents.ReadAsync("v1", AbortToken);

    [Theory]
    [InlineData("/items/{id}", "get", "200")]
    [InlineData("/items/body", "post", "200")]
    [InlineData("/items/created", "post", "201")]
    [InlineData("/items/accepted", "post", "202")]
    [InlineData("/items/queued", "post", "202")]
    public async Task should_document_the_success_status_with_the_value_schema(
        string path,
        string method,
        string status
    )
    {
        var document = await _GetDocumentAsync();

        var responses = document.Operation(path, method)["responses"]!;

        responses.ExactStatusCodes().Should().Contain([status, "400", "404"]);
        ((string?)responses[status]!["content"]!["application/json"]!["schema"]!["$ref"])
            .Should()
            .Be("#/components/schemas/ItemView");
        document.ShouldBeValidOpenApi(path);
    }

    [Fact]
    public async Task should_document_the_data_envelope_of_a_group_with_a_required_value()
    {
        var document = await _GetDocumentAsync();

        var schema = document.Operation("/items/wrapped/{id}", "get")["responses"]!["200"]!["content"]![
            "application/json"
        ]!["schema"]!;
        var envelope = document["components"]!["schemas"]!["DataEnvelopeOfItemView"]!;

        ((string?)schema["$ref"]).Should().Be("#/components/schemas/DataEnvelopeOfItemView");
        ((string?)envelope["properties"]!["data"]!["$ref"]).Should().Be("#/components/schemas/ItemView");
        envelope["required"]!.AsArray().Select(static x => (string?)x).Should().Equal("data");
        document.ShouldBeValidOpenApi("/items/wrapped/{id}");
    }

    [Theory]
    [InlineData("/items/{id}", "get", "FindItem")]
    [InlineData("/items/{id}", "delete", "DeleteItem")]
    [InlineData("/items/{id}/name", "put", "RenameItem")]
    [InlineData("/items/{id}/close", "post", "CloseItem")]
    public async Task should_name_the_operation_after_the_request_it_sends(string path, string method, string id)
    {
        var document = await _GetDocumentAsync();

        ((string?)document.Operation(path, method)["operationId"]).Should().Be(id);
    }

    [Theory]
    [InlineData("/items/body", "PostItemsBody")]
    [InlineData("/items/created", "PostItemsCreated")]
    public async Task should_name_operations_that_send_the_same_request_after_their_paths(string path, string id)
    {
        var document = await _GetDocumentAsync();

        ((string?)document.Operation(path, "post")["operationId"]).Should().Be(id);
    }

    [Theory]
    [InlineData("/items/{id}", "get")]
    [InlineData("/items/body", "post")]
    [InlineData("/items/{id}/close", "post")]
    public async Task should_never_tag_an_operation_with_the_name_of_a_framework_class(string path, string method)
    {
        var document = await _GetDocumentAsync();

        var tags = document.Operation(path, method)["tags"]!.AsArray().Select(static tag => (string?)tag);

        tags.Should().ContainSingle().Which.Should().NotContain("Extensions").And.NotContain("RequestEndpoint");
    }

    [Fact]
    public async Task should_document_a_request_without_a_value_as_204_without_a_body()
    {
        var document = await _GetDocumentAsync();

        var responses = document.Operation("/items/{id}", "delete")["responses"]!;

        responses.ExactStatusCodes().Should().Contain("204").And.NotContain("200");
        responses["204"]!["content"].Should().BeNull();
    }

    [Fact]
    public async Task should_document_the_route_value_and_the_marked_body_of_a_write_bound_member_by_member()
    {
        var document = await _GetDocumentAsync();

        var operation = document.Operation("/items/{id}/marked", "put");

        var parameter = operation["parameters"]!.AsArray().Should().ContainSingle().Which!;
        ((string?)parameter["name"]).Should().Be("id");
        ((string?)parameter["in"]).Should().Be("path");
        ((string?)operation["requestBody"]!["content"]!["application/json"]!["schema"]!["$ref"])
            .Should()
            .Be("#/components/schemas/ItemName");
        operation["responses"]!.ExactStatusCodes().Should().Contain(["200", "400"]);
        document.ShouldBeValidOpenApi("/items/{id}/marked");
    }

    [Fact]
    public async Task should_document_a_member_the_route_names_as_a_path_parameter_only()
    {
        var document = await _GetDocumentAsync();

        var operation = document.Operation("/items/{id}/name", "put");
        var parameter = operation["parameters"]!.AsArray().Should().ContainSingle().Which!;
        var body = document["components"]!["schemas"]!["RenameItem"]!;

        ((string?)parameter["name"]).Should().Be("id");
        ((string?)parameter["in"]).Should().Be("path");
        ((bool?)parameter["required"]).Should().BeTrue();
        ((string?)parameter["description"]).Should().Be("The item to rename.");
        ((string?)parameter["schema"]!["type"]).Should().Be("string");
        ((int?)parameter["schema"]!["maxLength"]).Should().Be(8);
        ((string?)operation["requestBody"]!["content"]!["application/json"]!["schema"]!["$ref"])
            .Should()
            .Be("#/components/schemas/RenameItem");
        body["properties"]!.AsObject().Select(static x => x.Key).Should().Equal("name");
        body["required"]!.AsArray().Select(static x => (string?)x).Should().Equal("name");
        ((int?)body["properties"]!["name"]!["maxLength"]).Should().Be(40);
        document.ShouldBeValidOpenApi("/items/{id}/name");
    }

    [Theory]
    [InlineData("/items/body", "post")]
    [InlineData("/items/{id}/name", "put")]
    public async Task should_require_the_json_body_because_the_endpoint_refuses_a_missing_or_null_one(
        string path,
        string method
    )
    {
        var document = await _GetDocumentAsync();

        var body = document.Operation(path, method)["requestBody"]!;

        ((bool?)body["required"]).Should().BeTrue();
        ((string?)body["content"]!["application/json"]!["schema"]!["$ref"]).Should().NotBeNull();
    }

    [Fact]
    public async Task should_keep_a_member_in_the_body_schema_while_one_endpoint_reads_it_there()
    {
        var document = await _GetDocumentAsync();

        var parameter = document.Operation("/items/placed/{shelf}", "put")["parameters"]!.AsArray().Single()!;

        ((string?)parameter["schema"]!["type"]).Should().Be("integer");
        document["components"]!["schemas"]!["PlaceItem"]!["properties"]!
            .AsObject()
            .Select(static x => x.Key)
            .Should()
            .Equal("shelf", "name");
    }

    [Fact]
    public async Task should_document_no_body_for_a_write_bound_from_the_route_alone()
    {
        var document = await _GetDocumentAsync();

        var operation = document.Operation("/items/{id}/close", "post");

        operation["requestBody"].Should().BeNull();
        ((string?)operation["parameters"]!.AsArray().Should().ContainSingle().Which!["name"]).Should().Be("id");
        document["components"]!["schemas"]!.AsObject().Should().NotContainKey("CloseItem");
        operation["responses"]!.ExactStatusCodes().Should().Contain("204").And.NotContain("200");
    }

    [Theory]
    [InlineData("/tagged/{id}", "put")]
    [InlineData("/tagged/{id}/close", "post")]
    [InlineData("/tagged/{id}", "delete")]
    public async Task should_document_the_header_in_place_of_the_member_it_fills(string path, string method)
    {
        var document = await _GetDocumentAsync();

        var operation = document.Operation(path, method);
        var parameters = operation["parameters"]!.AsArray();

        parameters
            .Select(static x => $"{(string?)x!["in"]} {(string?)x["name"]}")
            .Should()
            .BeEquivalentTo("path id", "header If-Match");
        operation["responses"]!.ExactStatusCodes().Should().Contain(["400", "412", "428"]);
        document.ShouldBeValidOpenApi(path);
    }

    [Fact]
    public async Task should_leave_the_member_the_header_fills_out_of_the_body()
    {
        var document = await _GetDocumentAsync();

        var schemas = document["components"]!["schemas"]!;
        var body = schemas["RenameTaggedItem"]!;

        body["properties"]!.AsObject().Select(static x => x.Key).Should().Equal("name");
        body["required"]!.AsArray().Select(static x => (string?)x).Should().Equal("name");
        document.Operation("/tagged/{id}/close", "post")["requestBody"].Should().BeNull();
        schemas.AsObject().Should().NotContainKey("CloseTaggedItem");
    }

    [Theory]
    [InlineData("/items/body", "application/json")]
    [InlineData("/items/import", "multipart/form-data")]
    public async Task should_keep_the_content_type_a_request_body_accepts(string path, string contentType)
    {
        var document = await _GetDocumentAsync();

        document.Operation(path, "post")["requestBody"]!["content"]!
            .AsObject()
            .Select(content => content.Key)
            .Should()
            .Contain(contentType);
    }
}

public sealed record ItemView(string Id, string Name);

public sealed record FindItem(string Id) : IRequest<Result<ItemView>>;

public sealed record FindWrappedItem(string Id) : IRequest<Result<ItemView>>;

public sealed record CreateItem(string Name) : IRequest<Result<ItemView>>;

public sealed record DeleteItem(string Id) : IRequest;

public sealed record RenameTaggedItem(string Id, string Name, uint Version) : IRequest;

public sealed record CloseTaggedItem(string Id, uint Version) : IRequest;

public sealed record DeleteTaggedItem(string Id, uint Version) : IRequest;

public sealed record ItemName(string Name);

/// <summary>Renames an item.</summary>
/// <param name="Id">The item to rename.</param>
/// <param name="Name">The new name.</param>
public sealed record RenameItem(string Id, string Name) : IRequest<Result<ItemView>>;

public sealed record RenameMarkedItem(string Id, [FromBody] ItemName Body) : IRequest<Result<ItemView>>;

public sealed record PlaceItem(int Shelf, string Name) : IRequest;

public sealed class RenameItemValidator : AbstractValidator<RenameItem>
{
    public RenameItemValidator()
    {
        RuleFor(x => x.Id).MaximumLength(8);
        RuleFor(x => x.Name).MaximumLength(40);
    }
}

public sealed record CloseItem(string Id) : IRequest;
