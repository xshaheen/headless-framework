// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.Loader;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Headless.Api;
using Headless.OpenApi;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Pins what a reader of the document and of a client generated from it sees: the XML comments of the application's
/// own types and actions, and a nullable object read as the object first.
/// </summary>
public sealed class DocumentCommentTests : TestBase
{
    private static readonly SharedDocuments _Documents = new(cancellationToken =>
        OpenApiTestHost.GetDocumentsAsync(
            builder =>
            {
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                    {
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(MembersController)));
                        manager.FeatureProviders.Add(
                            new SingleControllerFeatureProvider(typeof(GenericMembersController))
                        );
                    });
                builder.Services.AddHeadlessOpenApi();
            },
            app => app.MapControllers(),
            ["v1"],
            cancellationToken
        )
    );

    private static Task<JsonNode> _GetDocumentAsync() => _Documents.ReadAsync("v1", AbortToken);

    [Fact]
    public async Task should_describe_a_type_and_its_properties_from_their_xml_comments()
    {
        var document = await _GetDocumentAsync();

        var member = document.Schema("MemberView");
        ((string?)member["description"]).Should().Be("A charity staff member as the portal shows it.");
        ((string?)member["properties"]!["charityId"]!["description"])
            .Should()
            .Be("The charity the member belongs to; null for a platform member.");
        ((string?)member["properties"]!["isOwner"]!["description"]).Should().Be("Whether this member owns CharityId.");
    }

    [Fact]
    public async Task should_describe_a_positional_record_property_from_its_param_comment()
    {
        var document = await _GetDocumentAsync();

        ((string?)document.Schema("InviteMember")["properties"]!["email"]!["description"])
            .Should()
            .Be("The address the invitation goes to.");
    }

    [Fact]
    public async Task should_describe_an_action_from_its_summary_remarks_and_parameter_comments()
    {
        var document = await _GetDocumentAsync();

        var operation = document.Operation("/members", "get");
        ((string?)operation["summary"]).Should().Be("Lists the members of a charity.");
        ((string?)operation["description"]).Should().Be("Pending invitations are left out.\n\nOrdered by name.");
        ((string?)operation.Parameter("search")["description"]).Should().Be("Matches the start of a name.");
    }

    [Fact]
    public async Task should_describe_parameters_renamed_with_from_query_and_from_header()
    {
        var document = await _GetDocumentAsync();

        var operation = document.Operation("/members/paged", "get");
        ((string?)operation.Parameter("page_size")["description"]).Should().Be("Maximum items per page.");
        ((string?)operation.Parameter("X-Trace-Id")["description"]).Should().Be("Caller trace identifier.");
    }

    [Fact]
    public async Task should_not_stamp_container_or_route_param_comments_onto_expanded_query_properties()
    {
        var document = await _GetDocumentAsync();

        var mvcOperation = document.Operation("/members/filtered", "get");
        mvcOperation.Parameter("page")["description"].Should().BeNull();
        mvcOperation.Parameter("search")["description"].Should().BeNull();

        var minimalDoc = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app => app.MapGet("/minimal/items/{id}", _HandleFilteredItem).AllowAnonymous(),
            "v1",
            AbortToken
        );

        var minimalParams = minimalDoc.Operation("/minimal/items/{id}", "get")["parameters"]!.AsArray();
        var pathParam = minimalParams.Single(p => string.Equals((string?)p!["in"], "path", StringComparison.Ordinal))!;
        var queryParam = minimalParams.Single(p =>
            string.Equals((string?)p!["in"], "query", StringComparison.Ordinal)
        )!;

        ((string?)pathParam["description"]).Should().Be("Route item identifier.");
        queryParam["description"].Should().BeNull();
    }

    /// <summary>Reads one item.</summary>
    /// <param name="id">Route item identifier.</param>
    /// <param name="filter">Query filter wrapper.</param>
    private static IResult _HandleFilteredItem(string id, [AsParameters] MinimalItemFilter filter) =>
        TypedResults.Ok(filter.Id ?? id);

    [Fact]
    public async Task should_describe_actions_inherited_from_generic_controllers_and_nested_generic_parameters()
    {
        var document = await _GetDocumentAsync();

        var create = document.Operation("/generic-members", "post");
        ((string?)create["summary"]).Should().Be("Creates a resource item.");

        var nested = document.Operation("/generic-members/nested", "post");
        ((string?)nested["summary"]).Should().Be("Reads a nested generic filter.");
    }

    [Fact]
    public async Task should_describe_an_enum_and_an_object_that_only_a_property_reaches_from_their_type_comments()
    {
        var document = await _GetDocumentAsync();

        ((string?)document.Schema("MemberRole")["description"]).Should().Be("The part a member plays in a charity.");
        ((string?)document.Schema("MemberAddress")["description"]).Should().Be("A postal address.");
    }

    [Fact]
    public async Task should_describe_a_property_that_refers_to_a_shared_schema_on_its_reference()
    {
        var document = await _GetDocumentAsync();

        // Each reference carries its own property's comment; the shared component keeps the type's.
        var properties = document.Schema("MemberView")["properties"]!;
        properties["role"]!.ShouldBeJson(
            """{"$ref":"#/components/schemas/MemberRole","description":"What the member may do in the charity."}"""
        );
        properties["invitedAs"]!.ShouldBeJson("""{"$ref":"#/components/schemas/MemberRole"}""");
        ((string?)properties["address"]!["description"]).Should().Be("Where the member works; null when not recorded.");
    }

    [Fact]
    public async Task should_list_the_null_alternative_of_a_nullable_object_last()
    {
        var document = await _GetDocumentAsync();

        var alternatives = document.Schema("MemberView")["properties"]!["address"]!["oneOf"]!.AsArray();
        ((string?)alternatives[0]!["$ref"]).Should().Be("#/components/schemas/MemberAddress");
        ((string?)alternatives[1]!["type"]).Should().Be("null");

        // The property comment moved onto the oneOf, so the reference inside it carries none.
        alternatives[0]!.ShouldBeJson("""{"$ref":"#/components/schemas/MemberAddress"}""");
    }

    [Fact]
    public void should_not_compile_the_xml_comments_into_the_package()
    {
        // Microsoft's generator emits XmlCommentCache with every comment in one method; compiling that method adds
        // well over 100 MB to a host's peak memory. eng/OpenApiXmlComments.targets removes the generator.
        typeof(HeadlessOpenApiOptions)
            .Assembly.GetTypes()
            .Should()
            .NotContain(x => x.Name.Contains("XmlCommentCache", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_describe_a_headless_type_and_render_inline_code_as_markdown()
    {
        var document = await _GetCommentTagsDocumentAsync();

        ((string?)document.Schema("ProblemDetailsError")["description"]).Should().NotBeNullOrEmpty();
        ((string?)document.Schema("ProblemDetailsError")["properties"]!["params"]!["description"])
            .Should()
            .StartWith("The values the message was built from, keyed by camelCase name.");
        ((string?)document.Schema("CommentTags")["description"]).Should().Be("Uses `code`, or `null` when unset.");
    }

    [Fact]
    public async Task should_publish_an_xml_example_as_a_value_of_the_schema_type()
    {
        var document = await _GetCommentTagsDocumentAsync();

        var properties = document.Schema("CommentTags")["properties"]!;
        properties["name"]!["examples"]!.ShouldBeJson("""["Sara"]""");
        properties["postalCode"]!["examples"]!.ShouldBeJson("""["01234"]""");
        properties["count"]!["examples"]!.ShouldBeJson("[42]");
        properties["prose"]!["examples"].Should().BeNull("text that is not JSON is no value of a number");
        properties["flag"]!["examples"].Should().BeNull("a number is no value of a boolean");
        properties["digits"]!["examples"]!.ShouldBeJson("""["42"]""");
        properties["nothing"]!["examples"].Should().BeNull("null is not the text null");
        properties["anything"]!["examples"].Should().BeNull("C# code is no value of a schema without a type");
        properties["spaced"]!["examples"]!.ShouldBeJson("""["a   b"]""");
        properties["account"]!["examples"]!.ShouldBeJson("""["user-1234"]""");
        document.Schema("CommentTagsLevel")["examples"]!.ShouldBeJson("""["High"]""");
        ((string?)document.Schema("CommentTagsLevel")["description"]).Should().Be("How much.");
        properties["optionalLevel"]!.ShouldBeJson(
            """{"oneOf":[{"$ref":"#/components/schemas/CommentTagsLevel"},{"type":"null"}],"description":"How much."}"""
        );
        properties["optionalPart"]!.ShouldBeJson(
            """{"oneOf":[{"$ref":"#/components/schemas/CommentTagsPart"},{"type":"null"}],"examples":[{"size":3}]}"""
        );
        properties["part"]!.ShouldBeJson("""{"$ref":"#/components/schemas/CommentTagsPart","examples":[{"size":2}]}""");
        document.Schema("CommentTagsPart")["examples"]!.ShouldBeJson("""[{"size":1}]""");
    }

    [Fact]
    public async Task should_read_the_comments_of_an_assembly_without_a_location()
    {
        // An assembly bundled into a single-file host has an empty Location, as one loaded from bytes does.
        var context = new AssemblyLoadContext(nameof(DocumentCommentTests), isCollectible: true);

        try
        {
            var bytes = await System.IO.File.ReadAllBytesAsync(
                typeof(ProblemDetailsError).Assembly.Location,
                AbortToken
            );
            using var stream = new MemoryStream(bytes);
            var type = context
                .LoadFromStream(stream)
                .GetType(typeof(ProblemDetailsError).FullName!, throwOnError: true)!;

            type.Assembly.Location.Should().BeEmpty();
            XmlDocumentation.Summary(type).Should().Be(XmlDocumentation.Summary(typeof(ProblemDetailsError)));
            XmlDocumentation.Summary(type).Should().NotBeNullOrEmpty();
        }
        finally
        {
            context.Unload();
        }
    }

    private static readonly SharedDocuments _CommentTagsDocuments = new(cancellationToken =>
        OpenApiTestHost.GetDocumentsAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                app.MapGet("/tags", () => "").Produces<CommentTags>();
                app.MapGet("/errors", () => "").Produces<ProblemDetailsError>();
            },
            ["v1"],
            cancellationToken
        )
    );

    private static Task<JsonNode> _GetCommentTagsDocumentAsync() => _CommentTagsDocuments.ReadAsync("v1", AbortToken);
}

/// <summary>Uses <c>code</c>, or <see langword="null"/> when unset.</summary>
public sealed class CommentTags
{
    /// <example>Sara</example>
    public required string Name { get; init; }

    /// <example>01234</example>
    public required string PostalCode { get; init; }

    /// <example>42</example>
    public int Count { get; init; }

    /// <example>E.g. forty-two</example>
    public int Prose { get; init; }

    /// <example>42</example>
    public bool Flag { get; init; }

    /// <example>42</example>
    public required string Digits { get; init; }

    /// <example>null</example>
    public string? Nothing { get; init; }

    /// <example>new Cat("Milo")</example>
    public object? Anything { get; init; }

    /// <example><c>a   b</c></example>
    public required string Spaced { get; init; }

    public required AccountId Account { get; init; }

    public CommentTagsLevel? OptionalLevel { get; init; }

    /// <example>{"size":3}</example>
    public CommentTagsPart? OptionalPart { get; init; }

    /// <example>{"size":2}</example>
    public required CommentTagsPart Part { get; init; }
}

/// <example>{"size":1}</example>
public sealed record CommentTagsPart(int Size);

/// <summary>How much.</summary>
/// <example>High</example>
[JsonConverter(typeof(JsonStringEnumConverter<CommentTagsLevel>))]
public enum CommentTagsLevel
{
    Low,
    High,
}

/// <summary>A charity staff member as the portal shows it.</summary>
public sealed class MemberView
{
    /// <summary>The charity the member belongs to; null for a platform member.</summary>
    public string? CharityId { get; init; }

    /// <summary>Whether this member owns <see cref="CharityId" />.</summary>
    public bool IsOwner { get; init; }

    /// <summary>Where the member works; null when not recorded.</summary>
    public MemberAddress? Address { get; init; }

    /// <summary>What the member may do in the charity.</summary>
    public MemberRole Role { get; init; }

    public MemberRole InvitedAs { get; init; }
}

/// <summary>A postal address.</summary>
public sealed record MemberAddress(string City);

/// <summary>The part a member plays in a charity.</summary>
public enum MemberRole
{
    Staff,
    Owner,
}

/// <summary>Invites a member.</summary>
/// <param name="Email">The address the invitation goes to.</param>
public sealed record InviteMember(string Email);

[NonController]
[ApiController]
[AllowAnonymous]
[Route("members")]
public sealed class MembersController : ControllerBase
{
    /// <summary>Lists the members of a charity.</summary>
    /// <remarks>
    /// <para>Pending invitations are left out.</para>
    /// <para>Ordered by name.</para>
    /// </remarks>
    /// <param name="search">Matches the start of a name.</param>
    [HttpGet]
    public ActionResult<MemberView[]> List([FromQuery] string? search) =>
        Ok(new[] { new MemberView { CharityId = search } });

    /// <summary>Lists members in pages.</summary>
    /// <param name="pageSize">Maximum items per page.</param>
    /// <param name="traceId">Caller trace identifier.</param>
    [HttpGet("paged")]
    public ActionResult<MemberView[]> ListPaged(
        [FromQuery(Name = "page_size")] int pageSize,
        [FromHeader(Name = "X-Trace-Id")] string? traceId
    ) => Ok(new[] { new MemberView { CharityId = $"{pageSize}:{traceId}" } });

    /// <summary>Searches members with a query model.</summary>
    /// <param name="filter">Container filter description that must not copy to properties.</param>
    [HttpGet("filtered")]
    public ActionResult<MemberView[]> ListFiltered([FromQuery] MemberFilterQuery filter) =>
        Ok(new[] { new MemberView { CharityId = filter.Search } });

    [HttpPost]
    public ActionResult<MemberView> Invite(InviteMember request) => Ok(new MemberView { CharityId = request.Email });
}

public sealed class MemberFilterQuery
{
    public int? Page { get; init; }

    public string? Search { get; init; }
}

public sealed record MinimalItemFilter([FromQuery] string? Id);

public sealed class OuterGenericBox<TOuter>
{
    public sealed class InnerGenericBox<TInner>
    {
        public TOuter? Outer { get; init; }

        public TInner? Inner { get; init; }
    }
}

public abstract class CrudMembersControllerBase<TEntity, TDto> : ControllerBase
{
    /// <summary>Creates a resource item.</summary>
    /// <param name="dto">The payload to create.</param>
    [HttpPost]
    public ActionResult<TEntity> Create([FromBody] TDto dto) => throw new NotSupportedException();

    /// <summary>Reads a nested generic filter.</summary>
    /// <param name="filter">The nested filter value.</param>
    [HttpPost("nested")]
    public ActionResult<TEntity> Filter([FromBody] OuterGenericBox<int>.InnerGenericBox<string> filter) =>
        throw new NotSupportedException();
}

[NonController]
[ApiController]
[AllowAnonymous]
[Route("generic-members")]
public sealed class GenericMembersController : CrudMembersControllerBase<MemberView, InviteMember>;
