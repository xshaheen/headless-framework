// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.Json;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Checks;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

public sealed class EntityTagConcurrencyTests : TestBase
{
    [Fact]
    public async Task should_apply_entity_tag_concurrency_through_the_minimal_api_pipeline()
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var getResponse = await client.GetAsync("/orders/42", AbortToken);
        using var missingResponse = await client.PutAsync("/orders/42", content: null, AbortToken);
        using var invalidRequest = new HttpRequestMessage(HttpMethod.Put, "/orders/42");
        invalidRequest.Headers.TryAddWithoutValidation("If-Match", "W/\"version-42\"");
        using var invalidResponse = await client.SendAsync(invalidRequest, AbortToken);
        using var validRequest = new HttpRequestMessage(HttpMethod.Put, "/orders/42");
        validRequest.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var validResponse = await client.SendAsync(validRequest, AbortToken);

        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        getResponse.Headers.ETag!.Tag.Should().Be("\"version-42\"");
        (await getResponse.Content.ReadAsStringAsync(AbortToken)).Should().NotContain("entityTag");
        missingResponse.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        invalidResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        validResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await validResponse.Content.ReadAsStringAsync(AbortToken)).Should().Contain("version-42");
    }

    // The same routes exist as Minimal API endpoints at the root and as MVC actions under /mvc, because the writer,
    // the exception mapping, and the If-Match validator they reach are shared code each side must exercise.
    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_send_the_entity_tag_of_the_value_an_envelope_wraps(string prefix)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var taggedResponse = await client.GetAsync($"{prefix}/envelopes/tagged/42", AbortToken);
        using var untaggedResponse = await client.GetAsync($"{prefix}/envelopes/untagged", AbortToken);

        taggedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        taggedResponse.Headers.ETag!.Tag.Should().Be("\"version-42\"");
        untaggedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        untaggedResponse.Headers.ETag.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_answer_428_when_a_handler_requires_an_if_match_tag_the_request_did_not_send(string prefix)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var response = await client.PutAsync($"{prefix}/versioned/42", content: null, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        (await _ErrorCodeAsync(response)).Should().Be(GeneralErrorCodes.IfMatchRequired);
    }

    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_accept_if_none_match_any_as_create_only_only_where_the_endpoint_allows_it(string prefix)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var createOnlyRequest = _IfNoneMatch($"{prefix}/create-only/42", "*");
        using var createOnlyResponse = await client.SendAsync(createOnlyRequest, AbortToken);
        using var notAllowedRequest = _IfNoneMatch($"{prefix}/orders/42", "*");
        using var notAllowedResponse = await client.SendAsync(notAllowedRequest, AbortToken);
        using var concreteTagRequest = _IfNoneMatch($"{prefix}/create-only/42", "\"version-42\"");
        using var concreteTagResponse = await client.SendAsync(concreteTagRequest, AbortToken);
        using var updateRequest = _IfNoneMatch($"{prefix}/create-only/42", "*");
        updateRequest.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var bothHeadersResponse = await client.SendAsync(updateRequest, AbortToken);
        using var missingResponse = await client.PutAsync($"{prefix}/create-only/42", content: null, AbortToken);

        createOnlyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await createOnlyResponse.Content.ReadAsStringAsync(AbortToken)).Should().Be("created");
        notAllowedResponse.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        (await _ErrorCodeAsync(notAllowedResponse)).Should().Be(GeneralErrorCodes.IfMatchRequired);
        concreteTagResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _ErrorCodeAsync(concreteTagResponse)).Should().Be(GeneralErrorCodes.IfNoneMatchInvalid);
        bothHeadersResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _ErrorCodeAsync(bothHeadersResponse)).Should().Be(GeneralErrorCodes.IfNoneMatchInvalid);
        missingResponse.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
    }

    private static HttpRequestMessage _IfNoneMatch(string path, string value)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, path);
        request.Headers.TryAddWithoutValidation("If-None-Match", value);
        return request;
    }

    private async Task<string?> _ErrorCodeAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        return body.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private async Task<WebApplication> _CreateAppAsync()
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.AddHeadlessMinimalApiEntityTagConcurrency();
        builder.Services.AddHeadlessMvcEntityTagConcurrency();
        builder.Services.AddControllers().AddApplicationPart(typeof(EntityTagConcurrencyController).Assembly);

        var app = builder.Build();
        app.UseExceptionHandler();
        app.MapControllers();
        app.MapGet(
                "/orders/{id}",
                (string id) => TypedResults.Ok(new EntityTaggedOrder(id, EntityTag.CreateStrong($"version-{id}")))
            )
            .WithEntityTag();
        app.MapPut(
                "/orders/{id}",
                (string id, IIfMatchContext ifMatch) =>
                    TypedResults.Ok(new { Id = id, ETag = ifMatch.EntityTag!.OpaqueValue })
            )
            .RequireIfMatch();
        app.MapGet(
                "/envelopes/tagged/{id}",
                (string id) =>
                    TypedResults.Ok(
                        new DataEnvelope<EntityTaggedOrder>(
                            new EntityTaggedOrder(id, EntityTag.CreateStrong($"version-{id}"))
                        )
                    )
            )
            .WithEntityTag();
        app.MapGet("/envelopes/untagged", () => TypedResults.Ok(new DataEnvelope<string>("untagged"))).WithEntityTag();
        app.MapPut(
            "/versioned/{id}",
            (string id, IIfMatchContext ifMatch) => ifMatch.GetRequiredEntityTag().OpaqueValue
        );
        app.MapPut(
                "/create-only/{id}",
                (string id, IIfMatchContext ifMatch) =>
                    ifMatch.IsCreateOnly ? "created" : ifMatch.GetRequiredEntityTag().OpaqueValue
            )
            .RequireIfMatch(allowCreateOnly: true);

        await app.StartAsync(AbortToken);
        return app;
    }

    private const string _MvcPrefix = "/" + EntityTagConcurrencyController.RoutePrefix;
}

public sealed record EntityTaggedOrder(string Id, EntityTag Tag) : IHasEntityTag
{
    public EntityTag GetEntityTag() => Tag;
}

/// <summary>The MVC counterparts of the Minimal API endpoints <see cref="EntityTagConcurrencyTests"/> maps.</summary>
[ApiController]
[Route(RoutePrefix)]
public sealed class EntityTagConcurrencyController : ControllerBase
{
    public const string RoutePrefix = "etag-mvc";

    // The writes take the literal id the tests send: the action never reads it, and an unread route parameter is an
    // analyzer finding.

    [HttpPut("orders/42")]
    [RequireIfMatch]
    public string Update([FromServices] IIfMatchContext ifMatch) => ifMatch.GetRequiredEntityTag().OpaqueValue;

    [HttpGet("envelopes/tagged/{id}")]
    public DataEnvelope<EntityTaggedOrder> GetTagged(string id) =>
        new(new EntityTaggedOrder(id, EntityTag.CreateStrong($"version-{id}")));

    [HttpGet("envelopes/untagged")]
    public DataEnvelope<string> ReadUntagged() => new("untagged");

    [HttpPut("versioned/42")]
    public string UpdateVersioned([FromServices] IIfMatchContext ifMatch) => ifMatch.GetRequiredEntityTag().OpaqueValue;

    [HttpPut("create-only/42")]
    [RequireIfMatch(AllowCreateOnly = true)]
    public string CreateOrUpdate([FromServices] IIfMatchContext ifMatch) =>
        ifMatch.IsCreateOnly ? "created" : ifMatch.GetRequiredEntityTag().OpaqueValue;
}
