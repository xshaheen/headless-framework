// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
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

public sealed class HeadlessRequestEndpointRouteBuilderExtensionsTests : TestBase
{
    private readonly ISender _sender = Substitute.For<ISender>();

    [Fact]
    public async Task should_bind_a_get_request_from_route_and_query_values()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<FindItem>(), Arg.Any<CancellationToken>())
            .Returns(call => (Result<ItemView>)new ItemView(call.Arg<FindItem>().Id, call.Arg<FindItem>().Lang));

        // when
        endpoints.MapGetRequest<FindItem, ItemView>("/items/{id}");
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.RouteValues["id"] = "a1";
        httpContext.Request.QueryString = new QueryString("?lang=ar");
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("id").GetString().Should().Be("a1");
        body.GetProperty("name").GetString().Should().Be("ar");
    }

    [Fact]
    public async Task should_bind_a_post_request_from_the_body()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>())
            .Returns(call => (Result<ItemView>)new ItemView("a1", call.Arg<CreateItem>().Name));

        // when
        endpoints.MapPostRequest<CreateItem, ItemView>("/items");
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"Pen"}""");
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("name").GetString().Should().Be("Pen");
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    public async Task should_answer_400_problem_for_an_empty_body_without_sending(string body)
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);

        // when
        endpoints.MapPostRequest<CreateItem, ItemView>("/items");
        var httpContext = MinimalApiTestHost.CreatePostContext(services, body);
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        httpContext.Response.ContentType.Should().StartWith("application/problem+json");
        _ = await _sender.DidNotReceiveWithAnyArgs().Send(default(CreateItem)!, AbortToken);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    public async Task should_answer_400_problem_for_an_empty_body_on_a_created_post_without_sending(string body)
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        var locationCalls = 0;

        // when
        endpoints.MapPostRequest<CreateItem, ItemView>("/items", item =>
        {
            locationCalls++;
            return $"/items/{item.Id}";
        });
        var httpContext = MinimalApiTestHost.CreatePostContext(services, body);
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        httpContext.Response.ContentType.Should().StartWith("application/problem+json");
        httpContext.Response.Headers.Location.Should().BeEmpty();
        locationCalls.Should().Be(0);
        _ = await _sender.DidNotReceiveWithAnyArgs().Send(default(CreateItem)!, AbortToken);
    }

    [Fact]
    public async Task should_answer_201_with_location_for_a_created_post()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new ItemView("a1", "Pen"));

        // when
        endpoints.MapPostRequest<CreateItem, ItemView>("/items", item => $"/items/{item.Id}");
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"Pen"}""");
        var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
        await endpoint.RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
        httpContext.Response.Headers.Location.ToString().Should().Be("/items/a1");
        endpoint
            .Metadata.OfType<IProducesResponseTypeMetadata>()
            .Should()
            .Contain(response => response.StatusCode == StatusCodes.Status201Created);
    }

    [Fact]
    public async Task should_answer_204_for_requests_without_a_value_on_every_verb()
    {
        // given
        await using var services = _CreateServices();
        _sender.Send(Arg.Any<ArchiveItem>(), Arg.Any<CancellationToken>()).Returns(Result.Success);
        var cases = new (string Method, Action<IEndpointRouteBuilder> Map)[]
        {
            (HttpMethods.Get, static e => e.MapGetRequest<ArchiveItem>("/items/{id}")),
            (HttpMethods.Delete, static e => e.MapDeleteRequest<ArchiveItem>("/items/{id}")),
            (HttpMethods.Post, static e => e.MapPostRequest<ArchiveItem>("/items/{id}")),
            (HttpMethods.Put, static e => e.MapPutRequest<ArchiveItem>("/items/{id}")),
            (HttpMethods.Patch, static e => e.MapPatchRequest<ArchiveItem>("/items/{id}")),
        };

        foreach (var (method, map) in cases)
        {
            var endpoints = new TestEndpointRouteBuilder(services);
            map(endpoints);
            var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"id":"a1"}""");
            httpContext.Request.Method = method;
            httpContext.Request.RouteValues["id"] = "a1";

            // when
            var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
            await endpoint.RequestDelegate!(httpContext);

            // then
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status204NoContent, method);
            endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Should().Equal(method);
        }
    }

    [Fact]
    public async Task should_answer_200_for_valued_requests_on_every_verb()
    {
        // given
        await using var services = _CreateServices();
        _sender
            .Send(Arg.Any<FindItem>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new ItemView("a1", "Pen"));
        var cases = new (string Method, Action<IEndpointRouteBuilder> Map)[]
        {
            (HttpMethods.Delete, static e => e.MapDeleteRequest<FindItem, ItemView>("/items/{id}")),
            (HttpMethods.Put, static e => e.MapPutRequest<FindItem, ItemView>("/items/{id}")),
            (HttpMethods.Patch, static e => e.MapPatchRequest<FindItem, ItemView>("/items/{id}")),
        };

        foreach (var (method, map) in cases)
        {
            var endpoints = new TestEndpointRouteBuilder(services);
            map(endpoints);
            var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"id":"a1","lang":"en"}""");
            httpContext.Request.Method = method;
            httpContext.Request.RouteValues["id"] = "a1";

            // when
            var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
            await endpoint.RequestDelegate!(httpContext);

            // then
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK, method);
            endpoint
                .Metadata.OfType<IProducesResponseTypeMetadata>()
                .Select(response => response.StatusCode)
                .Should()
                .Equal([200], method);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    public async Task should_answer_400_problem_for_an_empty_body_on_a_value_type_request_without_sending(string body)
    {
        // given
        await using var services = _CreateServices();
        var locationCalls = 0;
        var cases = new Action<IEndpointRouteBuilder>[]
        {
            static e => e.MapPostRequest<CreateStructItem, ItemView>("/items"),
            e => e.MapPostRequest<CreateStructItem, ItemView>("/items", item =>
                {
                    locationCalls++;
                    return $"/items/{item.Id}";
                }),
            static e => e.MapPostRequest<ArchiveStructItem>("/items"),
            static e => e.MapPutRequest<CreateStructItem, ItemView>("/items"),
            static e => e.MapPutRequest<ArchiveStructItem>("/items"),
            static e => e.MapPatchRequest<CreateStructItem, ItemView>("/items"),
            static e => e.MapPatchRequest<ArchiveStructItem>("/items"),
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
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
            httpContext.Response.ContentType.Should().StartWith("application/problem+json");
        }

        locationCalls.Should().Be(0);
        _ = await _sender.DidNotReceiveWithAnyArgs().Send(default(CreateStructItem), AbortToken);
        _ = await _sender.DidNotReceiveWithAnyArgs().Send(default(ArchiveStructItem), AbortToken);
    }

    [Fact]
    public async Task should_bind_a_post_value_type_request_from_the_body()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<CreateStructItem>(), Arg.Any<CancellationToken>())
            .Returns(call => (Result<ItemView>)new ItemView("a1", call.Arg<CreateStructItem>().Name));

        // when
        endpoints.MapPostRequest<CreateStructItem, ItemView>("/items");
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"Pen"}""");
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("name").GetString().Should().Be("Pen");
    }

    [Fact]
    public async Task should_answer_400_problem_for_an_empty_body_on_a_validated_value_type_request_without_running_validators()
    {
        // given
        var validatorCalls = 0;
        await using var services = MinimalApiTestHost.CreateServices(collection =>
        {
            collection.AddSingleton(_sender);
            collection.AddScoped<FluentValidation.IValidator<CreateStructItem>>(_ => new CountingStructItemValidator(
                () =>
                    validatorCalls++
            ));
        });
        var cases = new Action<IEndpointRouteBuilder>[]
        {
            static e => e.MapGroup("/api").ValidateArguments().MapPostRequest<CreateStructItem, ItemView>("/items"),
            static e => e.MapPostRequest<CreateStructItem, ItemView>("/items").ValidateArguments(),
            static e => e.MapPostRequest<CreateStructItem, ItemView>("/items").Validate<CreateStructItem>(),
        };

        foreach (var map in cases)
        {
            var endpoints = new TestEndpointRouteBuilder(services);
            map(endpoints);
            var httpContext = MinimalApiTestHost.CreatePostContext(services, "");

            // when
            await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

            // then
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
            httpContext.Response.ContentType.Should().StartWith("application/problem+json");
        }

        validatorCalls.Should().Be(0);
        _ = await _sender.DidNotReceiveWithAnyArgs().Send(default(CreateStructItem), AbortToken);
    }

    [Fact]
    public void should_reject_null_arguments()
    {
        // given
        var endpoints = new TestEndpointRouteBuilder(new ServiceCollection().BuildServiceProvider());

        // when
        var nullBuilder = () => ((IEndpointRouteBuilder)null!).MapGetRequest<FindItem, ItemView>("/items");
        var nullPattern = () => endpoints.MapPostRequest<ArchiveItem>(null!);
        var nullLocation = () => endpoints.MapPostRequest<CreateItem, ItemView>("/items", null!);

        // then
        nullBuilder.Should().Throw<ArgumentNullException>();
        nullPattern.Should().Throw<ArgumentNullException>();
        nullLocation.Should().Throw<ArgumentNullException>();
    }

    private ServiceProvider _CreateServices()
    {
        return MinimalApiTestHost.CreateServices(services => services.AddSingleton(_sender));
    }

    public sealed record ItemView(string Id, string Name);

    public sealed record FindItem(string Id, string? Lang) : IRequest<Result<ItemView>>;

    public sealed record CreateItem(string Name) : IRequest<Result<ItemView>>;

    public sealed record ArchiveItem(string Id) : IRequest<Result>;

    public readonly record struct CreateStructItem(string Name) : IRequest<Result<ItemView>>;

    public readonly record struct ArchiveStructItem(string Id) : IRequest<Result>;

    private sealed class CountingStructItemValidator : FluentValidation.AbstractValidator<CreateStructItem>
    {
        public CountingStructItemValidator(Action onValidate)
        {
            RuleFor(x => x.Name)
                .Must(name =>
                {
                    onValidate();
                    return !string.IsNullOrWhiteSpace(name);
                });
        }
    }
}
