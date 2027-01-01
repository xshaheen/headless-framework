// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;
using FluentValidation;
using Headless.Api;
using Headless.Context;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Dispatch;

/// <summary>
/// Proves where a mapped write takes its values from: the JSON body with the members the route names, or each member's own
/// source, and that a value a client could not send is refused when the endpoint is built.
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
    public async Task should_bind_the_route_value_and_the_rest_from_the_body_on_every_verb()
    {
        // given
        _sender
            .Send(Arg.Any<RenameItem>(), Arg.Any<CancellationToken>())
            .Returns(call => (Result<ItemView>)new ItemView(call.Arg<RenameItem>().Id, call.Arg<RenameItem>().Name));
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
#pragma warning disable ASP0018 // False positive: the message binds id from the route, and the lambda only builds the location.
            app.MapPost<RenameItem>("/items/{id}").Created((ItemView x) => $"/items/{x.Id}");
#pragma warning restore ASP0018
        });

        // when
        using var response = await _SendAsync(app, HttpMethod.Post, "/items/a1", """{"name":"Pen"}""");

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location!.ToString().Should().Be("/items/b1");
        _ = await _sender.Received(1).Send(new RenameItem("a1", "Pen"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"name\":")]
    public async Task should_refuse_an_unusable_body_as_a_request_without_a_route_value_does(string? json)
    {
        // given
        await using var app = await _StartAsync(static app =>
        {
            app.MapPut<RenameItem>("/routed/{id}");
            app.MapPut<ReplaceItem>("/body");
        });

        // when
        using var fromRoute = await _SendAsync(app, HttpMethod.Put, "/routed/a1", json);
        using var fromBody = await _SendAsync(app, HttpMethod.Put, "/body", json);

        // then
        fromRoute.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fromBody.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await _ReadProblemAsync(fromRoute);
        problem.Title.Should().Be("bad-request");
        problem.Should().Be(await _ReadProblemAsync(fromBody));
        _sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_answer_415_when_the_rest_arrives_as_another_content_type()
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
    public async Task should_bind_null_to_a_nullable_marked_body_when_none_is_sent()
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

    [Theory]
    [InlineData("""{"id":"b2","name":"Pen"}""")]
    [InlineData("""{"name":"Pen","ID":"b2"}""")]
    [InlineData("""{"\u0069d":"b2","name":"Pen","id":{"nested":[1]}}""")]
    [InlineData("""{"id":"b2","name":"Pen",}""")]
    [InlineData("\uFEFF{\"id\":\"b2\",\"name\":\"Pen\"}")]
    public async Task should_let_the_route_win_over_the_same_member_in_the_body(string json)
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPut<RenameItem>("/items/{id}"));

        // when
        using var response = await _SendAsync(app, HttpMethod.Put, "/items/a1", json);

        // then
        _ = await _sender.Received(1).Send(new RenameItem("a1", "Pen"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_leave_the_same_name_inside_another_member_alone()
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPut<MoveItem>("/items/{id}"));

        // when
        using var response = await _SendAsync(
            app,
            HttpMethod.Put,
            "/items/a1",
            """{"target":{"id":"shelf","name":"x"}}"""
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender
            .Received(1)
            .Send(new MoveItem("a1", new ItemView("shelf", "x")), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("utf-16", 16)]
    [InlineData("utf-8", 200_000)]
    public async Task should_read_a_body_in_another_encoding_and_one_larger_than_a_buffer(string charset, int length)
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPut<RenameItem>("/items/{id}"));
        var name = new string('é', length);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/items/a1");
        request.Content = new StringContent(
            $$"""{"id":"b2","name":"{{name}}"}""",
            Encoding.GetEncoding(charset),
            "application/json"
        );

        // when
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        // then
        _ = await _sender.Received(1).Send(new RenameItem("a1", name), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("7", "Dark", "true", 7, Shade.Dark, true)]
    [InlineData("007", "Light", "False", 7, Shade.Light, false)]
    [InlineData("-7", "Light", "false", -7, Shade.Light, false)]
    public async Task should_bind_numbers_booleans_and_enums_from_the_route(
        string count,
        string shade,
        string isOn,
        int expectedCount,
        Shade expectedShade,
        bool expectedIsOn
    )
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPut<TuneItem>("/items/{count}/{shade}/{isOn}"));

        // when
        using var response = await _SendAsync(
            app,
            HttpMethod.Put,
            $"/items/{count}/{shade}/{isOn}",
            """{"name":"Pen"}"""
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender
            .Received(1)
            .Send(new TuneItem(expectedCount, expectedShade, expectedIsOn, "Pen"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("many", "Dark")]
    [InlineData("1-2", "Dark")]
    [InlineData("99999999999", "Dark")]
    [InlineData("7", "1")]
    [InlineData("7", "Purple")]
    [InlineData("1,\"name\":\"evil\"", "Dark")]
    [InlineData("7", "Dark\",\"name\":\"evil")]
    public async Task should_answer_400_for_a_route_value_the_member_cannot_hold(string count, string shade)
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPut<TuneItem>("/items/{count}/{shade}/{isOn}"));
        var path = $"/items/{Uri.EscapeDataString(count)}/{Uri.EscapeDataString(shade)}/true";

        // when
        using var response = await _SendAsync(app, HttpMethod.Put, path, """{"name":"Pen"}""");

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _ReadProblemAsync(response)).Title.Should().Be("bad-request");
        _sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_quotes_of_a_route_value_inside_a_text_member()
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPut<RenameItem>("/items/{id}"));
        const string id = "a\",\"name\":\"evil";

        // when
        using var response = await _SendAsync(
            app,
            HttpMethod.Put,
            $"/items/{Uri.EscapeDataString(id)}",
            """{"name":"Pen"}"""
        );

        // then
        _ = await _sender.Received(1).Send(new RenameItem(id, "Pen"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("""{"id":"b2"}""")]
    [InlineData("""{"name":"Pen","name":"Ink"}""")]
    [InlineData("""{"name":"Pen"}{"name":"Ink"}""")]
    [InlineData("""{"name":"Pen" """)]
    [InlineData("""["Pen"]""")]
    [InlineData("""null null""")]
    public async Task should_answer_400_for_a_body_that_is_not_the_rest_of_the_request(string json)
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPut<RenameItem>("/items/{id}"));

        // when
        using var response = await _SendAsync(app, HttpMethod.Put, "/items/a1", json);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_never_take_the_client_value_when_the_url_leaves_an_optional_parameter_out()
    {
        // given
        await using var app = await _StartAsync(static app => app.MapPut<LabelItem>("/labels/{label?}"));

        // when
        using var without = await _SendAsync(app, HttpMethod.Put, "/labels", """{"id":"a1","label":"client"}""");
        using var with = await _SendAsync(app, HttpMethod.Put, "/labels/new", """{"id":"a1","label":"client"}""");

        // then
        _ = await _sender.Received(1).Send(new LabelItem("a1", Label: null), Arg.Any<CancellationToken>());
        _ = await _sender.Received(1).Send(new LabelItem("a1", "new"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_take_members_from_the_prefix_of_a_route_group()
    {
        // given one request with a member left for the body, and one without
        await using var app = await _StartAsync(static app =>
        {
            var item = app.MapGroup("/items/{id}");
            item.MapPost<RenameItem>("/rename");
            item.MapPost<LabelItem>("/labels/{label}");
        });

        // when
        using var renamed = await _SendAsync(app, HttpMethod.Post, "/items/a1/rename", """{"name":"Pen"}""");
        using var labelled = await _SendAsync(app, HttpMethod.Post, "/items/a1/labels/new", body: null);

        // then
        labelled.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = await _sender.Received(1).Send(new RenameItem("a1", "Pen"), Arg.Any<CancellationToken>());
        _ = await _sender.Received(1).Send(new LabelItem("a1", "new"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_give_filters_the_bound_request()
    {
        // given
        RenameItem? seen = null;
        await using var app = await _StartAsync(app =>
            app.MapPut<RenameItem>("/items/{id}")
                .AddEndpointFilter(
                    (context, next) =>
                    {
                        seen = context.Arguments.OfType<RenameItem>().Single();

                        return next(context);
                    }
                )
        );

        // when
        using var response = await _SendAsync(app, HttpMethod.Put, "/items/a1", """{"name":"Pen"}""");

        // then
        seen.Should().Be(new RenameItem("a1", "Pen"));
    }

    [Fact]
    public async Task should_refuse_a_route_value_the_json_contract_cannot_take()
    {
        // given
        await using var hidden = await _StartAsync(static app => app.MapPut<HiddenItem>("/items/{id}"));
        await using var converted = await _StartAsync(static app => app.MapPut<ConvertedItem>("/items/{id}"));

        // when
        var buildHidden = () => hidden.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        var buildConverted = () => converted.Services.GetRequiredService<EndpointDataSource>().Endpoints;

        // then
        buildHidden.Should().Throw<InvalidOperationException>().WithMessage("PUT '/items/{id}'*Id*[JsonIgnore]*");
        buildConverted.Should().Throw<InvalidOperationException>().WithMessage("PUT '/items/{id}'*converter*");
    }

    [Fact]
    public async Task should_refuse_a_write_that_would_read_a_text_member_from_the_query_string()
    {
        // given
        await using var price = await _StartAsync(static app => app.MapPut<PriceItem>("/items/{id}"));
        await using var note = await _StartAsync(static app => app.MapPut<NoteItem>("/items/{id}"));

        foreach (var app in new[] { price, note })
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
            builder.Services.AddUnusedHandler<NoteItem, Result>();
            builder.Services.AddUnusedHandler<MoveItem, Result>();
            builder.Services.AddUnusedHandler<TuneItem, Result>();
            builder.Services.AddUnusedHandler<HiddenItem, Result>();
            builder.Services.AddUnusedHandler<ConvertedItem, Result>();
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

    public enum Shade
    {
        Light = 0,
        Dark = 1,
    }

    public sealed record ItemNote(string Text);

    private sealed record RenameItem(string Id, string Name) : IRequest<Result<ItemView>>;

    private sealed record ReplaceItem(string Name) : IRequest<Result<ItemView>>;

    private sealed record RevokeItem(string Id) : IRequest;

    private sealed record PriceItem(string Id, decimal Price, [FromQuery] string? Reason) : IRequest;

    private sealed record LabelItem(string Id, string? Label) : IRequest;

    private sealed record NoteItem(string Id, string Note, [FromQuery] string? Reason) : IRequest;

    private sealed record MoveItem(string Id, ItemView Target) : IRequest;

    private sealed record TuneItem(int Count, Shade Shade, bool IsOn, string Name) : IRequest;

    private sealed record HiddenItem([property: JsonIgnore] string? Id, string Name) : IRequest;

    [JsonConverter(typeof(ConvertedItemConverter))]
    private sealed record ConvertedItem(string Id, string Name) : IRequest;

    private sealed class ConvertedItemConverter : JsonConverter<ConvertedItem>
    {
        public override ConvertedItem Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, ConvertedItem value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    private sealed record SignOut : IRequest;

    private sealed record CloseItem(string Id, [FromBody] ItemNote? Note) : IRequest;

    private sealed record CloseMonth(Month Month) : IRequest;

    private sealed record TagItem(string Id, [FromQuery] string[] Tags) : IRequest;

    private sealed class CloseItemHandler : IRequestHandler<CloseItem>
    {
        public ValueTask<Result> HandleAsync(CloseItem request, CancellationToken cancellationToken) =>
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
