// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Api;
using Headless.Context;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Dispatch;

/// <summary>
/// Proves that the If-Match header is the only source of the member RequireIfMatch names, and that a request without a
/// usable version never reaches the mediator.
/// </summary>
public sealed class IfMatchRequestBindingTests : TestBase
{
    private static readonly string _Seven = EntityTag.FromUInt32(7).HeaderValue;

    private readonly ISender _sender = Substitute.For<ISender>();

    public IfMatchRequestBindingTests()
    {
        // A substitute answers default(Result), which is neither a success nor a failure.
        _sender.Send(Arg.Any<IRequest<Result>>(), Arg.Any<CancellationToken>()).Returns(Result.Success);
    }

    [Theory]
    [InlineData("PUT", "/items/a1", """{"name":"Pen"}""")]
    [InlineData("PUT", "/items/a1?version=9", """{"name":"Pen","version":9,"Version":10}""")]
    public async Task should_take_the_version_of_a_write_from_the_header_only(string method, string path, string json)
    {
        await using var app = await _StartAsync();

        using var response = await _SendAsync(app, method, path, json, _Seven);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender.Received(1).Send(new RenameTagged("a1", "Pen", 7), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("/items/a1")]
    [InlineData("/items/a1?version=9&VERSION=10")]
    public async Task should_take_the_version_of_a_delete_from_the_header_only(string path)
    {
        await using var app = await _StartAsync();

        using var response = await _SendAsync(app, "DELETE", path, json: null, _Seven);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender.Received(1).Send(new DeleteTagged("a1", 7), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_read_no_body_when_the_route_and_the_header_hold_every_member()
    {
        await using var app = await _StartAsync();

        using var response = await _SendAsync(app, "POST", "/items/a1/close", json: null, _Seven);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender.Received(1).Send(new CloseTagged("a1", 7), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_give_a_text_member_the_text_of_the_tag()
    {
        await using var app = await _StartAsync();

        using var response = await _SendAsync(app, "PUT", "/settings", """{"zone":"Cairo"}""", "\"a\\1\"");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender.Received(1).Send(new SaveSettings("Cairo", "a\\1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fill_the_version_beside_a_marked_body()
    {
        await using var app = await _StartAsync();

        using var response = await _SendAsync(app, "PUT", "/items/a1/marked", """{"name":"Pen"}""", _Seven);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender
            .Received(1)
            .Send(new RenameMarked("a1", new TaggedName("Pen"), 7), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("PUT", "/items/a1", "{\"name\":")]
    [InlineData("POST", "/items/a1/close", null)]
    [InlineData("DELETE", "/items/a1?version=9", null)]
    public async Task should_refuse_a_request_without_a_usable_tag_before_it_binds(
        string method,
        string path,
        string? json
    )
    {
        await using var app = await _StartAsync();

        using var missing = await _SendAsync(app, method, path, json, ifMatch: null);
        using var undecodable = await _SendAsync(app, method, path, json, "\"not-a-version\"");

        missing.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        (await missing.Content.ReadAsStringAsync(AbortToken)).Should().Contain("g:if_match_required");
        undecodable.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await undecodable.Content.ReadAsStringAsync(AbortToken)).Should().Contain("g:if_match_invalid");
        _sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_restore_the_query_the_client_sent_for_what_runs_after_the_endpoint()
    {
        string? after = null;
        await using var app = await _StartAsync(x =>
            x.Use(
                async (context, next) =>
                {
                    await next(context);
                    after = context.Request.QueryString.Value + "|" + context.Request.Query["version"];
                }
            )
        );

        using var response = await _SendAsync(app, "DELETE", "/items/a1?version=9", json: null, _Seven);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        after.Should().Be("?version=9|9");
    }

    [Fact]
    public async Task should_refuse_a_member_that_cannot_take_the_version_where_it_is_named()
    {
        await using var app = await _StartAsync();

        var computed = () => app.MapPut<RenameTagged>("/a").RequireIfMatch((RenameTagged x) => x.Version + 1);
        var wrongType = () => app.MapPut<DatedItem>("/b").RequireIfMatch((DatedItem x) => x.At);
        var wrongRequest = () => app.MapPut<RenameTagged>("/c").RequireIfMatch((CloseTagged x) => x.Version);
        var handler = () => app.MapPut("/d", () => "x").RequireIfMatch((CloseTagged x) => x.Version);

        computed.Should().Throw<ArgumentException>().WithMessage("*does not name a member*");
        wrongType.Should().Throw<ArgumentException>().WithMessage("*DateTime*uint or string*");
        wrongRequest.Should().Throw<InvalidOperationException>().WithMessage("*RenameTagged*CloseTagged*");
        handler.Should().Throw<InvalidOperationException>().WithMessage("*mapped for a mediator request*");
    }

    private async Task<WebApplication> _StartAsync(Action<WebApplication>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.AddHeadlessMinimalApiEntityTagConcurrency();
        builder.Services.AddUnusedHandler<RenameTagged, Result>();
        builder.Services.AddUnusedHandler<RenameMarked, Result>();
        builder.Services.AddUnusedHandler<DeleteTagged, Result>();
        builder.Services.AddUnusedHandler<CloseTagged, Result>();
        builder.Services.AddUnusedHandler<SaveSettings, Result>();
        builder.Services.AddUnusedHandler<DatedItem, Result>();
        builder.Services.AddSingleton(_sender);

        var app = builder.Build();
        configure?.Invoke(app);
        app.MapPut<RenameTagged>("/items/{id}").RequireIfMatch((RenameTagged x) => x.Version);
        app.MapPut<RenameMarked>("/items/{id}/marked").RequireIfMatch((RenameMarked x) => x.Version);
        app.MapDelete<DeleteTagged>("/items/{id}").RequireIfMatch((DeleteTagged x) => x.Version);
        app.MapPost<CloseTagged>("/items/{id}/close").RequireIfMatch((CloseTagged x) => x.Version);
        app.MapPut<SaveSettings>("/settings").RequireIfMatch((SaveSettings x) => x.Version);
        await app.StartAsync(AbortToken);

        return app;
    }

    private async Task<HttpResponseMessage> _SendAsync(
        WebApplication app,
        string method,
        string path,
        string? json,
        string? ifMatch
    )
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, AbortToken);
    }

    public sealed record RenameTagged(string Id, string Name, uint Version) : IRequest;

    public sealed record RenameMarked(string Id, [FromBody] TaggedName Body, uint Version) : IRequest;

    public sealed record TaggedName(string Name);

    public sealed record DeleteTagged(string Id, uint Version) : IRequest;

    public sealed record CloseTagged(string Id, uint Version) : IRequest;

    public sealed record SaveSettings(string Zone, string Version) : IRequest;

    public sealed record DatedItem(DateTime At) : IRequest;
}
