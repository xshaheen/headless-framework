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
        endpoints.MapGet<FindItem>("/items/{id}");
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
    public async Task should_bind_a_post_request_from_the_body()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>())
            .Returns(call => (Result<ItemView>)new ItemView("a1", call.Arg<CreateItem>().Name));

        // when
        endpoints.MapPost<CreateItem>("/items");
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
        endpoints.MapPost<CreateItem>("/items");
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
        endpoints
            .MapPost<CreateItem>("/items")
            .Created(
                (ItemView item) =>
                {
                    locationCalls++;
                    return $"/items/{item.Id}";
                }
            );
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
        endpoints.MapPost<CreateItem>("/items").Created((ItemView item) => $"/items/{item.Id}");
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_answer_202_with_the_value_and_a_location_only_when_one_is_given(bool withLocation)
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new ItemView("a1", "Pen"));

        // when
        _ = withLocation
            ? endpoints.MapPost<CreateItem>("/items").Accepted((ItemView item) => $"/items/{item.Id}")
            : endpoints.MapPost<CreateItem>("/items").Accepted();
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"Pen"}""");
        var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
        await endpoint.RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        httpContext.Response.Headers.Location.ToString().Should().Be(withLocation ? "/items/a1" : "");
        httpContext.Response.ContentType.Should().StartWith("application/json");
        _ = await _sender.Received(1).Send(new CreateItem("Pen"), Arg.Any<CancellationToken>());
        endpoint
            .Metadata.OfType<IProducesResponseTypeMetadata>()
            .Select(response => response.StatusCode)
            .Should()
            .Equal(StatusCodes.Status202Accepted);
    }

    [Theory]
    [InlineData("/items")]
    [InlineData("/items/{id}")]
    public async Task should_answer_202_without_a_body_for_an_accepted_request_without_a_value(string pattern)
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender.Send(Arg.Any<ArchiveItem>(), Arg.Any<CancellationToken>()).Returns(Result.Success);

        // when
        endpoints.MapPost<ArchiveItem>(pattern).Accepted();
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"id":"a1"}""");
        httpContext.Request.RouteValues["id"] = "a1";
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        httpContext.Response.ContentType.Should().BeNull();
        _ = await _sender.Received(1).Send(new ArchiveItem("a1"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_bind_an_accepted_request_from_the_route_and_answer_its_error(bool withLocation)
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        var locationCalls = 0;
        _sender
            .Send(Arg.Any<ReviewItem>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new NotFoundError("items:not_found", "No such item."));

        // when
        _ = withLocation
            ? endpoints
                .MapPost<ReviewItem>("/items/{id}")
                .Accepted(
                    (ItemView item) =>
                    {
                        locationCalls++;
                        return $"/items/{item.Id}";
                    }
                )
            : endpoints.MapPost<ReviewItem>("/items/{id}").Accepted();
        var httpContext = MinimalApiTestHost.CreatePostContext(services, "");
        httpContext.Request.RouteValues["id"] = "a1";
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        httpContext.Response.ContentType.Should().StartWith("application/problem+json");
        httpContext.Response.Headers.Location.Should().BeEmpty();
        locationCalls.Should().Be(0);
        _ = await _sender.Received(1).Send(new ReviewItem("a1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_answer_204_for_requests_without_a_value_on_every_verb()
    {
        // given
        await using var services = _CreateServices();
        _sender.Send(Arg.Any<ArchiveItem>(), Arg.Any<CancellationToken>()).Returns(Result.Success);
        var cases = new (string Method, Action<IEndpointRouteBuilder> Map)[]
        {
            (HttpMethods.Get, static e => e.MapGet<ArchiveItem>("/items/{id}")),
            (HttpMethods.Delete, static e => e.MapDelete<ArchiveItem>("/items/{id}")),
            (HttpMethods.Post, static e => e.MapPost<ArchiveItem>("/items/{id}")),
            (HttpMethods.Put, static e => e.MapPut<ArchiveItem>("/items/{id}")),
            (HttpMethods.Patch, static e => e.MapPatch<ArchiveItem>("/items/{id}")),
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
        _sender
            .Send(Arg.Any<CreateItem>(), Arg.Any<CancellationToken>())
            .Returns((Result<ItemView>)new ItemView("a1", "Pen"));
        var cases = new (string Method, Action<IEndpointRouteBuilder> Map)[]
        {
            (HttpMethods.Delete, static e => e.MapDelete<FindItem>("/items/{id}")),
            (HttpMethods.Put, static e => e.MapPut<CreateItem>("/items/{name}")),
            (HttpMethods.Patch, static e => e.MapPatch<CreateItem>("/items")),
        };

        foreach (var (method, map) in cases)
        {
            var endpoints = new TestEndpointRouteBuilder(services);
            map(endpoints);
            var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"Pen"}""");
            httpContext.Request.Method = method;
            httpContext.Request.RouteValues["id"] = "a1";
            httpContext.Request.RouteValues["name"] = "Pen";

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
            static e => e.MapPost<CreateStructItem>("/items"),
            e =>
                e.MapPost<CreateStructItem>("/items")
                    .Created(
                        (ItemView item) =>
                        {
                            locationCalls++;
                            return $"/items/{item.Id}";
                        }
                    ),
            static e => e.MapPost<ArchiveStructItem>("/items"),
            static e => e.MapPost<CreateStructItem>("/items").Accepted(),
            static e => e.MapPost<ArchiveStructItem>("/items").Accepted(),
            static e => e.MapPut<CreateStructItem>("/items"),
            static e => e.MapPut<ArchiveStructItem>("/items"),
            static e => e.MapPatch<CreateStructItem>("/items"),
            static e => e.MapPatch<ArchiveStructItem>("/items"),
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
        endpoints.MapPost<CreateStructItem>("/items");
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
            _AddRequests(collection);
            collection.AddScoped<FluentValidation.IValidator<CreateStructItem>>(_ => new CountingStructItemValidator(
                () =>
                    validatorCalls++
            ));
        });
        var cases = new Action<IEndpointRouteBuilder>[]
        {
            static e => e.MapGroup("/api").ValidateArguments().MapPost<CreateStructItem>("/items"),
            static e => e.MapPost<CreateStructItem>("/items").ValidateArguments(),
            static e => e.MapPost<CreateStructItem>("/items").Validate<CreateStructItem>(),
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
    public async Task should_let_an_error_a_handler_throws_reach_the_exception_handler()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        _sender
            .Send(Arg.Any<FindItem>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<Result<ItemView>>>(_ =>
                throw Error.NotFound("item:not_found", "The item does not exist.")
            );
        endpoints.MapGet<FindItem>("/items/{id}");
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.RouteValues["id"] = "a1";

        // when
        var send = () => MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        await send.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task should_name_the_request_when_it_has_no_handler()
    {
        // given one host without any handler and one without the handler of this request
        await using var none = MinimalApiTestHost.CreateServices();
        await using var others = _CreateServices();

        foreach (var services in new[] { none, others })
        {
            // when
            var map = () => new TestEndpointRouteBuilder(services).MapGet<UnhandledItem>("/items/{id}");

            // then
            map.Should()
                .ThrowExactly<InvalidOperationException>()
                .WithMessage($"*'{typeof(UnhandledItem)}'*AddModule<TModule>()*");
        }
    }

    [Fact]
    public async Task should_refuse_a_request_that_has_handlers_for_two_responses()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices(static services =>
        {
            services.AddUnusedHandler<TwoAnswersItem, Result>();
            services.AddUnusedHandler<TwoAnswersItem, Result<ItemView>>();
        });

        // when
        var map = () => new TestEndpointRouteBuilder(services).MapGet<TwoAnswersItem>("/items/{id}");

        // then
        map.Should().ThrowExactly<InvalidOperationException>().WithMessage("*handlers for two responses*");
    }

    [Fact]
    public void should_refuse_a_location_built_from_a_type_the_handler_does_not_return()
    {
        // given
        using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);

        // when
        var wrongType = () => endpoints.MapPost<CreateItem>("/items").Created((string id) => id);
        var wrongAccepted = () => endpoints.MapPost<CreateItem>("/items").Accepted((string id) => id);
        var noValue = () => endpoints.MapPost<ArchiveItem>("/items").Created((ItemView item) => item.Id);
        var noAcceptedValue = () => endpoints.MapPost<ArchiveItem>("/items").Accepted((ItemView item) => item.Id);

        // then
        wrongType.Should().ThrowExactly<InvalidOperationException>().WithMessage("*CreateItem*String*ItemView*");
        wrongAccepted.Should().ThrowExactly<InvalidOperationException>().WithMessage("*CreateItem*String*ItemView*");
        noValue.Should().ThrowExactly<InvalidOperationException>().WithMessage("*ArchiveItem*returns no value*");
        noAcceptedValue
            .Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage("*ArchiveItem*returns no value*");
    }

    [Fact]
    public void should_refuse_a_success_status_on_an_endpoint_that_maps_no_request()
    {
        // given
        using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);

        // when
        var created = () => endpoints.MapPost("/items", static () => "a1").Created((string id) => id);
        var accepted = () => endpoints.MapPost("/items", static () => "a1").Accepted();
        var enveloped = () => endpoints.MapPost("/items", static () => "a1").WithDataEnvelope();

        // then
        created.Should().ThrowExactly<InvalidOperationException>().WithMessage("*ToCreatedHttpResult*");
        accepted.Should().ThrowExactly<InvalidOperationException>().WithMessage("*ToAcceptedHttpResult*");
        enveloped.Should().ThrowExactly<InvalidOperationException>().WithMessage("*DataEnvelope<T>*");
    }

    [Fact]
    public async Task should_answer_202_on_every_verb_that_writes()
    {
        // given
        await using var services = _CreateServices();
        _sender.Send(Arg.Any<ArchiveItem>(), Arg.Any<CancellationToken>()).Returns(Result.Success);
        var cases = new Func<IEndpointRouteBuilder, RouteHandlerBuilder>[]
        {
            static e => e.MapPost<ArchiveItem>("/items/{id}"),
            static e => e.MapPut<ArchiveItem>("/items/{id}"),
            static e => e.MapPatch<ArchiveItem>("/items/{id}"),
            static e => e.MapDelete<ArchiveItem>("/items/{id}"),
        };

        foreach (var map in cases)
        {
            var endpoints = new TestEndpointRouteBuilder(services);
            map(endpoints).WithTags("Items").Accepted();
            var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
            var httpContext = MinimalApiTestHost.CreatePostContext(services, "");
            httpContext.Request.Method = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods[0];
            httpContext.Request.RouteValues["id"] = "a1";

            // when
            await endpoint.RequestDelegate!(httpContext);

            // then
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted, httpContext.Request.Method);
            endpoint
                .Metadata.OfType<IProducesResponseTypeMetadata>()
                .Select(response => response.StatusCode)
                .Should()
                .Equal(StatusCodes.Status202Accepted);
        }
    }

    [Fact]
    public void should_reject_null_arguments()
    {
        // given
        using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);

        // when
        var nullBuilder = () => ((IEndpointRouteBuilder)null!).MapGet<FindItem>("/items");
        var nullPattern = () => endpoints.MapPost<ArchiveItem>(null!);
        var nullLocation = () => endpoints.MapPost<CreateItem>("/items").Created<ItemView>(null!);
        var nullAcceptedLocation = () => endpoints.MapPost<CreateItem>("/items").Accepted<ItemView>(null!);

        // then
        nullBuilder.Should().Throw<ArgumentNullException>();
        nullPattern.Should().Throw<ArgumentNullException>();
        nullLocation.Should().Throw<ArgumentNullException>();
        nullAcceptedLocation.Should().Throw<ArgumentNullException>();
    }

    private ServiceProvider _CreateServices()
    {
        return MinimalApiTestHost.CreateServices(_AddRequests);
    }

    private void _AddRequests(IServiceCollection services)
    {
        services.AddSingleton(_sender);
        services.AddUnusedHandler<FindItem, Result<ItemView>>();
        services.AddUnusedHandler<CreateItem, Result<ItemView>>();
        services.AddUnusedHandler<ReviewItem, Result<ItemView>>();
        services.AddUnusedHandler<ArchiveItem, Result>();
        services.AddUnusedHandler<CreateStructItem, Result<ItemView>>();
        services.AddUnusedHandler<ArchiveStructItem, Result>();
    }

    public sealed record ItemView(string Id, string Name);

    public sealed record FindItem(string Id, string? Lang) : IRequest<Result<ItemView>>;

    public sealed record CreateItem(string Name) : IRequest<Result<ItemView>>;

    public sealed record ReviewItem(string Id) : IRequest<Result<ItemView>>;

    public sealed record ArchiveItem(string Id) : IRequest;

    public sealed record UnhandledItem(string Id) : IRequest;

    public sealed record TwoAnswersItem(string Id) : IRequest, IRequest<Result<ItemView>>;

    public readonly record struct CreateStructItem(string Name) : IRequest<Result<ItemView>>;

    public readonly record struct ArchiveStructItem(string Id) : IRequest;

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
