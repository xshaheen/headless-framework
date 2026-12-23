// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Tests.Filters;

public sealed class RunToCompletionEndpointFilterTests : TestBase
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task should_keep_the_handler_token_alive_only_on_an_endpoint_that_runs_to_completion(
        bool runToCompletion,
        bool expectedCancelled
    )
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        using var client = new CancellationTokenSource();
        var endpoints = new TestEndpointRouteBuilder(services);
        bool? tokenCancelled = null;
        bool? requestCancelled = null;
        var route = endpoints.MapPost(
            "/orders/{id}",
            async (string id, HttpContext context, CancellationToken cancellationToken) =>
            {
                await client.CancelAsync();
                tokenCancelled = cancellationToken.IsCancellationRequested;
                requestCancelled = context.RequestAborted.IsCancellationRequested;

                return TypedResults.Ok(id);
            }
        );

        if (runToCompletion)
        {
            route.RunToCompletion();
        }

        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.RouteValues["id"] = "a1";
        httpContext.RequestAborted = client.Token;

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        tokenCancelled.Should().Be(expectedCancelled);
        requestCancelled.Should().Be(expectedCancelled);
    }

    [Fact]
    public async Task should_detach_a_handler_without_a_token_through_its_group()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        using var client = new CancellationTokenSource();
        var endpoints = new TestEndpointRouteBuilder(services);
        bool? requestCancelled = null;
        endpoints
            .MapGroup("/orders")
            .RunToCompletion()
            .MapPost("/", async (HttpContext context) =>
            {
                await client.CancelAsync();
                requestCancelled = context.RequestAborted.IsCancellationRequested;
            });
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.RequestAborted = client.Token;

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        requestCancelled.Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_to_build_an_endpoint_whose_token_is_inside_an_as_parameters_type()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints.MapPost("/orders/{id}", ([AsParameters] SubmitOrder order) => order.Id).RunToCompletion();

        // when
        var build = () => MinimalApiTestHost.SingleEndpoint(endpoints);

        // then
        build.Should().Throw<InvalidOperationException>().WithMessage("*/orders/{id}*'SubmitOrder.Aborted'*");
    }

    [Fact]
    public void should_reject_a_null_builder()
    {
        // when
        var act = () => ((RouteGroupBuilder)null!).RunToCompletion();

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    private sealed record SubmitOrder(string Id, CancellationToken Aborted);
}
