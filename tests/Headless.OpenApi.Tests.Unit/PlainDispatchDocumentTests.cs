// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Headless.Api;
using Headless.OpenApi;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Pins what a route mapped for a mediator request that returns a plain value documents: its success status with the
/// value's schema, the binding 400, and the problem responses its handler raises by throwing.
/// </summary>
public sealed class PlainDispatchDocumentTests : TestBase
{
    private static readonly SharedDocuments _Documents = new(cancellationToken =>
        OpenApiTestHost.GetDocumentsAsync(
            builder =>
            {
                builder.Services.AddHeadlessOpenApi();
                builder.Services.ConfigureHeadlessMinimalApi();
            },
            app =>
            {
                var plain = app.MapGroup("/plain").AllowAnonymous();
                plain.MapGetRequest<FindPlainItem, PlainItemView>("/{id}");
                plain.MapPostRequest<CreatePlainItem, PlainItemView>("/items");
                plain.MapPostRequest<CreatePlainItem, PlainItemView>("/created", item => $"/plain/{item.Id}");
                plain.MapDeleteRequest<DeletePlainItem>("/{id}");
                plain.MapPutRequestFromParameters<RenamePlainItem, PlainItemView>("/{id}/name");
                plain.MapPostRequestFromParameters<ClosePlainItem>("/{id}/close");
                plain.MapPost("/import", ([FromForm] string name) => TypedResults.Ok(name)).WithName("ImportPlainItem");
            },
            ["v1"],
            cancellationToken
        )
    );

    private static Task<JsonNode> _GetDocumentAsync() => _Documents.ReadAsync("v1", AbortToken);

    [Theory]
    [InlineData("/plain/{id}", "get", "200")]
    [InlineData("/plain/items", "post", "200")]
    [InlineData("/plain/created", "post", "201")]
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
            .Be("#/components/schemas/PlainItemView");
        document.ShouldBeValidOpenApi(path);
    }

    [Theory]
    [InlineData("/plain/{id}", "get", "FindPlainItem")]
    [InlineData("/plain/{id}", "delete", "DeletePlainItem")]
    [InlineData("/plain/{id}/name", "put", "RenamePlainItem")]
    [InlineData("/plain/{id}/close", "post", "ClosePlainItem")]
    public async Task should_name_the_operation_after_the_request_it_sends(string path, string method, string id)
    {
        var document = await _GetDocumentAsync();

        ((string?)document.Operation(path, method)["operationId"]).Should().Be(id);
    }

    [Theory]
    [InlineData("/plain/items", "PostPlainItems")]
    [InlineData("/plain/created", "PostPlainCreated")]
    public async Task should_name_operations_that_send_the_same_request_after_their_paths(string path, string id)
    {
        var document = await _GetDocumentAsync();

        ((string?)document.Operation(path, "post")["operationId"]).Should().Be(id);
    }

    [Fact]
    public async Task should_document_a_unit_request_as_204_without_a_body()
    {
        var document = await _GetDocumentAsync();

        var responses = document.Operation("/plain/{id}", "delete")["responses"]!;

        responses.ExactStatusCodes().Should().Contain("204").And.NotContain("200");
        responses["204"]!["content"].Should().BeNull();
    }

    [Fact]
    public async Task should_document_the_route_value_and_the_body_member_of_a_write_bound_from_parameters()
    {
        var document = await _GetDocumentAsync();

        var operation = document.Operation("/plain/{id}/name", "put");

        var parameter = operation["parameters"]!.AsArray().Should().ContainSingle().Which!;
        ((string?)parameter["name"]).Should().Be("id");
        ((string?)parameter["in"]).Should().Be("path");
        ((string?)operation["requestBody"]!["content"]!["application/json"]!["schema"]!["$ref"])
            .Should()
            .Be("#/components/schemas/PlainItemName");
        operation["responses"]!.ExactStatusCodes().Should().Contain(["200", "400"]);
        document.ShouldBeValidOpenApi("/plain/{id}/name");
    }

    [Fact]
    public async Task should_document_no_body_for_a_write_bound_from_the_route_alone()
    {
        var document = await _GetDocumentAsync();

        var operation = document.Operation("/plain/{id}/close", "post");

        operation["requestBody"].Should().BeNull();
        operation["responses"]!.ExactStatusCodes().Should().Contain("204").And.NotContain("200");
    }

    [Theory]
    [InlineData("/plain/items", "application/json")]
    [InlineData("/plain/import", "multipart/form-data")]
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

public sealed record PlainItemView(string Id, string Name);

public sealed record FindPlainItem(string Id) : Headless.Mediator.IRequest<PlainItemView>;

public sealed record CreatePlainItem(string Name) : Headless.Mediator.IRequest<PlainItemView>;

public sealed record DeletePlainItem(string Id) : Headless.Mediator.IRequest;

public sealed record PlainItemName(string Name);

public sealed record RenamePlainItem(string Id, PlainItemName Body) : Headless.Mediator.IRequest<PlainItemView>;

public sealed record ClosePlainItem(string Id) : Headless.Mediator.IRequest;
