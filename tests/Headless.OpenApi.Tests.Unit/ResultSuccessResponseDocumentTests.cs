// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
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
/// Pins the success response the 201 and 202 <see cref="Result{T}"/> conversions publish: the declared status replaces
/// the default 200, a valued result documents its schema, and a unit result documents no body.
/// </summary>
public sealed class ResultSuccessResponseDocumentTests : TestBase
{
    private static readonly SharedDocuments _Documents = new(cancellationToken =>
        OpenApiTestHost.GetDocumentsAsync(
            builder =>
            {
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(JobsController)))
                    );
                builder.Services.AddHeadlessOpenApi();
            },
            app =>
            {
                app.MapControllers();

                var jobs = app.MapGroup("/minimal/jobs").AllowAnonymous();
                jobs.MapPost("/created", () => ((Result<JobView>)new JobView("j1")).ToCreatedHttpResult(j => j.Id));
                jobs.MapPost("/valued", () => ((Result<JobView>)new JobView("j1")).ToAcceptedHttpResult());
                jobs.MapPost("/valued-location", () =>
                    ((Result<JobView>)new JobView("j1")).ToAcceptedHttpResult(j => $"/jobs/{j.Id}")
                );
                jobs.MapPost("/unit", () => Result.Success.ToAcceptedHttpResult());
                jobs.MapPost("/finished", () => Result.Success.ToHttpResult());
                jobs.MapPostRequest<StopJob>("/mapped");
                jobs.MapPost(
                    "/dispatched",
                    (
                        StartJob request,
                        [FromServices] Headless.Mediator.ISender sender,
                        CancellationToken cancellationToken
                    ) => sender.DispatchAcceptedAsync(request, cancellationToken)
                );
                jobs.MapPost(
                    "/dispatched-unit",
                    (
                        StopJob request,
                        [FromServices] Headless.Mediator.ISender sender,
                        CancellationToken cancellationToken
                    ) => sender.DispatchAcceptedAsync(request, "/jobs", cancellationToken)
                );
            },
            ["v1"],
            cancellationToken
        )
    );

    private static Task<JsonNode> _GetDocumentAsync() => _Documents.ReadAsync("v1", AbortToken);

    [Theory]
    [InlineData("/minimal/jobs/created", "201")]
    [InlineData("/minimal/jobs/valued", "202")]
    [InlineData("/minimal/jobs/valued-location", "202")]
    [InlineData("/minimal/jobs/dispatched", "202")]
    [InlineData("/mvc/jobs", "201")]
    [InlineData("/mvc/jobs/start", "202")]
    [InlineData("/mvc/jobs/start-tracked", "202")]
    public async Task should_document_the_valued_success_status_with_its_schema(string path, string status)
    {
        var document = await _GetDocumentAsync();

        var responses = document.Operation(path, "post")["responses"]!;

        responses.ExactStatusCodes().Should().Contain(status).And.NotContain(["200", "204"]);
        ((string?)responses[status]!["content"]!["application/json"]!["schema"]!["$ref"])
            .Should()
            .Be("#/components/schemas/JobView");
        _ProblemSchemaRef(responses["404"]!).Should().Be("#/components/schemas/EntityNotFoundProblemDetails");
        document.ShouldBeValidOpenApi(path);
    }

    [Theory]
    [InlineData("/minimal/jobs/unit")]
    [InlineData("/minimal/jobs/dispatched-unit")]
    [InlineData("/mvc/jobs/stop")]
    [InlineData("/mvc/jobs/stop-tracked")]
    public async Task should_document_the_unit_accepted_status_without_a_body(string path)
    {
        var document = await _GetDocumentAsync();

        var responses = document.Operation(path, "post")["responses"]!;

        responses.ExactStatusCodes().Should().Contain("202").And.NotContain(["200", "204"]);
        responses["202"]!["content"].Should().BeNull();
        _ProblemSchemaRef(responses["404"]!).Should().Be("#/components/schemas/EntityNotFoundProblemDetails");
    }

    [Theory]
    [InlineData("/minimal/jobs/finished")]
    [InlineData("/minimal/jobs/mapped")]
    [InlineData("/mvc/jobs/finish")]
    public async Task should_document_a_result_without_a_value_as_a_bodyless_204(string path)
    {
        var document = await _GetDocumentAsync();

        var responses = document.Operation(path, "post")["responses"]!;

        responses.ExactStatusCodes().Should().Contain("204").And.NotContain(["200", "202"]);
        responses["204"]!["content"].Should().BeNull();
        _ProblemSchemaRef(responses["404"]!).Should().Be("#/components/schemas/EntityNotFoundProblemDetails");
    }

    [Fact]
    public async Task should_not_leak_the_result_wrappers_as_schemas()
    {
        var document = await _GetDocumentAsync();

        document["components"]!["schemas"]!
            .AsObject()
            .Select(x => x.Key)
            .Should()
            .NotContain(key => key == "Result" || key.StartsWith("ResultOf", StringComparison.Ordinal))
            .And.NotContain(key => key.StartsWith("ApiHttp", StringComparison.Ordinal))
            .And.NotContain(key => key.StartsWith("ApiAction", StringComparison.Ordinal))
            .And.NotContain(key => key.StartsWith("ApiCreated", StringComparison.Ordinal))
            .And.NotContain(key => key.StartsWith("ApiAccepted", StringComparison.Ordinal));
    }

    private static string? _ProblemSchemaRef(JsonNode response) =>
        (string?)response["content"]?["application/problem+json"]?["schema"]?["$ref"];
}

public sealed record JobView(string Id);

public sealed record StartJob(string Name) : Headless.Mediator.IRequest<Result<JobView>>;

public sealed record StopJob(string Id) : Headless.Mediator.IRequest<Result>;

[NonController]
[ApiController]
[AllowAnonymous]
[Route("mvc/jobs")]
public sealed class JobsController(IProblemDetailsCreator problems) : ControllerBase
{
    [HttpPost]
    public ApiCreatedActionResult<JobView> Create() =>
        ((Result<JobView>)new JobView("j1")).ToCreatedActionResult(this, problems, j => $"/mvc/jobs/{j.Id}");

    [HttpPost("start")]
    public ApiAcceptedActionResult<JobView> Start() =>
        ((Result<JobView>)new JobView("j1")).ToAcceptedActionResult(this, problems);

    [HttpPost("start-tracked")]
    public Task<ApiAcceptedActionResult<JobView>> StartTrackedAsync() =>
        Task.FromResult(
            ((Result<JobView>)new JobView("j1")).ToAcceptedActionResult(this, problems, j => $"/mvc/jobs/{j.Id}")
        );

    [HttpPost("finish")]
    public ApiActionResult Finish() => Result.Success.ToActionResult(this, problems);

    [HttpPost("stop")]
    public ApiAcceptedActionResult Stop() => Result.Success.ToAcceptedActionResult(this, problems);

    [HttpPost("stop-tracked")]
    public ApiAcceptedActionResult StopTracked() => Result.Success.ToAcceptedActionResult(this, problems, "/mvc/jobs");
}
