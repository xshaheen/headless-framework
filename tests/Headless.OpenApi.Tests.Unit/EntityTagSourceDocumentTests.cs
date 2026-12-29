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
    internal const string NamedOrderReadId = "Orders_NamedRead";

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
    public async Task should_resolve_mvc_controller_and_action_references_to_the_published_get_operation_id()
    {
        var document = await _GetDocumentAsync("v1");

        // Same-path GET documents an ETag header, yet the cross-controller declaration wins over it.
        document.Operation("/mvc/order-approvals/{orderId}/decision", "get")["responses"]!["200"]!["headers"]!
            ["ETag"]
            .Should()
            .NotBeNull();
        ((string?)document.Operation("/mvc/order-approvals/{orderId}/decision", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be("MvcOrders_GetById");

        // Async-suffixed GET action referenced via nameof(...Async) and via trimmed action name.
        ((string?)document.Operation("/mvc/order-approvals/{orderId}/details", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be("MvcOrders_GetDetails");
        (
            (string?)
                document.Operation("/mvc/order-approvals/{orderId}/details-trimmed", "post")[
                    "x-headless-entity-tag-source"
                ]
        )
            .Should()
            .Be("MvcOrders_GetDetails");

        // Target GET with [OperationId(...)], [HttpGet(Name = ...)], and deduplicated operation id.
        ((string?)document.Operation("/mvc/order-approvals/{orderId}/pinned", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be(PinnedOrderReadId);
        ((string?)document.Operation("/mvc/order-approvals/{orderId}/named", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be(NamedOrderReadId);
        ((string?)document.Operation("/mvc/order-approvals/{orderId}/deduped", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be("MvcOrders_GetDuplicate2");

        // Multi-route single GET action picks the matching path template or the first in path order without throwing.
        (
            (string?)
                document.Operation("/mvc/order-approvals/{orderId}/multi-route", "post")["x-headless-entity-tag-source"]
        )
            .Should()
            .Be("MvcOrders_GetMultiRoute");
        ((string?)document.Operation("/mvc/orders/legacy/{orderId}", "put")["x-headless-entity-tag-source"])
            .Should()
            .Be("MvcOrders_GetMultiRoute2");

        // Inherited GET action referenced via the concrete derived controller type.
        (
            (string?)
                document.Operation("/mvc/order-approvals/{orderId}/inherited", "post")["x-headless-entity-tag-source"]
        )
            .Should()
            .Be("MvcDerivedOrders_GetInherited");

        // Controller-level declaration applies to writes without their own attribute, and action-level overrides it.
        ((string?)document.Operation("/mvc/order-reviews/{orderId}/inherit", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be("MvcOrders_GetById");
        ((string?)document.Operation("/mvc/order-reviews/{orderId}/override", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be(PinnedOrderReadId);

        // Minimal API convention overloads (endpoint, route group, and IEndpointConventionBuilder) referencing an MVC GET action.
        ((string?)document.Operation("/minimal/orders/{orderId}/approve", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be("MvcOrders_GetById");
        ((string?)document.Operation("/minimal/orders/{orderId}/reject", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be("MvcOrders_GetDetails");
        ((string?)document.Operation("/minimal/orders/{orderId}/group-cancel", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be("MvcOrders_GetById");
        ((string?)document.Operation("/minimal/orders/{orderId}/builder-hold", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be(PinnedOrderReadId);
    }

    [Fact]
    public async Task should_omit_the_source_when_the_referenced_mvc_get_is_excluded_or_not_a_get()
    {
        var limited = await _GetDocumentAsync("limited");
        limited["paths"]!["/mvc/orders/{orderId}"].Should().BeNull();
        // Even though the write path has its own GET with an ETag header, the excluded declaration is not substituted.
        limited.Operation("/mvc/order-approvals/{orderId}/decision", "get")["responses"]!["200"]!["headers"]!
            ["ETag"]
            .Should()
            .NotBeNull();
        var approval = limited.Operation("/mvc/order-approvals/{orderId}/decision", "post");
        approval.Parameter("If-Match");
        approval["x-headless-entity-tag-source"].Should().BeNull();

        // Referencing a POST action on another controller emits no source.
        var full = await _GetDocumentAsync("v1");
        full.Operation("/mvc/order-approvals/{orderId}/non-get", "post")["x-headless-entity-tag-source"]
            .Should()
            .BeNull();
    }

    [Fact]
    public async Task should_resolve_trimmed_action_name_when_async_suffix_suppression_is_disabled()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder
                    .Services.AddControllers(options => options.SuppressAsyncSuffixInActionNames = false)
                    .ConfigureApplicationPartManager(manager =>
                    {
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(MvcOrdersController)));
                        manager.FeatureProviders.Add(
                            new SingleControllerFeatureProvider(typeof(MvcOrderApprovalsController))
                        );
                    });
                builder.Services.AddHeadlessOpenApi("v1", options => options.ShouldInclude = _ => true);
            },
            app => app.MapControllers(),
            "v1",
            AbortToken
        );

        ((string?)document.Operation("/mvc/order-approvals/{orderId}/details", "post")["x-headless-entity-tag-source"])
            .Should()
            .Be("MvcOrders_GetDetails");
        (
            (string?)
                document.Operation("/mvc/order-approvals/{orderId}/details-trimmed", "post")[
                    "x-headless-entity-tag-source"
                ]
        )
            .Should()
            .Be("MvcOrders_GetDetails");
    }

    [Fact]
    public async Task should_fail_document_generation_when_multiple_get_actions_match_the_same_controller_action()
    {
        var act = () =>
            OpenApiTestHost.GetDocumentAsync(
                builder =>
                {
                    builder
                        .Services.AddControllers()
                        .ConfigureApplicationPartManager(manager =>
                            manager.FeatureProviders.Add(
                                new SingleControllerFeatureProvider(typeof(MvcAmbiguousOrdersController))
                            )
                        );
                    builder.Services.AddHeadlessOpenApi("v1", options => options.ShouldInclude = _ => true);
                },
                app => app.MapControllers(),
                "v1",
                AbortToken
            );

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*MvcAmbiguousOrdersController.Get*MvcAmbiguousOrders_Get*MvcAmbiguousOrders_Get2*");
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
                            new SingleControllerFeatureProvider(typeof(MvcOrderApprovalsController))
                        );
                        manager.FeatureProviders.Add(
                            new SingleControllerFeatureProvider(typeof(MvcOrderReviewsController))
                        );
                        manager.FeatureProviders.Add(
                            new SingleControllerFeatureProvider(typeof(MvcDerivedOrdersController))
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
                // Claims the derived operation id MvcOrders_GetDuplicate first so MvcOrdersController.GetDuplicate
                // is deduplicated to MvcOrders_GetDuplicate2.
                app.MapGet("/collision/orders", () => Results.Ok()).WithOperationId("MvcOrders_GetDuplicate");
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

                var minimalOrders = app.MapGroup("/minimal/orders/{orderId:guid}")
                    .WithEntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetById));
                minimalOrders
                    .MapPost("/approve", (Guid orderId) => TypedResults.NoContent())
                    .RequireIfMatch()
                    .WithEntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetById));
                Type ordersControllerType = typeof(MvcOrdersController);
                minimalOrders
                    .MapPost("/reject", (Guid orderId) => TypedResults.NoContent())
                    .RequireIfMatch()
                    .WithEntityTagSource(ordersControllerType, nameof(MvcOrdersController.GetDetailsAsync));
                minimalOrders.MapPost("/group-cancel", (Guid orderId) => TypedResults.NoContent()).RequireIfMatch();
                IEndpointConventionBuilder holdBuilder = minimalOrders
                    .MapPost("/builder-hold", (Guid orderId) => TypedResults.NoContent())
                    .RequireIfMatch();
                holdBuilder.WithEntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetPinned));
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
    [HttpGet("{orderId:guid}")]
    [ApiExplorerSettings(GroupName = "orders")]
    public ActionResult<NoteView> GetById(Guid orderId) => Ok(new NoteView(orderId, "order"));

    [HttpGet("{orderId:guid}/details")]
    public Task<ActionResult<NoteView>> GetDetailsAsync(Guid orderId) =>
        Task.FromResult<ActionResult<NoteView>>(Ok(new NoteView(orderId, "details")));

    [HttpGet("{orderId:guid}/pinned")]
    [OperationId(EntityTagSourceDocumentTests.PinnedOrderReadId)]
    public ActionResult<NoteView> GetPinned(Guid orderId) => Ok(new NoteView(orderId, "pinned"));

    [HttpGet("{orderId:guid}/named", Name = EntityTagSourceDocumentTests.NamedOrderReadId)]
    public ActionResult<NoteView> GetNamed(Guid orderId) => Ok(new NoteView(orderId, "named"));

    [HttpGet("{orderId:guid}/duplicate")]
    public ActionResult<NoteView> GetDuplicate(Guid orderId) => Ok(new NoteView(orderId, "duplicate"));

    [HttpGet("{orderId:guid}/multi")]
    [HttpGet("legacy/{orderId:guid}")]
    public ActionResult<NoteView> GetMultiRoute(Guid orderId) => Ok(new NoteView(orderId, "multi"));

    [HttpPut("legacy/{orderId:guid}")]
    [RequireIfMatch]
    [EntityTagSource<MvcOrdersController>(nameof(GetMultiRoute))]
    public IActionResult UpdateLegacy() => NoContent();

    [HttpPost]
    public IActionResult Create() => NoContent();
}

public abstract class MvcBaseOrdersController : ControllerBase
{
    [HttpGet("{orderId:guid}/inherited")]
    public ActionResult<NoteView> GetInherited(Guid orderId) => Ok(new NoteView(orderId, "inherited"));
}

[NonController]
[ApiController]
[Route("mvc/derived-orders")]
public sealed class MvcDerivedOrdersController : MvcBaseOrdersController;

[NonController]
[ApiController]
[Route("mvc/order-approvals")]
public sealed class MvcOrderApprovalsController : ControllerBase
{
    [HttpGet("{orderId:guid}/decision")]
    public ActionResult<NoteView> GetDecision(Guid orderId) => Ok(new NoteView(orderId, "decision"));

    [HttpPost("{orderId:guid}/decision")]
    [RequireIfMatch]
    [EntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetById))]
    public IActionResult RecordDecision() => NoContent();

    [HttpPost("{orderId:guid}/details")]
    [RequireIfMatch]
    [EntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetDetailsAsync))]
    public IActionResult RecordDetails() => NoContent();

    [HttpPost("{orderId:guid}/details-trimmed")]
    [RequireIfMatch]
    [EntityTagSource(typeof(MvcOrdersController), "GetDetails")]
    public IActionResult RecordDetailsTrimmed() => NoContent();

    [HttpPost("{orderId:guid}/pinned")]
    [RequireIfMatch]
    [EntityTagSource(typeof(MvcOrdersController), nameof(MvcOrdersController.GetPinned))]
    public IActionResult RecordPinned() => NoContent();

    [HttpPost("{orderId:guid}/named")]
    [RequireIfMatch]
    [EntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetNamed))]
    public IActionResult RecordNamed() => NoContent();

    [HttpPost("{orderId:guid}/deduped")]
    [RequireIfMatch]
    [EntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetDuplicate))]
    public IActionResult RecordDeduped() => NoContent();

    [HttpPost("{orderId:guid}/multi-route")]
    [RequireIfMatch]
    [EntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetMultiRoute))]
    public IActionResult RecordMultiRoute() => NoContent();

    [HttpPost("{orderId:guid}/inherited")]
    [RequireIfMatch]
    [EntityTagSource<MvcDerivedOrdersController>(nameof(MvcDerivedOrdersController.GetInherited))]
    public IActionResult RecordInherited() => NoContent();

    [HttpPost("{orderId:guid}/non-get")]
    [RequireIfMatch]
    [EntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.Create))]
    public IActionResult RecordFromNonGet() => NoContent();
}

[NonController]
[ApiController]
[Route("mvc/order-reviews")]
[EntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetById))]
public sealed class MvcOrderReviewsController : ControllerBase
{
    [HttpPost("{orderId:guid}/inherit")]
    [RequireIfMatch]
    public IActionResult Inherit() => NoContent();

    [HttpPost("{orderId:guid}/override")]
    [RequireIfMatch]
    [EntityTagSource<MvcOrdersController>(nameof(MvcOrdersController.GetPinned))]
    public IActionResult Override() => NoContent();
}

[NonController]
[ApiController]
[Route("mvc/ambiguous-orders")]
public sealed class MvcAmbiguousOrdersController : ControllerBase
{
    [HttpGet("{id:guid}")]
    public IActionResult Get(Guid id) => Ok(id);

    [HttpGet("by-code/{code}")]
    public IActionResult Get(string code) => Ok(code);

    [HttpPost("{id:guid}/approve")]
    [RequireIfMatch]
    [EntityTagSource<MvcAmbiguousOrdersController>(nameof(Get))]
    public IActionResult Approve() => NoContent();
}
