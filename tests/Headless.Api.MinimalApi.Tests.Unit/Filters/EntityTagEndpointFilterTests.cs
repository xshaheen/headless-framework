// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Api.Resources;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Tests.Filters;

public sealed class EntityTagEndpointFilterTests : TestBase
{
    [Fact]
    public async Task should_return_428_when_if_match_is_missing()
    {
        var (context, _) = _CreateContext();

        var result = await new IfMatchEndpointFilter(new RequireIfMatchAttribute()).InvokeAsync(
            context,
            _UnexpectedNext
        );

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(428);
    }

    [Fact]
    public async Task should_expose_one_strong_if_match_tag_to_the_endpoint()
    {
        var (context, ifMatch) = _CreateContext("\"revision-42\"");
        var expected = new object();

        var result = await new IfMatchEndpointFilter(new RequireIfMatchAttribute()).InvokeAsync(
            context,
            _ => ValueTask.FromResult<object?>(expected)
        );

        result.Should().BeSameAs(expected);
        ifMatch.EntityTag.Should().Be(EntityTag.CreateStrong("revision-42"));
    }

    [Fact]
    public async Task should_return_400_when_configured_if_match_validator_rejects_tag()
    {
        var (context, _) = _CreateContext(
            "\"revision-42\"",
            configure: options => options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)
        );

        var result = await new IfMatchEndpointFilter(new RequireIfMatchAttribute()).InvokeAsync(
            context,
            _UnexpectedNext
        );

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(400);
        context
            .HttpContext.RequestServices.GetRequiredService<IProblemDetailsCreator>()
            .Received(1)
            .BadRequest(
                Arg.Any<string>(),
                Arg.Is<ErrorDescriptor>(descriptor => descriptor.Code == GeneralErrors.Codes.IfMatchInvalid)
            );
    }

    [Fact]
    public async Task should_accept_tag_when_configured_if_match_validator_accepts_it()
    {
        var expected = EntityTag.FromUInt32(42);
        var (context, ifMatch) = _CreateContext(
            expected.HeaderValue,
            configure: options => options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)
        );

        _ = await new IfMatchEndpointFilter(new RequireIfMatchAttribute()).InvokeAsync(
            context,
            _ => ValueTask.FromResult<object?>(new object())
        );

        ifMatch.EntityTag.Should().Be(expected);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("W/\"revision-42\"")]
    [InlineData("\"one\", \"two\"")]
    public async Task should_return_400_when_if_match_is_not_one_strong_tag(string value)
    {
        var (context, _) = _CreateContext(value);

        var result = await new IfMatchEndpointFilter(new RequireIfMatchAttribute()).InvokeAsync(
            context,
            _UnexpectedNext
        );

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task should_return_400_when_if_match_uses_multiple_header_fields()
    {
        var (context, _) = _CreateContext();
        context.HttpContext.Request.Headers.IfMatch = new StringValues(["\"one\"", "\"two\""]);

        var result = await new IfMatchEndpointFilter(new RequireIfMatchAttribute()).InvokeAsync(
            context,
            _UnexpectedNext
        );

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task should_emit_an_entity_tag_for_a_successful_typed_result()
    {
        var (context, _) = _CreateContext();
        var expected = EntityTag.FromUInt32(0x01020304);
        var result = TypedResults.Ok(new EntityTaggedResource(expected));

        _ = await new EntityTagResponseEndpointFilter().InvokeAsync(
            context,
            _ => ValueTask.FromResult<object?>(result)
        );
        await _StartResponseAsync(context.HttpContext);

        context.HttpContext.Response.Headers.ETag.ToString().Should().Be(expected.HeaderValue);
    }

    [Fact]
    public async Task should_emit_the_entity_tag_of_an_envelope_the_handler_returns_directly()
    {
        var (context, _) = _CreateContext();
        var expected = EntityTag.FromUInt32(0x01020304);
        var envelope = new DataEnvelope<EntityTaggedResource>(new EntityTaggedResource(expected));

        _ = await new EntityTagResponseEndpointFilter().InvokeAsync(
            context,
            _ => ValueTask.FromResult<object?>(envelope)
        );
        await _StartResponseAsync(context.HttpContext);

        context.HttpContext.Response.Headers.ETag.ToString().Should().Be(expected.HeaderValue);
    }

    [Fact]
    public async Task should_emit_an_entity_tag_for_a_successful_typed_result_union()
    {
        var (context, _) = _CreateContext();
        var expected = EntityTag.FromUInt32(0x01020304);
        Results<Ok<EntityTaggedResource>, NotFound> result = TypedResults.Ok(new EntityTaggedResource(expected));

        _ = await new EntityTagResponseEndpointFilter().InvokeAsync(
            context,
            _ => ValueTask.FromResult<object?>(result)
        );
        await _StartResponseAsync(context.HttpContext);

        context.HttpContext.Response.Headers.ETag.ToString().Should().Be(expected.HeaderValue);
    }

    [Fact]
    public async Task should_emit_an_entity_tag_for_a_successful_api_result()
    {
        var (context, _) = _CreateContext();
        var expected = EntityTag.FromUInt32(0x01020304);
        var result = ApiResult<EntityTaggedResource>.Ok(new EntityTaggedResource(expected)).ToHttpResult();

        _ = await new EntityTagResponseEndpointFilter().InvokeAsync(
            context,
            _ => ValueTask.FromResult<object?>(result)
        );
        await _StartResponseAsync(context.HttpContext);

        context.HttpContext.Response.Headers.ETag.ToString().Should().Be(expected.HeaderValue);
    }

    [Fact]
    public async Task should_not_replace_an_entity_tag_set_by_the_endpoint()
    {
        var (context, _) = _CreateContext();
        context.HttpContext.Response.Headers.ETag = "\"explicit\"";
        var result = TypedResults.Ok(new EntityTaggedResource(EntityTag.CreateStrong("automatic")));

        _ = await new EntityTagResponseEndpointFilter().InvokeAsync(
            context,
            _ => ValueTask.FromResult<object?>(result)
        );
        await _StartResponseAsync(context.HttpContext);

        context.HttpContext.Response.Headers.ETag.ToString().Should().Be("\"explicit\"");
    }

    [Fact]
    public async Task should_not_emit_an_entity_tag_for_a_failed_response()
    {
        var (context, _) = _CreateContext();
        context.HttpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
        var result = new EntityTaggedResource(EntityTag.CreateStrong("revision-42"));

        _ = await new EntityTagResponseEndpointFilter().InvokeAsync(
            context,
            _ => ValueTask.FromResult<object?>(result)
        );
        await _StartResponseAsync(context.HttpContext);

        context.HttpContext.Response.Headers.Should().NotContainKey("ETag");
    }

    [Fact]
    public async Task should_add_if_match_metadata_to_the_endpoint()
    {
        await using var app = WebApplication.Create();

        app.MapPut("/orders/{id}", (string id) => TypedResults.Ok(id)).RequireIfMatch();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints);
        endpoints.Should().ContainSingle().Which.Metadata.GetMetadata<RequireIfMatchAttribute>().Should().NotBeNull();
    }

    // Each RequireIfMatch(...) call adds a filter built with its own requirement; every filter must enforce the last
    // one, which is also the one the OpenAPI document shows.
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public async Task should_enforce_the_last_requirement_when_the_endpoint_calls_require_if_match_twice(
        bool firstAllowsCreateOnly,
        bool lastAllowsCreateOnly,
        bool expectedCreateOnly
    )
    {
        var (context, ifMatch) = _CreateContext();
        context.HttpContext.Request.Headers.IfNoneMatch = "*";
        context.HttpContext.SetEndpoint(
            new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(
                    new RequireIfMatchAttribute { AllowCreateOnly = firstAllowsCreateOnly },
                    new RequireIfMatchAttribute { AllowCreateOnly = lastAllowsCreateOnly }
                ),
                "PUT"
            )
        );
        var called = false;

        var result = await new IfMatchEndpointFilter(
            new RequireIfMatchAttribute { AllowCreateOnly = firstAllowsCreateOnly }
        ).InvokeAsync(
            context,
            _ =>
            {
                called = true;
                return ValueTask.FromResult<object?>(null);
            }
        );

        called.Should().Be(expectedCreateOnly);
        ifMatch.IsCreateOnly.Should().Be(expectedCreateOnly);
        if (!expectedCreateOnly)
        {
            result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(428);
        }
    }

    private static (EndpointFilterInvocationContext Context, IIfMatchContext IfMatch) _CreateContext(
        string? ifMatchHeader = null,
        IProblemDetailsCreator? creator = null,
        Action<EntityTagConcurrencyOptions>? configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(creator ?? _CreateProblemDetailsCreator());
        _ = configure is null
            ? services.AddHeadlessMinimalApiEntityTagConcurrency()
            : services.AddHeadlessMinimalApiEntityTagConcurrency(configure);

        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        httpContext.Features.Set<IHttpResponseFeature>(new CallbackResponseFeature());
        if (ifMatchHeader is not null)
        {
            httpContext.Request.Headers.IfMatch = ifMatchHeader;
        }

        var context = Substitute.For<EndpointFilterInvocationContext>();
        context.HttpContext.Returns(httpContext);
        return (context, httpContext.RequestServices.GetRequiredService<IIfMatchContext>());
    }

    private static IProblemDetailsCreator _CreateProblemDetailsCreator()
    {
        var creator = Substitute.For<IProblemDetailsCreator>();
        creator
            .BadRequest(Arg.Any<string?>(), Arg.Any<ErrorDescriptor?>())
            .Returns(call => new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Extensions = { ["error"] = call.ArgAt<ErrorDescriptor?>(1) },
            });
        creator
            .PreconditionRequired(Arg.Any<string?>(), Arg.Any<ErrorDescriptor?>())
            .Returns(call => new ProblemDetails
            {
                Status = StatusCodes.Status428PreconditionRequired,
                Extensions = { ["error"] = call.ArgAt<ErrorDescriptor?>(1) },
            });
        return creator;
    }

    private static ValueTask<object?> _UnexpectedNext(EndpointFilterInvocationContext _)
    {
        throw new InvalidOperationException("The endpoint should not execute.");
    }

    private static Task _StartResponseAsync(HttpContext context) =>
        ((CallbackResponseFeature)context.Features.GetRequiredFeature<IHttpResponseFeature>()).StartAsync();

    private sealed class CallbackResponseFeature : IHttpResponseFeature
    {
        private readonly Stack<(Func<object, Task> Callback, object State)> _callbacks = [];

        public int StatusCode { get; set; } = StatusCodes.Status200OK;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted { get; private set; }

        public void OnStarting(Func<object, Task> callback, object state) => _callbacks.Push((callback, state));

        public void OnCompleted(Func<object, Task> callback, object state) { }

        public async Task StartAsync()
        {
            while (_callbacks.TryPop(out var callback))
            {
                await callback.Callback(callback.State);
            }

            HasStarted = true;
        }
    }

    private sealed record EntityTaggedResource(EntityTag Tag) : IHasEntityTag
    {
        public EntityTag GetEntityTag() => Tag;
    }
}
