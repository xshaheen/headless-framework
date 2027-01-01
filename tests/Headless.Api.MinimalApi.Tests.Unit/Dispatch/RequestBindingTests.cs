// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using FluentValidation;
using Headless.Api;
using Headless.Context;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Dispatch;

/// <summary>
/// Proves where a mapped write takes its values from: the JSON body, or the route with a member as the body, and that a
/// value a client could not send is refused when the endpoint is built.
/// </summary>
public sealed class RequestBindingTests : TestBase
{
    private static readonly HttpMethod[] _Verbs = [HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch];

    private readonly ISender _sender = Substitute.For<ISender>();

    public RequestBindingTests()
    {
        // A substitute answers default(Result), which is neither a success nor a failure.
        _sender.Send(Arg.Any<IRequest<Result>>(), Arg.Any<CancellationToken>()).Returns(Result.Success);
    }

    [Fact]
    public async Task should_bind_the_route_value_and_the_body_member_on_every_verb()
    {
        // given
        _sender
            .Send(Arg.Any<RenameItem>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                (Result<ItemView>)new ItemView(call.Arg<RenameItem>().Id, call.Arg<RenameItem>().Body.Name)
            );
        await using var app = await _StartAsync(static app =>
        {
            app.MapPost<RenameItem>("/items/{id}");
            app.MapPut<RenameItem>("/items/{id}");
            app.MapPatch<RenameItem>("/items/{id}");
        });

        foreach (var verb in _Verbs)
        {
            // when
            using var response = await _SendAsync(app, verb, "/items/a1", """{"name":"Pen"}""");

            // then
            response.StatusCode.Should().Be(HttpStatusCode.OK, verb.Method);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
            body.RootElement.GetProperty("id").GetString().Should().Be("a1", verb.Method);
            body.RootElement.GetProperty("name").GetString().Should().Be("Pen", verb.Method);
        }
    }

    [Fact]
    public async Task should_run_a_route_only_or_empty_message_and_ignore_any_body_sent_with_it()
    {
        // given
        await using var app = await _StartAsync(static app =>
        {
            app.MapPost<RevokeItem>("/items/{id}");
            app.MapPut<RevokeItem>("/items/{id}");
            app.MapPatch<RevokeItem>("/items/{id}");
            app.MapPost<SignOut>("/empty/any");
            app.MapPut<SignOut>("/empty/any");
            app.MapPatch<SignOut>("/empty/any");
        });

        foreach (var verb in _Verbs)
        {
            foreach (var path in new[] { "/items/a1", "/empty/any" })
            {
                // when
                using var withoutBody = await _SendAsync(app, verb, path, body: null);
                using var withBody = await _SendAsync(app, verb, path, "stray", "text/plain");

                // then
                withoutBody.StatusCode.Should().Be(HttpStatusCode.NoContent, "{0} {1}", verb, path);
                withBody.StatusCode.Should().Be(HttpStatusCode.NoContent, "{0} {1}", verb, path);
            }
        }

        _ = await _sender.Received(6).Send(new RevokeItem("a1"), Arg.Any<CancellationToken>());
        _ = await _sender.Received(6).Send(new SignOut(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_answer_201_with_the_location_of_the_created_value()
    {
        // given
        _sender
            .Send(Arg.Any<RenameItem>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new ItemView("b1", "x"));
        await using var app = await _StartAsync(static app =>
        {
#pragma warning disable ASP0018 // False positive: the message binds id through [AsParameters], and the lambda only builds the location.
            app.MapPost<RenameItem>("/items/{id}").Created((ItemView x) => $"/items/{x.Id}");
#pragma warning restore ASP0018
        });

        // when
        using var response = await _SendAsync(app, HttpMethod.Post, "/items/a1", """{"name":"Pen"}""");

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location!.ToString().Should().Be("/items/b1");
        _ = await _sender.Received(1).Send(new RenameItem("a1", new ItemName("Pen")), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"name\":")]
    public async Task should_refuse_an_unusable_body_as_the_body_bound_helper_does(string? json)
    {
        // given
        await using var app = await _StartAsync(static app =>
        {
            app.MapPut<RenameItem>("/parameters/{id}");
            app.MapPut<ReplaceItem>("/body");
        });

        // when
        using var fromParameters = await _SendAsync(app, HttpMethod.Put, "/parameters/a1", json);
        using var fromBody = await _SendAsync(app, HttpMethod.Put, "/body", json);

        // then
        fromParameters.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fromBody.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await _ReadProblemAsync(fromParameters);
        problem.Title.Should().Be("bad-request");
        problem.Should().Be(await _ReadProblemAsync(fromBody));
        _sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_answer_415_when_the_body_member_arrives_as_another_content_type()
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPut<RenameItem>("/items/{id}"));

        // when
        using var response = await _SendAsync(app, HttpMethod.Put, "/items/a1", "name=Pen", "text/plain");

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        _sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_bind_null_to_a_nullable_body_member_when_no_body_is_sent()
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPost<CloseItem>("/items/{id}/close"));

        // when
        using var response = await _SendAsync(app, HttpMethod.Post, "/items/a1/close", body: null);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender.Received(1).Send(new CloseItem("a1", Note: null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_bind_a_generated_primitive_from_the_route_and_refuse_one_that_does_not_parse()
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPost<CloseMonth>("/months/{month}/close"));

        // when
        using var valid = await _SendAsync(app, HttpMethod.Post, "/months/3/close", body: null);
        using var invalid = await _SendAsync(app, HttpMethod.Post, "/months/march/close", body: null);

        // then
        valid.StatusCode.Should().Be(HttpStatusCode.NoContent);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _sender.ReceivedCalls().Should().ContainSingle();
        _ = await _sender.Received(1).Send(new CloseMonth(new Month(3)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_bind_repeated_query_values_to_an_array_marked_from_query()
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPost<TagItem>("/items/{id}/tags"));

        // when
        using var response = await _SendAsync(app, HttpMethod.Post, "/items/a1/tags?tags=new&tags=sale", body: null);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender
            .Received(1)
            .Send(
                Arg.Is<TagItem>(message => message.Id == "a1" && message.Tags.SequenceEqual(new[] { "new", "sale" })),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_answer_422_when_the_mediator_refuses_the_message()
    {
        // given the real mediator, which validates what it sends
        await using var app = await _StartAsync(
            static app => app.MapGroup("/items").MapPost<CloseItem>("/{id}/close"),
            static services => services.AddRequestHandler<CloseItem, Result, CloseItemHandler>()
        );

        // when
        using var refused = await _SendAsync(app, HttpMethod.Post, "/items/a1/close", """{"text":""}""");
        using var accepted = await _SendAsync(app, HttpMethod.Post, "/items/a1/close", """{"text":"done"}""");

        // then
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        accepted.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task should_refuse_a_body_bound_request_whose_member_the_route_group_names()
    {
        // given
        await using var app = await _StartAsync(static app =>
            app.MapGroup("/items/{id}").MapPost<RenameItem>("/rename")
        );

        // when
        var build = () => app.Services.GetRequiredService<EndpointDataSource>().Endpoints;

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("POST '/items/{id}/rename'*'{Id}' of the route group*");
    }

    [Fact]
    public async Task should_refuse_a_write_that_would_read_a_text_member_from_the_query_string()
    {
        // given
        await using var price = await _StartAsync(static app => app.MapPut<PriceItem>("/items/{id}"));
        await using var label = await _StartAsync(static app => app.MapPut<LabelItem>("/items/{id}"));

        foreach (var app in new[] { price, label })
        {
            // when
            var build = () => app.Services.GetRequiredService<EndpointDataSource>().Endpoints;

            // then
            build
                .Should()
                .Throw<InvalidOperationException>()
                .WithMessage("PUT '/items/{id}'*from the query string*[FromQuery]*");
        }
    }

    private async Task<WebApplication> _StartAsync(
        Action<WebApplication> map,
        Action<IServiceCollection>? addMediator = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.AddStatusCodesRewriterMiddleware();
        builder.Services.ConfigureHeadlessMinimalApi();
        builder.Services.AddSingleton<IValidator<CloseItem>, CloseItemValidator>();

        if (addMediator is null)
        {
            builder.Services.AddSingleton(_sender);
            builder.Services.AddUnusedHandler<RenameItem, Result<ItemView>>();
            builder.Services.AddUnusedHandler<ReplaceItem, Result<ItemView>>();
            builder.Services.AddUnusedHandler<RevokeItem, Result>();
            builder.Services.AddUnusedHandler<SignOut, Result>();
            builder.Services.AddUnusedHandler<CloseItem, Result>();
            builder.Services.AddUnusedHandler<CloseMonth, Result>();
            builder.Services.AddUnusedHandler<TagItem, Result>();
            builder.Services.AddUnusedHandler<PriceItem, Result>();
            builder.Services.AddUnusedHandler<LabelItem, Result>();
        }
        else
        {
            addMediator(builder.Services);
        }

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodesRewriter();
        map(app);
        await app.StartAsync(AbortToken);

        return app;
    }

    private static async Task<HttpResponseMessage> _SendAsync(
        WebApplication app,
        HttpMethod method,
        string url,
        string? body,
        string contentType = "application/json"
    )
    {
        using var request = new HttpRequestMessage(method, url);

        if (body is not null)
        {
            request.Content = new StringContent(body, new MediaTypeHeaderValue(contentType));
        }

        return await app.GetTestClient().SendAsync(request, AbortToken);
    }

    private static async Task<(string? Title, int Status, string? Detail)> _ReadProblemAsync(
        HttpResponseMessage response
    )
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        var problem = body.RootElement;

        return (
            problem.GetProperty("title").GetString(),
            problem.GetProperty("status").GetInt32(),
            problem.GetProperty("detail").GetString()
        );
    }

    public sealed record ItemView(string Id, string Name);

    public sealed record ItemName(string Name);

    public sealed record ItemNote(string Text);

    private sealed record RenameItem(string Id, ItemName Body) : IRequest<Result<ItemView>>;

    private sealed record ReplaceItem(string Name) : IRequest<Result<ItemView>>;

    private sealed record RevokeItem(string Id) : IRequest;

    private sealed record PriceItem(string Id, decimal Price) : IRequest;

    private sealed record LabelItem(string Id, string? Label) : IRequest;

    private sealed record SignOut : IRequest;

    private sealed record CloseItem(string Id, ItemNote? Note) : IRequest;

    private sealed record CloseMonth(Month Month) : IRequest;

    private sealed record TagItem(string Id, [FromQuery] string[] Tags) : IRequest;

    private sealed class CloseItemHandler : IRequestHandler<CloseItem>
    {
        public ValueTask<Result> Handle(CloseItem request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    private sealed class CloseItemValidator : AbstractValidator<CloseItem>
    {
        public CloseItemValidator()
        {
            RuleFor(request => request.Note!.Text).NotEmpty().When(request => request.Note is not null);
        }
    }
}
