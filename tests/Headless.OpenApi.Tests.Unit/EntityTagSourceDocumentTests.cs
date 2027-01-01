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

public sealed class EntityTagSourceDocumentTests : TestBase
{
    internal const string DecisionReadId = "Notes_GetDecision";
    internal const string PinnedOrderReadId = "Orders_PinnedRead";

    [Fact]
    public async Task should_publish_the_declared_get_instead_of_the_same_path_read_on_minimal_api_and_mvc_writes()
    {
        var document = await _GetDocumentAsync("v1");
        var read = document.Operation("/note-decisions/{id}", "get");

        ((string?)read["operationId"]).Should().Be(DecisionReadId);
        var tagHeader = read["responses"]!["200"]?["headers"]?["ETag"];
        tagHeader.Should().BeNull();
        document.Operation("/notes/{id}", "get")["responses"]!["200"]!["headers"]!["ETag"].Should().NotBeNull();

        ((string?)document.Operation("/notes/{id}", "put")["x-headless-entity-tag-source"]).Should().Be(DecisionReadId);
        ((string?)document.Operation("/mvc/note-approvals", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be(DecisionReadId);
        document.Operation("/notes/{id}", "post")["x-headless-entity-tag-source"].Should().BeNull();
    }

    [Fact]
    public async Task should_omit_the_source_when_the_document_excludes_the_declared_get()
    {
        var document = await _GetDocumentAsync("limited");

        document["paths"]!["/note-decisions/{id}"].Should().BeNull();
        var command = document.Operation("/notes/{id}", "put");
        command.Parameter("If-Match");
        command["x-headless-entity-tag-source"].Should().BeNull();
    }

    [Fact]
    public async Task should_omit_the_source_when_the_id_names_a_non_get_operation()
    {
        var document = await _GetDocumentAsync("v1");

        document.Operation("/notes/{id}", "delete")["x-headless-entity-tag-source"].Should().BeNull();
    }

    [Fact]
    public async Task should_let_an_action_declaration_override_its_controllers()
    {
        var document = await _GetDocumentAsync("v1");

        ((string?)document.Operation("/mvc/order-reviews/{orderId}/inherit", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be(DecisionReadId);
        ((string?)document.Operation("/mvc/order-reviews/{orderId}/override", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be(PinnedOrderReadId);
    }

    [Fact]
    public async Task should_prefer_exact_path_get_and_skip_ambiguous_same_template_gets()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                app.MapGet("/same-template/{id:guid}", (Guid id) => TypedResults.Ok(new NoteView(id, "by-id")))
                    .WithOperationId("SameTemplate_GetById")
                    .WithEntityTag();
                app.MapPut("/same-template/{id:guid}", (Guid id) => TypedResults.NoContent()).RequireIfMatch();
                app.MapGet("/same-template/{slug}", (string slug) => TypedResults.Ok(new NoteView(Guid.Empty, slug)))
                    .WithOperationId("SameTemplate_GetBySlug")
                    .WithEntityTag();
                app.MapPatch("/same-template/{key}", (string key) => TypedResults.NoContent()).RequireIfMatch();
            },
            "v1",
            AbortToken
        );

        ((string?)document.Operation("/same-template/{id}", "put")["x-headless-entity-tag-source"])
            .Should()
            .Be("SameTemplate_GetById");
        document.Operation("/same-template/{key}", "patch")["x-headless-entity-tag-source"].Should().BeNull();
    }

    private static readonly SharedDocuments _Documents = new(_BuildDocumentsAsync);

    private static Task<JsonNode> _GetDocumentAsync(string name) => _Documents.ReadAsync(name, AbortToken);

    private static Task<Dictionary<string, JsonNode>> _BuildDocumentsAsync(CancellationToken cancellationToken)
    {
        const string samePathReadId = "Notes_Get";
        const string unguardedWriteId = "Notes_Create";

        return OpenApiTestHost.GetDocumentsAsync(
            builder =>
            {
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                    {
                        manager.FeatureProviders.Add(
                            new SingleControllerFeatureProvider(typeof(MvcNoteApprovalsController))
                        );
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(MvcOrdersController)));
                        manager.FeatureProviders.Add(
                            new SingleControllerFeatureProvider(typeof(MvcOrderReviewsController))
                        );
                    });
                builder.Services.AddHeadlessOpenApi("v1", options => options.ShouldInclude = _ => true);
                builder.Services.AddHeadlessOpenApi("limited", options =>
                    options.ShouldInclude = description => description.GroupName is null
                );
            },
            app =>
            {
                app.MapControllers();
                app.MapGet("/note-decisions/{id:guid}", (Guid id) => Results.Ok(new NoteView(id, "decision")))
                    .WithOperationId(DecisionReadId)
                    .WithGroupName("decisions")
                    .WithEntityTag();

                var notes = app.MapGroup("/notes").WithEntityTagSource(samePathReadId);
                notes
                    .MapGet("/{id:guid}", (Guid id) => TypedResults.Ok(new NoteView(id, "note")))
                    .WithOperationId(samePathReadId);
                notes
                    .MapPut("/{id:guid}", (Guid id) => TypedResults.NoContent())
                    .RequireIfMatch()
                    .WithEntityTagSource(DecisionReadId);
                notes.MapPost("/{id:guid}", (Guid id) => TypedResults.NoContent()).WithOperationId(unguardedWriteId);
                notes
                    .MapDelete("/{id:guid}", (Guid id) => TypedResults.NoContent())
                    .RequireIfMatch()
                    .WithEntityTagSource(unguardedWriteId);
            },
            ["v1", "limited"],
            cancellationToken
        );
    }
}

[NonController]
[ApiController]
[Route("mvc/note-approvals")]
public sealed class MvcNoteApprovalsController : ControllerBase
{
    [HttpPost]
    [RequireIfMatch]
    [EntityTagSource(EntityTagSourceDocumentTests.DecisionReadId)]
    public IActionResult Approve() => NoContent();
}

[NonController]
[ApiController]
[Route("mvc/orders")]
public sealed class MvcOrdersController : ControllerBase
{
    [HttpGet("{orderId:guid}/pinned")]
    [OperationId(EntityTagSourceDocumentTests.PinnedOrderReadId)]
    public ActionResult<NoteView> GetPinned(Guid orderId) => Ok(new NoteView(orderId, "pinned"));
}

[NonController]
[ApiController]
[Route("mvc/order-reviews")]
[EntityTagSource(EntityTagSourceDocumentTests.DecisionReadId)]
public sealed class MvcOrderReviewsController : ControllerBase
{
    [HttpPost("{orderId:guid}/inherit")]
    [RequireIfMatch]
    public IActionResult Inherit() => NoContent();

    [HttpPost("{orderId:guid}/override")]
    [RequireIfMatch]
    [EntityTagSource(EntityTagSourceDocumentTests.PinnedOrderReadId)]
    public IActionResult Override() => NoContent();
}
