// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Headless.Api;
using Headless.OpenApi;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Tests;

public sealed class FileResponseDocumentTests : TestBase
{
    internal const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    [Theory]
    [InlineData("/reports/{format}")]
    [InlineData("/mvc/reports/{format}")]
    public async Task should_describe_each_file_format_and_scope_the_attachment_header_to_success(string path)
    {
        var document = await _GetDocumentAsync();
        var responses = document.Operation(path, "get")["responses"]!;
        var success = responses["200"]!;
        var content = success["content"]!;
        content
            .AsObject()
            .Select(entry => entry.Key)
            .Should()
            .BeEquivalentTo(["application/pdf", Docx, "text/markdown"]);
        content["application/pdf"]!["schema"].ShouldBeJson("""{"type":"string","format":"binary"}""");
        content[Docx]!["schema"].ShouldBeJson("""{"type":"string","format":"binary"}""");
        content["text/markdown"]!["schema"].ShouldBeJson("""{"type":"string"}""");
        success["headers"]!
            ["Content-Disposition"]
            .ShouldBeJson("""{"description":"Attachment filename.","required":true,"schema":{"type":"string"}}""");
        (responses["400"]!["headers"]?["Content-Disposition"]).Should().BeNull();
        ((string?)responses["400"]!["content"]!["application/problem+json"]!["schema"]!["$ref"])
            .Should()
            .Be("#/components/schemas/BadRequestProblemDetails");
        document["components"]!["schemas"]![nameof(FileContentHttpResult)].Should().BeNull();
        document["components"]!["schemas"]![nameof(FileContentResult)].Should().BeNull();
        document.ShouldBeValidOpenApi(path);
    }

    [Fact]
    public async Task should_leave_undeclared_formats_empty_and_respect_explicit_response_types()
    {
        var document = await _GetDocumentAsync();
        var bare = document.Operation("/bare/{format}", "get")["responses"]!["200"]!;
        bare["content"].Should().BeNull();
        (bare["headers"]?["Content-Disposition"]).Should().BeNull();
        document.Operation("/empty", "get")["responses"]!["204"]!["content"].Should().BeNull();
        var stream = document.Operation("/stream", "get")["responses"]!["200"]!;
        stream["content"]!["application/pdf"]!["schema"].ShouldBeJson("""{"type":"string","format":"binary"}""");
        (stream["headers"]?["Content-Disposition"]).Should().BeNull();
        document.Operation("/text", "get")["responses"]!["200"]!["content"]!["text/markdown"]!
            ["schema"]
            .ShouldBeJson("""{"type":"string"}""");
    }

    [Fact]
    public async Task should_preserve_a_custom_schema_for_a_declared_file_format()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder.Services.AddOpenApi(options =>
                {
                    options.AddOperationTransformer(
                        (operation, _, _) =>
                        {
                            var media = (OpenApiMediaType)operation.Responses!["200"].Content!["application/xml"];
                            media.Schema = new OpenApiSchema
                            {
                                Type = JsonSchemaType.String,
                                Description = "Invoice XML",
                            };
                            return Task.CompletedTask;
                        }
                    );
                    options.AddHeadlessTransformers();
                });
            },
            app =>
                app.MapGet("/invoice", () => TypedResults.File("<invoice/>"u8.ToArray(), "application/xml"))
                    .Produces<FileContentHttpResult>(200, "application/xml"),
            "v1",
            AbortToken
        );

        document.Operation("/invoice", "get")["responses"]!["200"]!["content"]!["application/xml"]!
            ["schema"]
            .ShouldBeJson("""{"type":"string","description":"Invoice XML"}""");
    }

    private static readonly SharedDocuments _Documents = new(cancellationToken =>
        OpenApiTestHost.GetDocumentsAsync(_Configure, _Map, ["v1"], cancellationToken)
    );

    private static Task<JsonNode> _GetDocumentAsync() => _Documents.ReadAsync("v1", AbortToken);

    private static void _Configure(WebApplicationBuilder builder)
    {
        builder
            .Services.AddControllers()
            .ConfigureApplicationPartManager(manager =>
                manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(DownloadsController)))
            );
        builder.Services.AddHeadlessOpenApi();
    }

    private static void _Map(WebApplication app)
    {
        var attachment = new HttpContractMetadata
        {
            ResponseHeaders = [new("Content-Disposition", 200, "Attachment filename.") { Required = true }],
        };
        app.MapControllers()
            .Add(endpoint =>
            {
                if (endpoint.Metadata.OfType<ProducesResponseTypeAttribute<FileContentResult>>().Any())
                {
                    endpoint.Metadata.Add(attachment);
                }
            });
        app.MapGet("/reports/{format}", _Download)
            .Produces<FileContentHttpResult>(200, "application/pdf", Docx, "text/markdown")
            .ProducesProblem(400)
            .WithMetadata(attachment);
        app.MapGet("/bare/{format}", _Download);
        app.MapGet("/empty", () => TypedResults.NoContent());
        app.MapGet("/stream", () => TypedResults.File(Stream.Null, "application/pdf"))
            .Produces<FileStreamHttpResult>(200, "application/pdf");
        app.MapGet("/text", () => TypedResults.File("doc"u8.ToArray(), "text/markdown"))
            .Produces<string>(200, "text/markdown");
    }

    private static Results<FileContentHttpResult, ProblemHttpResult> _Download(string format) =>
        MediaType(format) is { } mediaType
            ? TypedResults.File("report"u8.ToArray(), mediaType, $"report.{format}")
            : TypedResults.Problem(statusCode: 400);

    internal static string? MediaType(string format) =>
        format switch
        {
            "pdf" => "application/pdf",
            "docx" => Docx,
            "md" => "text/markdown",
            _ => null,
        };

    [Theory]
    [InlineData("/reports")]
    [InlineData("/mvc/reports")]
    public async Task should_serve_the_declared_media_type_and_filename_only_on_success(string prefix)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _Configure(builder);
        await using var app = builder.Build();
        _Map(app);
        await app.StartAsync(AbortToken);
        using var client = app.GetTestClient();
        foreach (var format in new[] { "pdf", "docx", "md" })
        {
            using var response = await client.GetAsync($"{prefix}/{format}", AbortToken);
            response.EnsureSuccessStatusCode();
            response.Content.Headers.ContentType!.MediaType.Should().Be(MediaType(format));
            response.Content.Headers.ContentDisposition!.FileNameStar.Should().Be($"report.{format}");
            (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("report");
        }

        using var error = await client.GetAsync($"{prefix}/unknown", AbortToken);
        error.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        error.Content.Headers.ContentDisposition.Should().BeNull();
        await app.StopAsync(AbortToken);
    }
}

[NonController]
[ApiController]
[Route("mvc/reports")]
public sealed class DownloadsController : ControllerBase
{
    [HttpGet("{format}")]
    [ProducesResponseType<FileContentResult>(200, "application/pdf", FileResponseDocumentTests.Docx, "text/markdown")]
    [ProducesResponseType<ProblemDetails>(400, "application/problem+json")]
    public IActionResult Get(string format) =>
        FileResponseDocumentTests.MediaType(format) is { } mediaType
            ? File("report"u8.ToArray(), mediaType, $"report.{format}")
            : Problem(statusCode: 400);
}
