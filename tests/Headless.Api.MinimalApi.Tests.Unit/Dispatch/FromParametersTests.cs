// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using FluentValidation;
using Headless.Api;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Dispatch;

/// <summary>
/// Proves what the <c>Map*FromParameters</c> helpers bind and answer: a message takes its members from the route, the
/// query string, and a body member, on every verb, in both dispatch families.
/// </summary>
public sealed class FromParametersTests : TestBase
{
    private static readonly HttpMethod[] _Verbs = [HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch];

    private readonly ISender _sender = Substitute.For<ISender>();

    [Fact]
    public async Task should_bind_the_route_value_and_the_body_member_in_both_families_on_every_verb()
    {
        // given
        _sender
            .Send(Arg.Any<RenameRequest<ItemView>>(), Arg.Any<CancellationToken>())
            .Returns(call => _View(call.Arg<RenameRequest<ItemView>>()));
        _sender
            .Send(Arg.Any<RenameCommand<ItemView>>(), Arg.Any<CancellationToken>())
            .Returns(call => _View(call.Arg<RenameCommand<ItemView>>()));
        _sender
            .Send(Arg.Any<RenameRequest<Result<ItemView>>>(), Arg.Any<CancellationToken>())
            .Returns(call => (Result<ItemView>)_View(call.Arg<RenameRequest<Result<ItemView>>>()));
        _sender
            .Send(Arg.Any<RenameCommand<Result<ItemView>>>(), Arg.Any<CancellationToken>())
            .Returns(call => (Result<ItemView>)_View(call.Arg<RenameCommand<Result<ItemView>>>()));
        await using var app = await _StartAsync(static app =>
        {
            app.MapPostRequestFromParameters<RenameRequest<ItemView>, ItemView>("/plain/request/{id}");
            app.MapPutRequestFromParameters<RenameRequest<ItemView>, ItemView>("/plain/request/{id}");
            app.MapPatchRequestFromParameters<RenameRequest<ItemView>, ItemView>("/plain/request/{id}");
            app.MapPostCommandFromParameters<RenameCommand<ItemView>, ItemView>("/plain/command/{id}");
            app.MapPutCommandFromParameters<RenameCommand<ItemView>, ItemView>("/plain/command/{id}");
            app.MapPatchCommandFromParameters<RenameCommand<ItemView>, ItemView>("/plain/command/{id}");
            app.MapPostRequestFromParameters<RenameRequest<Result<ItemView>>, ItemView>("/result/request/{id}");
            app.MapPutRequestFromParameters<RenameRequest<Result<ItemView>>, ItemView>("/result/request/{id}");
            app.MapPatchRequestFromParameters<RenameRequest<Result<ItemView>>, ItemView>("/result/request/{id}");
            app.MapPostCommandFromParameters<RenameCommand<Result<ItemView>>, ItemView>("/result/command/{id}");
            app.MapPutCommandFromParameters<RenameCommand<Result<ItemView>>, ItemView>("/result/command/{id}");
            app.MapPatchCommandFromParameters<RenameCommand<Result<ItemView>>, ItemView>("/result/command/{id}");
        });

        foreach (var verb in _Verbs)
        {
            foreach (var path in new[] { "/plain/request", "/plain/command", "/result/request", "/result/command" })
            {
                // when
                using var response = await _SendAsync(app, verb, $"{path}/a1", """{"name":"Pen"}""");

                // then
                response.StatusCode.Should().Be(HttpStatusCode.OK, "{0} {1}", verb, path);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
                body.RootElement.GetProperty("id").GetString().Should().Be("a1", "{0} {1}", verb, path);
                body.RootElement.GetProperty("name").GetString().Should().Be("Pen", "{0} {1}", verb, path);
            }
        }
    }

    [Fact]
    public async Task should_run_a_route_only_or_empty_message_and_ignore_any_body_sent_with_it()
    {
        // given
        _sender
            .Send(Arg.Any<RevokeRequest<Result<Success>>>(), Arg.Any<CancellationToken>())
            .Returns((Result<Success>)Result.Success);
        _sender
            .Send(Arg.Any<RevokeCommand<Result<Success>>>(), Arg.Any<CancellationToken>())
            .Returns((Result<Success>)Result.Success);
        await using var app = await _StartAsync(static app =>
        {
            app.MapPostRequestFromParameters<RevokeRequest<Unit>>("/plain/request/{id}");
            app.MapPutRequestFromParameters<RevokeRequest<Unit>>("/plain/request/{id}");
            app.MapPatchRequestFromParameters<RevokeRequest<Unit>>("/plain/request/{id}");
            app.MapPostCommandFromParameters<RevokeCommand<Unit>>("/plain/command/{id}");
            app.MapPutCommandFromParameters<RevokeCommand<Unit>>("/plain/command/{id}");
            app.MapPatchCommandFromParameters<RevokeCommand<Unit>>("/plain/command/{id}");
            app.MapPostRequestFromParameters<RevokeRequest<Result<Success>>>("/result/request/{id}");
            app.MapPutRequestFromParameters<RevokeRequest<Result<Success>>>("/result/request/{id}");
            app.MapPatchRequestFromParameters<RevokeRequest<Result<Success>>>("/result/request/{id}");
            app.MapPostCommandFromParameters<RevokeCommand<Result<Success>>>("/result/command/{id}");
            app.MapPutCommandFromParameters<RevokeCommand<Result<Success>>>("/result/command/{id}");
            app.MapPatchCommandFromParameters<RevokeCommand<Result<Success>>>("/result/command/{id}");
            app.MapPostCommandFromParameters<SignOut>("/empty/command/any");
            app.MapPutCommandFromParameters<SignOut>("/empty/command/any");
            app.MapPatchCommandFromParameters<SignOut>("/empty/command/any");
        });

        foreach (var verb in _Verbs)
        {
            foreach (
                var path in new[]
                {
                    "/plain/request/a1",
                    "/plain/command/a1",
                    "/result/request/a1",
                    "/result/command/a1",
                    "/empty/command/any",
                }
            )
            {
                // when
                using var withoutBody = await _SendAsync(app, verb, path, body: null);
                using var withBody = await _SendAsync(app, verb, path, "stray", "text/plain");

                // then
                withoutBody.StatusCode.Should().Be(HttpStatusCode.NoContent, "{0} {1}", verb, path);
                withBody.StatusCode.Should().Be(HttpStatusCode.NoContent, "{0} {1}", verb, path);
            }
        }

        await _sender.Received(6).Send(new RevokeRequest<Unit>("a1"), Arg.Any<CancellationToken>());
        await _sender.Received(6).Send(new RevokeCommand<Unit>("a1"), Arg.Any<CancellationToken>());
        _ = await _sender.Received(6).Send(new RevokeRequest<Result<Success>>("a1"), Arg.Any<CancellationToken>());
        _ = await _sender.Received(6).Send(new RevokeCommand<Result<Success>>("a1"), Arg.Any<CancellationToken>());
        await _sender.Received(6).Send(new SignOut(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_answer_201_with_the_location_of_the_created_value()
    {
        // given
        _sender
            .Send(Arg.Any<RenameRequest<ItemView>>(), Arg.Any<CancellationToken>())
            .Returns(new ItemView("b1", "x"));
        _sender.Send(Arg.Any<RenameCommand<ItemView>>(), Arg.Any<CancellationToken>()).Returns(new ItemView("b2", "x"));
        _sender
            .Send(Arg.Any<RenameRequest<Result<ItemView>>>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new ItemView("b3", "x"));
        _sender
            .Send(Arg.Any<RenameCommand<Result<ItemView>>>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new ItemView("b4", "x"));
        await using var app = await _StartAsync(static app =>
        {
#pragma warning disable ASP0018 // False positive: the message binds id through [AsParameters], and the lambda only builds the location.
            app.MapPostRequestFromParameters<RenameRequest<ItemView>, ItemView>("/1/{id}", x => $"/items/{x.Id}");
            app.MapPostCommandFromParameters<RenameCommand<ItemView>, ItemView>("/2/{id}", x => $"/items/{x.Id}");
            app.MapPostRequestFromParameters<RenameRequest<Result<ItemView>>, ItemView>("/3/{id}", x =>
                $"/items/{x.Id}"
            );
            app.MapPostCommandFromParameters<RenameCommand<Result<ItemView>>, ItemView>("/4/{id}", x =>
                $"/items/{x.Id}"
            );
#pragma warning restore ASP0018
        });

        foreach (var number in new[] { 1, 2, 3, 4 })
        {
            // when
            using var response = await _SendAsync(app, HttpMethod.Post, $"/{number}/a1", """{"name":"Pen"}""");

            // then
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            response.Headers.Location!.ToString().Should().Be($"/items/b{number}");
        }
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
            app.MapPutRequestFromParameters<RenameRequest<ItemView>, ItemView>("/parameters/{id}");
            app.MapPutRequest<RenameRequest<ItemView>, ItemView>("/body/{id}");
        });

        // when
        using var fromParameters = await _SendAsync(app, HttpMethod.Put, "/parameters/a1", json);
        using var fromBody = await _SendAsync(app, HttpMethod.Put, "/body/a1", json);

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
        await using var app = await _StartAsync(static app =>
            app.MapPutRequestFromParameters<RenameRequest<ItemView>, ItemView>("/items/{id}")
        );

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
        await using var app = await _StartAsync(static app =>
            app.MapPostCommandFromParameters<CloseCommand>("/items/{id}/close")
        );

        // when
        using var response = await _SendAsync(app, HttpMethod.Post, "/items/a1/close", body: null);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await _sender.Received(1).Send(new CloseCommand("a1", Note: null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_bind_a_generated_primitive_from_the_route_and_refuse_one_that_does_not_parse()
    {
        // given
        await using var app = await _StartAsync(static app =>
            app.MapPostCommandFromParameters<CloseMonth>("/months/{month}/close")
        );

        // when
        using var valid = await _SendAsync(app, HttpMethod.Post, "/months/3/close", body: null);
        using var invalid = await _SendAsync(app, HttpMethod.Post, "/months/march/close", body: null);

        // then
        valid.StatusCode.Should().Be(HttpStatusCode.NoContent);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _sender.ReceivedCalls().Should().ContainSingle();
        await _sender.Received(1).Send(new CloseMonth(new Month(3)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_bind_repeated_query_values_to_an_array_marked_from_query()
    {
        // given
        await using var app = await _StartAsync(static app =>
            app.MapPostCommandFromParameters<TagItem>("/items/{id}/tags")
        );

        // when
        using var response = await _SendAsync(app, HttpMethod.Post, "/items/a1/tags?tags=new&tags=sale", body: null);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await _sender
            .Received(1)
            .Send(
                Arg.Is<TagItem>(message => message.Id == "a1" && message.Tags.SequenceEqual(new[] { "new", "sale" })),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_validate_the_message_when_the_group_validates_arguments()
    {
        // given
        await using var app = await _StartAsync(static app =>
            app.MapGroup("/items").ValidateArguments().MapPostCommandFromParameters<CloseCommand>("/{id}/close")
        );

        // when
        using var response = await _SendAsync(app, HttpMethod.Post, "/items/a1/close", """{"text":""}""");

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        _sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void should_reject_null_arguments()
    {
        // given
        var endpoints = new TestEndpointRouteBuilder(new ServiceCollection().BuildServiceProvider());

        // when
        var nullBuilder = () => ((IEndpointRouteBuilder)null!).MapPostCommandFromParameters<SignOut>("/items");
        var nullPattern = () => endpoints.MapPutCommandFromParameters<SignOut>(null!);
        var nullPlainLocation = () =>
            endpoints.MapPostRequestFromParameters<RenameRequest<ItemView>, ItemView>("/items", null!);
        var nullResultLocation = () =>
            endpoints.MapPostCommandFromParameters<RenameCommand<Result<ItemView>>, ItemView>("/items", null!);

        // then
        nullBuilder.Should().Throw<ArgumentNullException>();
        nullPattern.Should().Throw<ArgumentNullException>();
        nullPlainLocation.Should().Throw<ArgumentNullException>();
        nullResultLocation.Should().Throw<ArgumentNullException>();
    }

    private async Task<WebApplication> _StartAsync(Action<WebApplication> map)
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
        builder.Services.AddSingleton(_sender);
        builder.Services.AddSingleton<IValidator<CloseCommand>, CloseCommandValidator>();

        var app = builder.Build();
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

    private static ItemView _View(IRename message) => new(message.Id, message.Body.Name);

    public sealed record ItemView(string Id, string Name);

    public sealed record ItemName(string Name);

    public sealed record ItemNote(string Text);

    private interface IRename
    {
        string Id { get; }

        ItemName Body { get; }
    }

    private sealed record RenameRequest<TResponse>(string Id, ItemName Body) : IRequest<TResponse>, IRename;

    private sealed record RenameCommand<TResponse>(string Id, ItemName Body) : ICommand<TResponse>, IRename;

    private sealed record RevokeRequest<TResponse>(string Id) : IRequest<TResponse>;

    private sealed record RevokeCommand<TResponse>(string Id) : ICommand<TResponse>;

    private sealed record SignOut : ICommand;

    private sealed record CloseCommand(string Id, ItemNote? Note) : ICommand;

    private sealed record CloseMonth(Month Month) : ICommand;

    private sealed record TagItem(string Id, [FromQuery] string[] Tags) : ICommand;

    private sealed class CloseCommandValidator : AbstractValidator<CloseCommand>
    {
        public CloseCommandValidator()
        {
            RuleFor(command => command.Note!.Text).NotEmpty().When(command => command.Note is not null);
        }
    }
}
