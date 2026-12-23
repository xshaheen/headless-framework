// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Asp.Versioning;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Idempotency;
using Headless.OpenApi;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Pins the <c>x-headless-*</c> extensions a client generator reads: the idempotency key, the problem codes, the read
/// that returns an <c>If-Match</c> tag, and the managed headers, plus header parameters typed as strings.
/// </summary>
public sealed class ClientSemanticsDocumentTests : TestBase
{
    [Fact]
    public async Task should_keep_the_shape_of_every_client_semantics_extension()
    {
        // The shapes are the contract client generators read; a change here is a breaking change for them.
        var document = await _GetDocumentAsync();

        document["x-headless-managed-headers"]
            .ShouldBeJson("""[{ "name": "Api-Version", "purpose": "api-version" }]""");

        var update = document.Operation("/notes/{id}", "put");
        update["x-headless-entity-tag-source"].ShouldBeJson("\"getNote\"");
        update["x-headless-idempotency"].Should().BeNull();
        update["x-headless-problem-codes"]
            .ShouldBeJson(
                """
                [
                  { "status": 400, "code": "g:if_match_invalid" },
                  { "status": 409, "code": "notes:locked" },
                  { "status": 412, "code": "g:precondition_failed" },
                  { "status": 428, "code": "g:if_match_required" }
                ]
                """
            );

        var create = document.Operation("/notes", "post");
        create["x-headless-idempotency"].ShouldBeJson("""{ "header": "Idempotency-Key", "required": true }""");
        create["x-headless-entity-tag-source"].Should().BeNull();
        create["x-headless-problem-codes"]
            .ShouldBeJson(
                """
                [
                  { "status": 400, "code": "g:idempotency_key_malformed" },
                  { "status": 400, "code": "g:idempotency_key_required" },
                  { "status": 409, "code": "g:idempotency_in_flight" },
                  { "status": 409, "code": "g:idempotency_response_too_large" },
                  { "status": 413, "code": "g:idempotency_body_too_large" },
                  { "status": 422, "code": "g:idempotency_key_reused" }
                ]
                """
            );

        // An endpoint with no metadata gets no codes: a code it did not declare is never guessed.
        var read = document.Operation("/notes/{id}", "get");
        read["x-headless-problem-codes"].Should().BeNull();
        read["x-headless-idempotency"].Should().BeNull();
        read["x-headless-entity-tag-source"].Should().BeNull();
    }

    [Fact]
    public async Task should_name_the_read_that_returns_the_entity_tag_of_an_if_match_write()
    {
        var document = await _GetDocumentAsync();

        document.Operation("/notes/{id}", "put")["x-headless-entity-tag-source"].ShouldBeJson("\"getNote\"");

        // A create-only write still names the read, for the update that follows. The read's parameter is {noteId}, the
        // write's {id}: one template, one resource.
        var titleUpdate = document.Operation("/notes/{id}/title", "patch");
        titleUpdate["x-headless-entity-tag-source"].ShouldBeJson("\"getNoteTitle\"");
        _Codes(titleUpdate).Should().Contain((400, GeneralErrors.Codes.IfNoneMatchInvalid));

        // An MVC write names its controller's read the same way.
        var mvcRead = document.Operation("/mvc/notes/{id}", "get");
        ((string?)document.Operation("/mvc/notes/{id}", "put")["x-headless-entity-tag-source"])
            .Should()
            .Be((string?)mvcRead["operationId"])
            .And.NotBeNullOrEmpty();
    }

    [Fact]
    public async Task should_omit_the_tag_source_when_the_path_has_no_read()
    {
        var document = await _GetDocumentAsync();

        // Each gap a client has to close by itself. A parent or sibling read is never guessed.
        string[] gaps = [.. _IfMatchOperationsWithoutTagSource(document)];

        gaps.Should().Equal("POST /notes/{id}/archive", "PUT /drafts/{id}");
    }

    [Fact]
    public async Task should_omit_the_tag_source_when_the_read_documents_no_entity_tag()
    {
        var document = await _GetDocumentAsync();

        var tagHeader = document.Operation("/drafts/{id}", "get")["responses"]!["200"]?["headers"]?["ETag"];
        tagHeader.Should().BeNull();
        document.Operation("/drafts/{id}", "put")["x-headless-entity-tag-source"].Should().BeNull();
    }

    [Fact]
    public async Task should_mark_an_optional_idempotency_key_and_keep_declaring_the_header()
    {
        var document = await _GetDocumentAsync();
        var operation = document.Operation("/notes/import", "post");

        operation["x-headless-idempotency"].ShouldBeJson("""{ "header": "Idempotency-Key", "required": false }""");
        // A generator that ignores x- extensions still sees the header.
        ((bool?)operation.Parameter("Idempotency-Key")["required"]).Should().NotBe(true);
    }

    [Fact]
    public async Task should_list_declared_codes_beside_the_framework_codes_on_mvc_and_minimal_api()
    {
        var document = await _GetDocumentAsync();

        foreach (var path in new[] { "/notes/{id}", "/mvc/notes/{id}" })
        {
            var operation = document.Operation(path, "put");
            var codes = _Codes(operation);

            codes.Should().Contain((409, NoteErrorCodes.Locked), path);
            codes.Should().Contain((412, ApiResultErrorCodes.PreconditionFailed), path);
            ((string?)operation["responses"]!["409"]!["content"]!["application/problem+json"]!["schema"]!["$ref"])
                .Should()
                .Be("#/components/schemas/ConflictProblemDetails", path);
        }

        // Each status declared by ProducesErrorCode is listed, and a status the operation did not document yet is
        // added, so the code has a response to travel in.
        var archive = document.Operation("/notes/{id}/archive", "post");
        _Codes(archive).Should().Contain([(409, NoteErrorCodes.Archived), (423, NoteErrorCodes.Archived)]);
        ((string?)archive["responses"]!["423"]!["description"]).Should().Contain(NoteErrorCodes.Archived);
    }

    [Fact]
    public async Task should_publish_framework_precondition_and_idempotency_codes()
    {
        var document = await _GetDocumentAsync();
        var framework = document["paths"]!
            .AsObject()
            .SelectMany(path => path.Value!.AsObject().Select(method => method.Value!))
            .SelectMany(_Codes)
            .Where(code => code.Code.StartsWith("g:", StringComparison.Ordinal))
            .ToList();

        framework.Should().Contain((400, GeneralErrors.Codes.IfMatchInvalid));
        framework.Should().Contain((412, ApiResultErrorCodes.PreconditionFailed));
        framework.Should().Contain((428, GeneralErrors.Codes.IfMatchRequired));
        framework.Should().Contain((422, HttpIdempotencyErrors.Codes.IdempotencyKeyReused));
    }

    [Fact]
    public async Task should_type_every_header_parameter_as_a_string()
    {
        var document = await _GetDocumentAsync();
        var operation = document.Operation("/notes/count", "get");

        operation.Parameter("X-Page-Size")["schema"].ShouldBeJson("""{ "type": "string" }""");
        operation.Parameter("X-Region")["schema"].ShouldBeJson("""{ "type": "string" }""");
        // A string header keeps its format.
        operation.Parameter("X-Trace")["schema"].ShouldBeJson("""{ "type": "string", "format": "uuid" }""");
        // A query parameter keeps its own type.
        operation.Parameter("limit")["schema"]!.Types().Should().Contain("integer");
    }

    [Fact]
    public async Task should_declare_the_version_header_once_and_drop_it_from_operations()
    {
        var document = await _GetDocumentAsync();

        document.Operation("/notes/count", "get")["parameters"]!
            .AsArray()
            .Select(parameter => (string?)parameter!["name"])
            .Should()
            .NotContain("Api-Version");
    }

    [Fact]
    public async Task should_declare_every_header_the_version_reader_reads()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder.Services.Configure<ApiVersioningOptions>(options =>
                    options.ApiVersionReader = ApiVersionReader.Combine(
                        new QueryStringApiVersionReader(),
                        new HeaderApiVersionReader("Api-Version", "X-Api-Version")
                    )
                );
                builder.Services.AddHeadlessOpenApi();
            },
            app =>
                app.MapGet(
                        "/ping",
                        (
                            [FromHeader(Name = "Api-Version")] string? version,
                            [FromHeader(Name = "X-Api-Version")] string? legacyVersion
                        ) => TypedResults.Ok(version ?? legacyVersion)
                    )
                    .AllowAnonymous(),
            "v1",
            AbortToken
        );

        document["x-headless-managed-headers"]
            .ShouldBeJson(
                """
                [
                  { "name": "Api-Version", "purpose": "api-version" },
                  { "name": "X-Api-Version", "purpose": "api-version" }
                ]
                """
            );
        (document.Operation("/ping", "get")["parameters"]?.AsArray() ?? []).Should().BeEmpty();
    }

    [Fact]
    public async Task should_mark_the_idempotency_key_of_an_mvc_action()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(MvcNotesController)))
                    );
                builder.Services.AddHeadlessOpenApi();
            },
            app => app.MapControllers().RequireIdempotencyKey(),
            "v1",
            AbortToken
        );

        var update = document.Operation("/mvc/notes/{id}", "put");
        update["x-headless-idempotency"].ShouldBeJson("""{ "header": "Idempotency-Key", "required": true }""");
        _Codes(update).Should().Contain((400, HttpIdempotencyErrors.Codes.IdempotencyKeyRequired));
        // GET is never an idempotency method.
        document.Operation("/mvc/notes/{id}", "get")["x-headless-idempotency"].Should().BeNull();
    }

    [Fact]
    public async Task should_publish_only_the_pinned_extensions_across_the_whole_document()
    {
        // Every x-headless-* member anywhere in the sample document, by operation: a new extension, or one that appears
        // on another operation, fails here even where no other test looks.
        var document = await _GetDocumentAsync();

        _ExtensionMap(document)
            .ShouldBeJson(
                """
                {
                  "(document)": ["x-headless-error-codes", "x-headless-headers", "x-headless-managed-headers"],
                  "PUT /mvc/notes/{id}": ["x-headless-entity-tag-source", "x-headless-problem-codes"],
                  "PUT /notes/{id}": ["x-headless-entity-tag-source", "x-headless-problem-codes"],
                  "PATCH /notes/{id}/title": ["x-headless-entity-tag-source", "x-headless-problem-codes"],
                  "POST /notes/{id}/archive": ["x-headless-problem-codes"],
                  "POST /notes": ["x-headless-idempotency", "x-headless-problem-codes"],
                  "POST /notes/import": ["x-headless-idempotency", "x-headless-problem-codes"],
                  "PUT /drafts/{id}": ["x-headless-problem-codes"]
                }
                """
            );
    }

    [Fact]
    public async Task should_publish_every_error_code_of_the_application_with_the_wire_contract_shape()
    {
        var document = await _GetDocumentAsync();
        var table = document["x-headless-error-codes"]!.AsArray();

        // An application's own codes, outside the Headless namespaces, join with no per-endpoint declaration.
        table
            .Single(entry => string.Equals((string?)entry!["code"], NoteErrorCodes.Archived, StringComparison.Ordinal))
            .ShouldBeJson(
                """
                {
                  "code": "notes:archived",
                  "constants": [{ "package": "Headless.OpenApi.Tests.Unit", "type": "Tests.NoteErrorCodes", "group": "NoteErrorCodes", "name": "Archived" }]
                }
                """
            );

        // The framework's codes are there too, without non-wire database driver codes.
        table
            .Select(entry => (string?)entry!["code"])
            .Should()
            .Contain([
                HttpIdempotencyErrors.Codes.IdempotencyKeyReused,
                ApiResultErrorCodes.ValidationFailed,
                ApiResultErrorCodes.Unauthorized,
                ApiResultErrorCodes.Forbidden,
                ApiResultErrorCodes.Conflict,
            ])
            .And.NotContain(["g:error", SqlErrorCodes.PostgreSql.UniqueViolation]);

        // A code no endpoint declares is still in the table, and in no operation's list.
        table.Select(entry => (string?)entry!["code"]).Should().Contain(NoteErrorCodes.Retired);
        document["paths"]!
            .AsObject()
            .SelectMany(path => path.Value!.AsObject().Select(method => method.Value!))
            .SelectMany(_Codes)
            .Should()
            .NotContain(listed => string.Equals(listed.Code, NoteErrorCodes.Retired, StringComparison.Ordinal));

        // A code declared on an endpoint joins even when its class is not named *ErrorCodes.
        table.Select(entry => (string?)entry!["code"]).Should().Contain(DraftFaults.Stale);

        document["x-headless-headers"]!
            .AsArray()
            .Single(entry => string.Equals((string?)entry!["name"], "If-Match", StringComparison.Ordinal))
            .ShouldBeJson("""{ "name": "If-Match", "package": "Headless.Extensions", "constant": "IfMatch" }""");
    }

    [Fact]
    public async Task should_exclude_third_party_error_code_classes_and_stay_stable_across_assembly_loads()
    {
        // Both documents are built here, because the shared one would be compared with itself.
        var beforeLoad = (await _Documents.BuildAsync(AbortToken))["v1"];

        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-openapi-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var assemblyPath = Path.Combine(tempDir, "SimulatedThirdParty.Postgres.dll");
        _WriteThirdPartyErrorCodesAssembly(assemblyPath, "SimulatedThirdParty.Postgres", "PostgresErrorCodes", "99P01");

        var loadContext = new AssemblyLoadContext($"test-{Guid.NewGuid():N}", isCollectible: true);

        try
        {
            var thirdPartyAssembly = loadContext.LoadFromAssemblyPath(assemblyPath);

            // Even after a third-party assembly with a public *ErrorCodes class loads into the AppDomain,
            // the document excludes it and produces the exact same error-code table as before it loaded.
            var afterLoad = (await _Documents.BuildAsync(AbortToken))["v1"];
            var afterCodes = _ErrorCodeValues(afterLoad);

            afterCodes.Should().NotContain("99P01");
            JsonNode
                .DeepEquals(beforeLoad["x-headless-error-codes"], afterLoad["x-headless-error-codes"])
                .Should()
                .BeTrue("loading additional assemblies must not change the document's error-code table");

            // An assembly explicitly registered via ErrorCodeAssemblies still joins the table.
            var explicitDoc = await OpenApiTestHost.GetDocumentAsync(
                builder =>
                {
                    builder.Services.AddHeadlessOpenApi();
                    builder.Services.ConfigureHeadlessOpenApi(options =>
                        options.ErrorCodeAssemblies.Add(thirdPartyAssembly)
                    );
                },
                app => app.MapGet("/ping", () => TypedResults.Ok()).AllowAnonymous(),
                "v1",
                AbortToken
            );

            _ErrorCodeValues(explicitDoc).Should().Contain("99P01");
        }
        finally
        {
            loadContext.Unload();

            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup if the runtime has not finalized the unloaded assembly handle yet.
            }
        }
    }

    [Fact]
    public async Task should_list_only_problem_codes_the_error_code_table_holds()
    {
        var document = await _GetDocumentAsync();
        var table = document["x-headless-error-codes"]!
            .AsArray()
            .Select(entry => (string)entry!["code"]!)
            .ToHashSet(StringComparer.Ordinal);

        var listed = document["paths"]!
            .AsObject()
            .SelectMany(path => path.Value!.AsObject().Select(method => method.Value!))
            .SelectMany(_Codes)
            .ToList();

        listed.Should().NotBeEmpty();

        foreach (var (_, code) in listed)
        {
            table.Should().Contain(code, "every code an operation lists must be in the document's table");
        }
    }

    [Fact]
    public async Task should_declare_no_managed_header_when_the_version_is_not_read_from_a_header()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder.Services.Configure<ApiVersioningOptions>(options =>
                    options.ApiVersionReader = new QueryStringApiVersionReader()
                );
                builder.Services.AddHeadlessOpenApi();
            },
            app =>
                app.MapGet("/ping", ([FromHeader(Name = "Api-Version")] string? version) => TypedResults.Ok(version))
                    .AllowAnonymous(),
            "v1",
            AbortToken
        );

        document["x-headless-managed-headers"].Should().BeNull();
        document.Operation("/ping", "get").Parameter("Api-Version");
    }

    [Fact]
    public async Task should_expose_the_declared_codes_as_endpoint_metadata_without_a_document()
    {
        // A coverage test reads each endpoint's declared set from the routing data, with no document generated.
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        await using var app = builder.Build();
        app.MapPost("/notes/{id:guid}/archive", (Guid id) => TypedResults.NoContent())
            .ProducesErrorCode(StatusCodes.Status409Conflict, NoteErrorCodes.Archived)
            .ProducesErrorCode(StatusCodes.Status423Locked, NoteErrorCodes.Archived);

        var endpoint = ((IEndpointRouteBuilder)app)
            .DataSources.SelectMany(source => source.Endpoints)
            .Single(candidate => candidate.DisplayName?.Contains("/archive", StringComparison.Ordinal) is true);

        var declared = endpoint.Metadata.GetOrderedMetadata<ProducesErrorCodeAttribute>();

        declared.Should().HaveCount(2);
        declared.Select(d => (d.StatusCode, d.Code)).Should().Equal((409, "notes:archived"), (423, "notes:archived"));
    }

    private static readonly SharedDocuments _Documents = new(cancellationToken =>
        OpenApiTestHost.GetDocumentsAsync(
            builder =>
            {
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(MvcNotesController)))
                    );
                builder.Services.Configure<ApiVersioningOptions>(options =>
                    options.ApiVersionReader = new HeaderApiVersionReader("Api-Version")
                );
                builder.Services.Configure<HttpIdempotencyOptions>(options =>
                    options.MismatchStatusCode = StatusCodes.Status422UnprocessableEntity
                );
                builder.Services.AddHeadlessOpenApi();
            },
            app =>
            {
                app.MapControllers();

                var notes = app.MapGroup("/notes").AllowAnonymous();

                notes.MapGet("/{id:guid}", (Guid id) => TypedResults.Ok(new NoteView(id, "text"))).WithName("getNote");
                notes
                    .MapPut("/{id:guid}", (Guid id, NoteBody body) => TypedResults.Ok(new NoteView(id, body.Text)))
                    .RequireIfMatch(allowCreateOnly: false)
                    .ProducesErrorCode(StatusCodes.Status409Conflict, NoteErrorCodes.Locked);
                notes
                    .MapGet("/{noteId:guid}/title", (Guid noteId) => TypedResults.Ok(new NoteView(noteId, "title")))
                    .WithName("getNoteTitle");
                notes
                    .MapPatch("/{id:guid}/title", (Guid id, NoteBody body) =>
                        TypedResults.Ok(new NoteView(id, body.Text))
                    )
                    .RequireIfMatch(allowCreateOnly: true);
                notes
                    .MapPost("/{id:guid}/archive", (Guid id) => TypedResults.NoContent())
                    .RequireIfMatch()
                    .ProducesErrorCode(StatusCodes.Status409Conflict, NoteErrorCodes.Archived)
                    .ProducesErrorCode(StatusCodes.Status423Locked, NoteErrorCodes.Archived);
                notes
                    .MapPost("", (NoteBody body) => TypedResults.Ok(new NoteView(Guid.Empty, body.Text)))
                    .RequireIdempotencyKey();
                notes
                    .MapPost("/import", (NoteBody body) => TypedResults.NoContent())
                    .WithIdempotency(options => options.KeyRequired = false);
                notes.MapGet(
                    "/count",
                    (
                        [FromHeader(Name = "X-Page-Size")] int pageSize,
                        [FromHeader(Name = "X-Region")] NoteRegion region,
                        [FromHeader(Name = "X-Trace")] Guid trace,
                        [FromHeader(Name = "Api-Version")] string? version,
                        int? limit
                    ) => TypedResults.Ok(pageSize)
                );

                var drafts = app.MapGroup("/drafts").AllowAnonymous();
                drafts
                    .MapGet("/{id:guid}", (Guid id) => Results.Ok(new NoteView(id, "draft")))
                    .WithEntityTag()
                    .WithName("getDraft");
                drafts
                    .MapPut("/{id:guid}", (Guid id) => TypedResults.NoContent())
                    .RequireIfMatch()
                    .ProducesErrorCode(StatusCodes.Status409Conflict, DraftFaults.Stale);
            },
            ["v1"],
            cancellationToken
        )
    );

    private static Task<JsonNode> _GetDocumentAsync() => _Documents.ReadAsync("v1", AbortToken);

    private static IEnumerable<string> _IfMatchOperationsWithoutTagSource(JsonNode document)
    {
        foreach (var (path, item) in document["paths"]!.AsObject())
        {
            foreach (var (method, operation) in item!.AsObject())
            {
                var takesIfMatch =
                    operation!
                        ["parameters"]
                        ?.AsArray()
                        .Any(parameter =>
                            string.Equals((string?)parameter!["name"], "If-Match", StringComparison.Ordinal)
                        )
                    is true;

                if (takesIfMatch && operation["x-headless-entity-tag-source"] is null)
                {
                    yield return $"{method.ToUpperInvariant()} {path}";
                }
            }
        }
    }

    private static JsonObject _ExtensionMap(JsonNode document)
    {
        static JsonArray names(JsonObject node) =>
            [
                .. node.Select(member => member.Key)
                    .Where(key => key.StartsWith("x-headless-", StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal)
                    .Select(key => (JsonNode)key),
            ];

        var map = new JsonObject();
        var root = names(document.AsObject());

        if (root.Count > 0)
        {
            map["(document)"] = root;
        }

        foreach (var (path, item) in document["paths"]!.AsObject())
        {
            foreach (var (method, operation) in item!.AsObject())
            {
                var found = names(operation!.AsObject());

                if (found.Count > 0)
                {
                    map[$"{method.ToUpperInvariant()} {path}"] = found;
                }
            }
        }

        return map;
    }

    private static List<(int Status, string Code)> _Codes(JsonNode operation)
    {
        return operation["x-headless-problem-codes"]
            ?.AsArray()
            .Select(entry => ((int)entry!["status"]!, (string)entry["code"]!))
            .ToList()
            ?? [];
    }

    private static List<string> _ErrorCodeValues(JsonNode document)
    {
        return [.. document["x-headless-error-codes"]!.AsArray().Select(entry => (string)entry!["code"]!)];
    }

    private static void _WriteThirdPartyErrorCodesAssembly(
        string assemblyPath,
        string assemblyName,
        string className,
        string codeValue
    )
    {
        var assemblyBuilder = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
        var moduleBuilder = assemblyBuilder.DefineDynamicModule(assemblyName);
        var typeBuilder = moduleBuilder.DefineType(
            $"{assemblyName}.{className}",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed
        );
        var fieldBuilder = typeBuilder.DefineField(
            "SimulatedFailure",
            typeof(string),
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault
        );
        fieldBuilder.SetConstant(codeValue);
        typeBuilder.CreateType();
        assemblyBuilder.Save(assemblyPath);
    }
}

/// <summary>An application's own codes, outside the Headless namespaces, declared the way a consumer declares them.</summary>
public static class NoteErrorCodes
{
    public const string Locked = "notes:locked";

    public const string Archived = "notes:archived";

    /// <summary>Declared on no endpoint, so only the document's table carries it.</summary>
    public const string Retired = "notes:retired";
}

/// <summary>A class discovery would skip (internal, not named <c>*ErrorCodes</c>) that an endpoint declares from.</summary>
internal static class DraftFaults
{
    public const string Stale = "drafts:stale";
}

public sealed record NoteBody(string Text);

public sealed record NoteView(Guid Id, string Text) : IHasEntityTag
{
    public EntityTag GetEntityTag() => EntityTag.CreateStrong(Text);
}

public enum NoteRegion
{
    North = 0,
    South = 1,
}

[ApiController]
[Route("mvc/notes")]
public sealed class MvcNotesController : ControllerBase
{
    [HttpGet("{id:guid}")]
    public ActionResult<NoteView> Get(Guid id) => new NoteView(id, "text");

    [HttpPut("{id:guid}")]
    [RequireIfMatch]
    [ProducesErrorCode(StatusCodes.Status409Conflict, NoteErrorCodes.Locked)]
    public ActionResult<NoteView> Update(Guid id, NoteBody body) => new NoteView(id, body.Text);
}
