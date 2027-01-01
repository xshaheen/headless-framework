// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Dispatch;

public sealed class DataEnvelopeTests : TestBase
{
    private readonly ISender _sender = Substitute.For<ISender>();

    [Theory]
    [InlineData("200", 200, "")]
    [InlineData("201", 201, "/items/a1")]
    [InlineData("202", 202, "")]
    [InlineData("202 with a location", 202, "/items/a1")]
    public async Task should_answer_the_value_in_data_for_every_success_status_of_an_outer_group(
        string answer,
        int status,
        string location
    )
    {
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new ItemView("a1", "Pen"));

        var group = endpoints.MapGroup("");
        var builder = group.MapGroup("").MapPost<CreateItem>("/items");
        _ = answer switch
        {
            "200" => builder,
            "201" => builder.Created<ItemView>(_Location),
            "202" => builder.Accepted(),
            _ => builder.Accepted<ItemView>(_Location),
        };
        group.WithDataEnvelope();
        var (httpContext, endpoint) = await _SendAsync(services, endpoints);

        httpContext.Response.StatusCode.Should().Be(status);
        httpContext.Response.Headers.Location.ToString().Should().Be(location);
        (await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken))
            .GetRawText()
            .Should()
            .Be("""{"data":{"id":"a1","name":"Pen"}}""");
        var documented = endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Should().ContainSingle().Which;
        documented.StatusCode.Should().Be(status);
        documented.Type.Should().Be<DataEnvelope<ItemView>>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_answer_the_value_in_data_for_one_endpoint_in_any_order_with_created(bool createdFirst)
    {
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new ItemView("a1", "Pen"));

        var builder = endpoints.MapPost<CreateItem>("/items");
        _ = createdFirst
            ? builder.Created<ItemView>(_Location).WithDataEnvelope()
            : builder.WithDataEnvelope().Created<ItemView>(_Location);
        var (httpContext, _) = await _SendAsync(services, endpoints);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
        httpContext.Response.Headers.Location.ToString().Should().Be("/items/a1");
        (await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken))
            .TryGetProperty("data", out _)
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task should_answer_an_error_as_its_problem()
    {
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new NotFoundError("items:not_found", "No such item."));

        endpoints.MapGroup("").WithDataEnvelope().MapPost<CreateItem>("/items").Created<ItemView>(_Location);
        var (httpContext, _) = await _SendAsync(services, endpoints);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        httpContext.Response.ContentType.Should().StartWith("application/problem+json");
        httpContext.Response.Headers.Location.Should().BeEmpty();
    }

    [Fact]
    public async Task should_answer_a_request_without_a_value_without_a_body()
    {
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender.Send(Arg.Any<ArchiveItem>(), Arg.Any<CancellationToken>()).Returns(Result.Success);

        endpoints.MapGroup("").WithDataEnvelope().MapPost<ArchiveItem>("/items");
        var (httpContext, _) = await _SendAsync(services, endpoints);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        httpContext.Response.Body.Length.Should().Be(0);
    }

    [Fact]
    public void should_put_a_list_in_data_and_leave_a_page_or_an_envelope_as_it_is()
    {
        _DocumentedType<IReadOnlyList<ItemView>>().Should().Be<DataEnvelope<IReadOnlyList<ItemView>>>();
        _DocumentedType<DataEnvelope<ItemView>>().Should().Be<DataEnvelope<ItemView>>();
        _DocumentedType<ValueEnvelope<ItemView>>().Should().Be<ValueEnvelope<ItemView>>();
        _DocumentedType<OperationsDataEnvelope<ItemView>>().Should().Be<OperationsDataEnvelope<ItemView>>();
        _DocumentedType<OperationsCollectionEnvelope<ItemView>>().Should().Be<OperationsCollectionEnvelope<ItemView>>();
        _DocumentedType<CollectionEnvelope<ItemView>>().Should().Be<CollectionEnvelope<ItemView>>();
        _DocumentedType<IndexPage<ItemView>>().Should().Be<IndexPage<ItemView>>();
        _DocumentedType<ContinuationPage<ItemView>>().Should().Be<ContinuationPage<ItemView>>();
        _DocumentedType<IdEnvelope>().Should().Be<IdEnvelope>();
        _DocumentedType<MessageEnvelope>().Should().Be<MessageEnvelope>();
        _DocumentedType<IdMessageEnvelope>().Should().Be<IdMessageEnvelope>();
    }

    [Fact]
    public async Task should_leave_a_handler_of_your_own_and_the_routes_outside_the_group_as_they_are()
    {
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);

        endpoints.MapPost<CreateItem>("/outside");
        endpoints
            .MapGroup("")
            .WithDataEnvelope()
            .MapPost("/inside", static () => TypedResults.Ok(new ItemView("a1", "Pen")));

        endpoints
            .DataSources.SelectMany(static source => source.Endpoints)
            .Select(static endpoint => endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Single().Type)
            .Should()
            .Equal(typeof(ItemView), typeof(ItemView));
    }

    private Type? _DocumentedType<T>()
        where T : notnull
    {
        using var services = MinimalApiTestHost.CreateServices(s =>
            s.AddSingleton(_sender).AddUnusedHandler<Ask<T>, Result<T>>()
        );
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints.MapGroup("").WithDataEnvelope().MapGet<Ask<T>>("/ask");

        return MinimalApiTestHost
            .SingleEndpoint(endpoints)
            .Metadata.OfType<IProducesResponseTypeMetadata>()
            .Single()
            .Type;
    }

    private static string _Location(ItemView item) => $"/items/{item.Id}";

    private static async Task<(HttpContext Context, RouteEndpoint Endpoint)> _SendAsync(
        IServiceProvider services,
        IEndpointRouteBuilder endpoints
    )
    {
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"Pen"}""");
        var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
        await endpoint.RequestDelegate!(httpContext);

        return (httpContext, endpoint);
    }

    private ServiceProvider _CreateServices()
    {
        return MinimalApiTestHost.CreateServices(services =>
        {
            services.AddSingleton(_sender);
            services.AddUnusedHandler<CreateItem, Result<ItemView>>();
            services.AddUnusedHandler<ArchiveItem, Result>();
        });
    }

    public sealed record ItemView(string Id, string Name);

    public sealed record CreateItem(string Name) : IRequest<Result<ItemView>>;

    public sealed record ArchiveItem(string? Name) : IRequest;

    public sealed record Ask<T> : IRequest<Result<T>>
        where T : notnull;
}
