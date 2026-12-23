// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Headless.Api;
using Headless.OpenApi;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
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
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                var plain = app.MapGroup("/plain").AllowAnonymous();
                plain.MapGetRequest<FindPlainItem, PlainItemView>("/{id}");
                plain.MapPostRequest<CreatePlainItem, PlainItemView>("/items");
                plain.MapPostCommand<CreatePlainItemCommand, PlainItemView>("/created", item => $"/plain/{item.Id}");
                plain.MapDeleteCommand<DeletePlainItem>("/{id}");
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

    [Fact]
    public async Task should_document_a_unit_command_as_204_without_a_body()
    {
        var document = await _GetDocumentAsync();

        var responses = document.Operation("/plain/{id}", "delete")["responses"]!;

        responses.ExactStatusCodes().Should().Contain("204").And.NotContain("200");
        responses["204"]!["content"].Should().BeNull();
    }
}

public sealed record PlainItemView(string Id, string Name);

public sealed record FindPlainItem(string Id) : Mediator.IRequest<PlainItemView>;

public sealed record CreatePlainItem(string Name) : Mediator.IRequest<PlainItemView>;

public sealed record CreatePlainItemCommand(string Name) : Mediator.ICommand<PlainItemView>;

public sealed record DeletePlainItem(string Id) : Mediator.ICommand;
