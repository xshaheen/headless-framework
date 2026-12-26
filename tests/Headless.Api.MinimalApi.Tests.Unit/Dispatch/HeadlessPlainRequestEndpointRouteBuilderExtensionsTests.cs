// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Dispatch;

public sealed class HeadlessPlainRequestEndpointRouteBuilderExtensionsTests : TestBase
{
    private readonly ISender _sender = Substitute.For<ISender>();

    [Fact]
    public async Task should_bind_a_get_request_from_route_and_query_values_and_answer_its_value()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<FindItem>(), Arg.Any<CancellationToken>())
            .Returns(call => new ItemView(call.Arg<FindItem>().Id, call.Arg<FindItem>().Lang ?? ""));

        // when
        endpoints.MapGetRequest<FindItem, ItemView>("/items/{id}");
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.RouteValues["id"] = "a1";
        httpContext.Request.QueryString = new QueryString("?lang=ar");
        var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
        await endpoint.RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("id").GetString().Should().Be("a1");
        body.GetProperty("name").GetString().Should().Be("ar");
        endpoint
            .Metadata.OfType<IProducesResponseTypeMetadata>()
            .Should()
            .ContainSingle(response => response.StatusCode == StatusCodes.Status200OK)
            .Which.Type.Should()
            .Be<ItemView>();
    }

    [Fact]
    public async Task should_bind_a_post_request_from_the_body_and_answer_its_value()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>())
            .Returns(call => new ItemView("a1", call.Arg<CreateItem>().Name));

        // when
        endpoints.MapPostRequest<CreateItem, ItemView>("/items");
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"Pen"}""");
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("name").GetString().Should().Be("Pen");
    }

    [Fact]
    public async Task should_answer_200_without_a_body_when_the_handler_returns_null()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender.Send(Arg.Any<FindOptionalItem>(), Arg.Any<CancellationToken>()).Returns((ItemView?)null);

        // when
        endpoints.MapGetRequest<FindOptionalItem, ItemView?>("/items/{id}");
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.RouteValues["id"] = "a1";
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        // TypedResults.Ok writes no body for a null value, as a hand-written Minimal API handler would.
        httpContext.Response.Body.Length.Should().Be(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    public async Task should_answer_400_problem_for_an_empty_body_without_sending(string body)
    {
        // given
        await using var services = _CreateServices();
        var cases = new Action<IEndpointRouteBuilder>[]
        {
            static e => e.MapPostRequest<CreateItem, ItemView>("/items"),
            static e => e.MapPostRequest<CreateItem, ItemView>("/items", item => $"/items/{item.Id}"),
            static e => e.MapPutRequest<ArchiveItem>("/items"),
            static e => e.MapPostQuery<FindItemQuery, ItemView>("/items"),
            static e => e.MapPatchCommand<MutateItemCommand, ItemView>("/items"),
            static e => e.MapPostCommand<MutateItemCommand, ItemView>("/items", item => $"/items/{item.Id}"),
            static e => e.MapPutCommand<ArchiveItemCommand>("/items"),
        };

        foreach (var map in cases)
        {
            var endpoints = new TestEndpointRouteBuilder(services);
            map(endpoints);
            var httpContext = MinimalApiTestHost.CreatePostContext(services, body);
            var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
            httpContext.Request.Method = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods[0];

            // when
            await endpoint.RequestDelegate!(httpContext);

            // then
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest, endpoint.DisplayName);
            httpContext.Response.ContentType.Should().StartWith("application/problem+json");
            httpContext.Response.Headers.Location.Should().BeEmpty();
        }

        _sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_answer_201_with_location_for_a_created_post()
    {
        // given
        await using var services = _CreateServices();
        _sender.Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>()).Returns(new ItemView("a1", "Pen"));
        _sender.Send(Arg.Any<MutateItemCommand>(), Arg.Any<CancellationToken>()).Returns(new ItemView("c1", "Pen"));
        var cases = new (string Location, Action<IEndpointRouteBuilder> Map)[]
        {
            ("/items/a1", static e => e.MapPostRequest<CreateItem, ItemView>("/items", item => $"/items/{item.Id}")),
            ("/items/c1", static e =>
                e.MapPostCommand<MutateItemCommand, ItemView>("/items", item => $"/items/{item.Id}")
            ),
        };

        foreach (var (location, map) in cases)
        {
            var endpoints = new TestEndpointRouteBuilder(services);
            map(endpoints);
            var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"id":"x","name":"Pen"}""");
            var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);

            // when
            await endpoint.RequestDelegate!(httpContext);

            // then
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
            httpContext.Response.Headers.Location.ToString().Should().Be(location);
            endpoint
                .Metadata.OfType<IProducesResponseTypeMetadata>()
                .Select(response => (response.StatusCode, response.Type))
                .Should()
                .Equal((StatusCodes.Status201Created, typeof(ItemView)));
        }
    }

    [Fact]
    public async Task should_answer_204_for_unit_requests_queries_and_commands_on_every_verb()
    {
        // given
        await using var services = _CreateServices();
        _sender.Send(Arg.Any<ArchiveItem>(), Arg.Any<CancellationToken>()).Returns(Unit.Value);
        _sender.Send(Arg.Any<ArchiveItemCommand>(), Arg.Any<CancellationToken>()).Returns(Unit.Value);
        _sender.Send(Arg.Any<CheckItemQuery>(), Arg.Any<CancellationToken>()).Returns(Unit.Value);
        var cases = new (string Method, Action<IEndpointRouteBuilder> Map)[]
        {
            (HttpMethods.Get, static e => e.MapGetRequest<ArchiveItem>("/items/{id}")),
            (HttpMethods.Delete, static e => e.MapDeleteRequest<ArchiveItem>("/items/{id}")),
            (HttpMethods.Post, static e => e.MapPostRequest<ArchiveItem>("/items/{id}")),
            (HttpMethods.Put, static e => e.MapPutRequest<ArchiveItem>("/items/{id}")),
            (HttpMethods.Patch, static e => e.MapPatchRequest<ArchiveItem>("/items/{id}")),
            (HttpMethods.Get, static e => e.MapGetQuery<CheckItemQuery>("/items/{id}")),
            (HttpMethods.Delete, static e => e.MapDeleteCommand<ArchiveItemCommand>("/items/{id}")),
            (HttpMethods.Post, static e => e.MapPostCommand<ArchiveItemCommand>("/items/{id}")),
            (HttpMethods.Put, static e => e.MapPutCommand<ArchiveItemCommand>("/items/{id}")),
            (HttpMethods.Patch, static e => e.MapPatchCommand<ArchiveItemCommand>("/items/{id}")),
        };

        foreach (var (method, map) in cases)
        {
            var endpoints = new TestEndpointRouteBuilder(services);
            map(endpoints);
            var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"id":"a1"}""");
            httpContext.Request.Method = method;
            httpContext.Request.RouteValues["id"] = "a1";
            var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);

            // when
            await endpoint.RequestDelegate!(httpContext);

            // then
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status204NoContent, method);
            endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Should().Equal(method);
            endpoint
                .Metadata.OfType<IProducesResponseTypeMetadata>()
                .Select(response => response.StatusCode)
                .Should()
                .Equal([StatusCodes.Status204NoContent], method);
        }

        await _sender.Received(5).Send(Arg.Is<ArchiveItem>(item => item.Id == "a1"), Arg.Any<CancellationToken>());
        await _sender
            .Received(4)
            .Send(Arg.Is<ArchiveItemCommand>(command => command.Id == "a1"), Arg.Any<CancellationToken>());
        await _sender.Received(1).Send(Arg.Is<CheckItemQuery>(query => query.Id == "a1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void should_refuse_an_api_result_named_as_the_plain_response_type_when_mapping()
    {
        // given
        var endpoints = new TestEndpointRouteBuilder(new ServiceCollection().BuildServiceProvider());
        var maps = new Action[]
        {
            () => endpoints.MapGetRequest<FindResultItem, Result<ItemView>>("/items/{id}"),
            () => endpoints.MapPostRequest<FindResultItem, Result<ItemView>>("/items", _ => "/items/a1"),
            () => endpoints.MapPatchCommand<MutateResultCommand, Result<ItemView>>("/items/{id}"),
        };

        foreach (var map in maps)
        {
            // when
            var act = map;

            // then
            act.Should().Throw<InvalidOperationException>().WithMessage("*Result<T>*");
        }

        var mapPlain = () => endpoints.MapGetQuery<CheckResultQuery, Result>("/items/{id}");
        mapPlain.Should().Throw<InvalidOperationException>().WithMessage("*Use the <TMessage> overload*");

        endpoints.DataSources.Should().BeEmpty();
    }

    [Fact]
    public async Task should_answer_200_for_valued_requests_queries_and_commands_on_every_verb()
    {
        // given
        await using var services = _CreateServices();
        _sender
            .Send(Arg.Any<FindItem>(), Arg.Any<CancellationToken>())
            .Returns(call => new ItemView(call.Arg<FindItem>().Id, "request"));
        _sender
            .Send(Arg.Any<FindItemQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => new ItemView(call.Arg<FindItemQuery>().Id, "query"));
        _sender
            .Send(Arg.Any<MutateItemCommand>(), Arg.Any<CancellationToken>())
            .Returns(call => new ItemView(call.Arg<MutateItemCommand>().Id, "command"));
        var cases = new (string Method, string Source, Action<IEndpointRouteBuilder> Map)[]
        {
            (HttpMethods.Delete, "request", static e => e.MapDeleteRequest<FindItem, ItemView>("/items/{id}")),
            (HttpMethods.Put, "request", static e => e.MapPutRequest<FindItem, ItemView>("/items/{id}")),
            (HttpMethods.Patch, "request", static e => e.MapPatchRequest<FindItem, ItemView>("/items/{id}")),
            (HttpMethods.Get, "query", static e => e.MapGetQuery<FindItemQuery, ItemView>("/items/{id}")),
            (HttpMethods.Post, "query", static e => e.MapPostQuery<FindItemQuery, ItemView>("/items/{id}")),
            (HttpMethods.Delete, "command", static e => e.MapDeleteCommand<MutateItemCommand, ItemView>("/items/{id}")),
            (HttpMethods.Post, "command", static e => e.MapPostCommand<MutateItemCommand, ItemView>("/items/{id}")),
            (HttpMethods.Put, "command", static e => e.MapPutCommand<MutateItemCommand, ItemView>("/items/{id}")),
            (HttpMethods.Patch, "command", static e => e.MapPatchCommand<MutateItemCommand, ItemView>("/items/{id}")),
        };

        foreach (var (method, source, map) in cases)
        {
            var endpoints = new TestEndpointRouteBuilder(services);
            map(endpoints);
            var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"id":"a1","name":"Pen"}""");
            httpContext.Request.Method = method;
            httpContext.Request.RouteValues["id"] = "a1";
            httpContext.Request.QueryString = new QueryString("?name=Pen");
            var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);

            // when
            await endpoint.RequestDelegate!(httpContext);

            // then
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK, method);
            var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
            body.GetProperty("id").GetString().Should().Be("a1", method);
            body.GetProperty("name").GetString().Should().Be(source, method);
            endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Should().Equal(method);
        }
    }

    [Fact]
    public async Task should_map_plain_and_api_result_requests_through_the_same_method_name()
    {
        // given
        await using var services = _CreateServices();
        _sender.Send(Arg.Any<FindItem>(), Arg.Any<CancellationToken>()).Returns(new ItemView("plain", "Pen"));
        _sender
            .Send(Arg.Any<FindResultItem>(), Arg.Any<CancellationToken>())
            .Returns(Result<ItemView>.Failure(Error.NotFound("item", "a1")));
        var plain = new TestEndpointRouteBuilder(services);
        var apiResult = new TestEndpointRouteBuilder(services);

        // when
        plain.MapGetRequest<FindItem, ItemView>("/items/{id}");
        apiResult.MapGetRequest<FindResultItem, ItemView>("/items/{id}");
        var plainContext = _GetContext(services);
        var apiResultContext = _GetContext(services);
        await MinimalApiTestHost.SingleEndpoint(plain).RequestDelegate!(plainContext);
        await MinimalApiTestHost.SingleEndpoint(apiResult).RequestDelegate!(apiResultContext);

        // then
        plainContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        apiResultContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        apiResultContext.Response.ContentType.Should().StartWith("application/problem+json");
    }

    [Fact]
    public async Task should_let_a_handler_exception_propagate_to_the_exception_handler()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<FindItem>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<ItemView>>(_ => throw Error.NotFound("item", "a1"));
        endpoints.MapGetRequest<FindItem, ItemView>("/items/{id}");
        var httpContext = _GetContext(services);

        // when
        var send = () => MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        await send.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public void should_reject_null_arguments()
    {
        // given
        var endpoints = new TestEndpointRouteBuilder(new ServiceCollection().BuildServiceProvider());

        // when
        var nullBuilder = () => ((IEndpointRouteBuilder)null!).MapGetRequest<FindItem, ItemView>("/items");
        var nullPattern = () => endpoints.MapPostRequest<ArchiveItem>(null!);
        var nullRequestLocation = () => endpoints.MapPostRequest<CreateItem, ItemView>("/items", null!);
        var nullCommandLocation = () => endpoints.MapPostCommand<MutateItemCommand, ItemView>("/items", null!);

        // then
        nullBuilder.Should().Throw<ArgumentNullException>();
        nullPattern.Should().Throw<ArgumentNullException>();
        nullRequestLocation.Should().Throw<ArgumentNullException>();
        nullCommandLocation.Should().Throw<ArgumentNullException>();
    }

    private static DefaultHttpContext _GetContext(IServiceProvider services)
    {
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.RouteValues["id"] = "a1";

        return httpContext;
    }

    private ServiceProvider _CreateServices()
    {
        return MinimalApiTestHost.CreateServices(services => services.AddSingleton(_sender));
    }

    public sealed record ItemView(string Id, string Name);

    public sealed record FindItem(string Id, string? Lang) : IRequest<ItemView>;

    public sealed record FindOptionalItem(string Id) : IRequest<ItemView?>;

    public sealed record FindResultItem(string Id) : IRequest<Result<ItemView>>;

    public sealed record CreateItem(string Name) : IRequest<ItemView>;

    public sealed record ArchiveItem(string Id) : IRequest;

    public sealed record FindItemQuery(string Id) : IQuery<ItemView>;

    public sealed record MutateItemCommand(string Id, string Name) : ICommand<ItemView>;

    public sealed record ArchiveItemCommand(string Id) : ICommand;

    public sealed record CheckItemQuery(string Id) : IQuery<Unit>;

    public sealed record CheckResultQuery(string Id) : IQuery<Result>;

    public sealed record MutateResultCommand(string Id) : ICommand<Result<ItemView>>;
}
