// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Tests.Dispatch;

public sealed class HeadlessSenderExtensionsTests : TestBase
{
    [Fact]
    public async Task should_return_200_with_the_handler_value()
    {
        // given
        var sender = Substitute.For<ISender>();
        var request = new GetItem("a1");
        sender.Send(request, AbortToken).Returns(ApiResult<ItemView>.Ok(new ItemView("a1", "Pen")));

        // when
        var result = await sender.DispatchAsync(request, AbortToken);

        // then
        ((IStatusCodeHttpResult)result)
            .StatusCode.Should()
            .Be(StatusCodes.Status200OK);
        ((IValueHttpResult)result).Value.Should().Be(new ItemView("a1", "Pen"));
    }

    [Fact]
    public async Task should_return_the_error_status_when_the_handler_fails()
    {
        // given
        var sender = Substitute.For<ISender>();
        var request = new GetItem("a1");
        sender
            .Send(request, AbortToken)
            .Returns(ApiResult<ItemView>.Fail(new NotFoundError { Entity = "Item", Key = "a1" }));

        // when
        var result = await sender.DispatchAsync(request, AbortToken);

        // then
        ((IStatusCodeHttpResult)result)
            .StatusCode.Should()
            .Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task should_return_204_for_a_unit_request()
    {
        // given
        var sender = Substitute.For<ISender>();
        var request = new ArchiveItem("a1");
        sender.Send(request, AbortToken).Returns(ApiResult.Ok());

        // when
        var result = await sender.DispatchAsync(request, AbortToken);

        // then
        ((IStatusCodeHttpResult)result)
            .StatusCode.Should()
            .Be(StatusCodes.Status204NoContent);
    }

    [Fact]
    public async Task should_return_201_with_location_for_a_created_request()
    {
        // given
        var sender = Substitute.For<ISender>();
        var request = new CreateItem("Pen");
        sender.Send(request, AbortToken).Returns(ApiResult<ItemView>.Ok(new ItemView("a1", "Pen")));

        // when
        var result = await sender.DispatchCreatedAsync(request, item => $"/items/{item.Id}", AbortToken);

        // then
        ((IStatusCodeHttpResult)result)
            .StatusCode.Should()
            .Be(StatusCodes.Status201Created);
        result.Location.Should().Be("/items/a1");
    }

    [Fact]
    public async Task should_return_202_with_the_handler_value_for_an_accepted_request()
    {
        // given
        var sender = Substitute.For<ISender>();
        var request = new CreateItem("Pen");
        sender.Send(request, AbortToken).Returns(ApiResult<ItemView>.Ok(new ItemView("j1", "Pen")));

        // when
        var bare = await sender.DispatchAcceptedAsync(request, AbortToken);
        var located = await sender.DispatchAcceptedAsync(request, item => $"/jobs/{item.Id}", AbortToken);

        // then
        ((IStatusCodeHttpResult)bare)
            .StatusCode.Should()
            .Be(StatusCodes.Status202Accepted);
        ((IValueHttpResult)bare).Value.Should().Be(new ItemView("j1", "Pen"));
        bare.Location.Should().BeNull();
        ((IStatusCodeHttpResult)located).StatusCode.Should().Be(StatusCodes.Status202Accepted);
        located.Location.Should().Be("/jobs/j1");
    }

    [Fact]
    public async Task should_return_a_bodyless_202_for_an_accepted_unit_request()
    {
        // given
        var sender = Substitute.For<ISender>();
        var request = new ArchiveItem("a1");
        sender.Send(request, AbortToken).Returns(ApiResult.Ok());

        // when
        var bare = await sender.DispatchAcceptedAsync(request, AbortToken);
        var located = await sender.DispatchAcceptedAsync(request, "/jobs/archive-a1", AbortToken);

        // then
        ((IStatusCodeHttpResult)bare)
            .StatusCode.Should()
            .Be(StatusCodes.Status202Accepted);
        bare.Location.Should().BeNull();
        ((IStatusCodeHttpResult)located).StatusCode.Should().Be(StatusCodes.Status202Accepted);
        located.Location.Should().Be("/jobs/archive-a1");
    }

    [Fact]
    public async Task should_answer_400_without_sending_when_an_accepted_request_is_null()
    {
        // given
        var sender = Substitute.For<ISender>();

        // when
        var valued = await sender.DispatchAcceptedAsync((CreateItem?)null, AbortToken);
        var located = await sender.DispatchAcceptedAsync((CreateItem?)null, item => item.Id, AbortToken);
        var unit = await sender.DispatchAcceptedAsync((ArchiveItem?)null, "/jobs/x", AbortToken);

        // then
        ((IStatusCodeHttpResult)valued)
            .StatusCode.Should()
            .Be(StatusCodes.Status400BadRequest);
        ((IStatusCodeHttpResult)located).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        located.Location.Should().BeNull();
        ((IStatusCodeHttpResult)unit).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        unit.Location.Should().BeNull();
        await sender.DidNotReceiveWithAnyArgs().Send(default(CreateItem)!, AbortToken);
    }

    [Fact]
    public async Task should_reject_null_sender_and_location_for_accepted()
    {
        // given
        var sender = Substitute.For<ISender>();

        // when
        var nullSender = async () => await ((ISender)null!).DispatchAcceptedAsync(new ArchiveItem("a1"), AbortToken);
        var nullLocation = async () =>
            await sender.DispatchAcceptedAsync(new CreateItem("Pen"), (Func<ItemView, string>)null!, AbortToken);
        var nullUnitLocation = async () =>
            await sender.DispatchAcceptedAsync(new ArchiveItem("a1"), (string)null!, AbortToken);

        // then
        await nullSender.Should().ThrowAsync<ArgumentNullException>();
        await nullLocation.Should().ThrowAsync<ArgumentNullException>();
        await nullUnitLocation.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_answer_400_without_sending_when_the_request_is_null()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var sender = Substitute.For<ISender>();

        // when
        var valued = await sender.DispatchAsync((GetItem?)null, AbortToken);
        var unit = await sender.DispatchAsync((ArchiveItem?)null, AbortToken);
        var created = await sender.DispatchCreatedAsync((CreateItem?)null, item => item.Id, AbortToken);
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        await valued.ExecuteAsync(httpContext);

        // then
        ((IStatusCodeHttpResult)valued)
            .StatusCode.Should()
            .Be(StatusCodes.Status400BadRequest);
        ((IStatusCodeHttpResult)unit).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ((IStatusCodeHttpResult)created).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        await sender.DidNotReceiveWithAnyArgs().Send(default(GetItem)!, AbortToken);
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task should_write_400_problem_for_null_unit_and_created_requests()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var sender = Substitute.For<ISender>();
        var unitContext = MinimalApiTestHost.CreateHttpContext(services);
        var createdContext = MinimalApiTestHost.CreateHttpContext(services);

        // when
        await (await sender.DispatchAsync((ArchiveItem?)null, AbortToken)).ExecuteAsync(unitContext);
        await (await sender.DispatchCreatedAsync((CreateItem?)null, item => item.Id, AbortToken)).ExecuteAsync(
            createdContext
        );

        // then
        unitContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        createdContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        createdContext.Response.Headers.Location.Should().BeEmpty();
    }

    [Fact]
    public void should_describe_the_malformed_request_sentinel_with_the_bad_request_code()
    {
        // then
        MalformedRequestError.Instance.Code.Should().Be("g:bad_request");
        MalformedRequestError.Instance.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task should_reject_null_sender_and_location()
    {
        // given
        var sender = Substitute.For<ISender>();

        // when
        var nullSender = async () => await ((ISender)null!).DispatchAsync(new GetItem("a1"), AbortToken);
        var nullLocation = async () => await sender.DispatchCreatedAsync(new CreateItem("Pen"), null!, AbortToken);

        // then
        await nullSender.Should().ThrowAsync<ArgumentNullException>();
        await nullLocation.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public void should_publish_openapi_metadata_through_the_dispatch_return_type()
    {
        // given
        var builder = new RouteEndpointBuilder(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/items/{id}"),
            order: 0
        );

        // when
        _ = RequestDelegateFactory.Create(
            (Func<ValueTask<ApiResultHttpResult<ItemView>>>)_DispatchEndpoint,
            new RequestDelegateFactoryOptions { EndpointBuilder = builder }
        );

        // then
        var responses = builder.Metadata.OfType<IProducesResponseTypeMetadata>().ToList();
        responses.Select(response => response.StatusCode).Should().Equal([200]);
        responses.Single(response => response.StatusCode == 200).Type.Should().Be<ItemView>();
    }

    [Fact]
    public async Task should_dispatch_commands_for_ok_no_content_created_and_accepted()
    {
        // given
        var sender = Substitute.For<ISender>();
        var create = new CreateItemCommand("Pen");
        var archive = new ArchiveItemCommand("a1");
        sender.Send(create, AbortToken).Returns(ApiResult<ItemView>.Ok(new ItemView("a1", "Pen")));
        sender.Send(archive, AbortToken).Returns(ApiResult.Ok());

        // when
        var ok = await sender.DispatchAsync(create, AbortToken);
        var noContent = await sender.DispatchAsync(archive, AbortToken);
        var created = await sender.DispatchCreatedAsync(create, item => $"/items/{item.Id}", AbortToken);
        var acceptedValued = await sender.DispatchAcceptedAsync(create, AbortToken);
        var acceptedValuedLocated = await sender.DispatchAcceptedAsync(create, item => $"/jobs/{item.Id}", AbortToken);
        var acceptedUnit = await sender.DispatchAcceptedAsync(archive, AbortToken);
        var acceptedUnitLocated = await sender.DispatchAcceptedAsync(archive, "/jobs/a1", AbortToken);

        // then
        ((IStatusCodeHttpResult)ok)
            .StatusCode.Should()
            .Be(StatusCodes.Status200OK);
        ((IValueHttpResult)ok).Value.Should().Be(new ItemView("a1", "Pen"));
        ((IStatusCodeHttpResult)noContent).StatusCode.Should().Be(StatusCodes.Status204NoContent);
        ((IStatusCodeHttpResult)created).StatusCode.Should().Be(StatusCodes.Status201Created);
        created.Location.Should().Be("/items/a1");
        ((IStatusCodeHttpResult)acceptedValued).StatusCode.Should().Be(StatusCodes.Status202Accepted);
        acceptedValued.Location.Should().BeNull();
        ((IStatusCodeHttpResult)acceptedValuedLocated).StatusCode.Should().Be(StatusCodes.Status202Accepted);
        acceptedValuedLocated.Location.Should().Be("/jobs/a1");
        ((IStatusCodeHttpResult)acceptedUnit).StatusCode.Should().Be(StatusCodes.Status202Accepted);
        acceptedUnit.Location.Should().BeNull();
        ((IStatusCodeHttpResult)acceptedUnitLocated).StatusCode.Should().Be(StatusCodes.Status202Accepted);
        acceptedUnitLocated.Location.Should().Be("/jobs/a1");
    }

    [Fact]
    public async Task should_answer_400_without_sending_when_a_command_is_null()
    {
        // given
        var sender = Substitute.For<ISender>();

        // when
        var ok = await sender.DispatchAsync((CreateItemCommand?)null, AbortToken);
        var noContent = await sender.DispatchAsync((ArchiveItemCommand?)null, AbortToken);
        var created = await sender.DispatchCreatedAsync((CreateItemCommand?)null, item => item.Id, AbortToken);
        var acceptedValued = await sender.DispatchAcceptedAsync((CreateItemCommand?)null, AbortToken);
        var acceptedUnit = await sender.DispatchAcceptedAsync((ArchiveItemCommand?)null, "/jobs/x", AbortToken);

        // then
        ((IStatusCodeHttpResult)ok)
            .StatusCode.Should()
            .Be(StatusCodes.Status400BadRequest);
        ((IStatusCodeHttpResult)noContent).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ((IStatusCodeHttpResult)created).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ((IStatusCodeHttpResult)acceptedValued).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ((IStatusCodeHttpResult)acceptedUnit).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        await sender.DidNotReceiveWithAnyArgs().Send(default(CreateItemCommand)!, AbortToken);
        await sender.DidNotReceiveWithAnyArgs().Send(default(ArchiveItemCommand)!, AbortToken);
    }

    [Fact]
    public async Task should_dispatch_queries_for_ok_no_content_and_null()
    {
        // given
        var sender = Substitute.For<ISender>();
        var get = new GetItemQuery("a1");
        var check = new CheckItemQuery("a1");
        sender.Send(get, AbortToken).Returns(ApiResult<ItemView>.Ok(new ItemView("a1", "Pen")));
        sender.Send(check, AbortToken).Returns(ApiResult.Ok());

        // when
        var ok = await sender.DispatchAsync(get, AbortToken);
        var noContent = await sender.DispatchAsync(check, AbortToken);
        var nullValued = await sender.DispatchAsync((GetItemQuery?)null, AbortToken);
        var nullUnit = await sender.DispatchAsync((CheckItemQuery?)null, AbortToken);

        // then
        ((IStatusCodeHttpResult)ok)
            .StatusCode.Should()
            .Be(StatusCodes.Status200OK);
        ((IValueHttpResult)ok).Value.Should().Be(new ItemView("a1", "Pen"));
        ((IStatusCodeHttpResult)noContent).StatusCode.Should().Be(StatusCodes.Status204NoContent);
        ((IStatusCodeHttpResult)nullValued).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ((IStatusCodeHttpResult)nullUnit).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private static ValueTask<ApiResultHttpResult<ItemView>> _DispatchEndpoint() => throw new NotSupportedException();

    public sealed record ItemView(string Id, string Name);

    public sealed record GetItem(string Id) : IRequest<ApiResult<ItemView>>;

    public sealed record CreateItem(string Name) : IRequest<ApiResult<ItemView>>;

    public sealed record ArchiveItem(string Id) : IRequest<ApiResult>;

    public sealed record CreateItemCommand(string Name) : ICommand<ApiResult<ItemView>>;

    public sealed record ArchiveItemCommand(string Id) : ICommand<ApiResult>;

    public sealed record GetItemQuery(string Id) : IQuery<ApiResult<ItemView>>;

    public sealed record CheckItemQuery(string Id) : IQuery<ApiResult>;
}
