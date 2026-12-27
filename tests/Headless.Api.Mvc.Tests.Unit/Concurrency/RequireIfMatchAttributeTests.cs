// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Api.Resources;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Tests.Concurrency;

public sealed class RequireIfMatchAttributeTests : TestBase
{
    [Fact]
    public async Task should_return_428_when_header_is_missing()
    {
        var (context, _) = _CreateContext();

        await new IfMatchActionFilter().OnActionExecutionAsync(context, _Next);

        var result = context.Result.Should().BeOfType<ObjectResult>().Which;
        result.StatusCode.Should().Be(428);
        result
            .Value.Should()
            .BeOfType<ProblemDetails>()
            .Which.Extensions["error"]
            .Should()
            .BeOfType<ErrorDescriptor>()
            .Which.Code.Should()
            .Be(GeneralErrors.Codes.IfMatchRequired);
    }

    [Fact]
    public async Task should_require_the_header_when_a_controller_convention_adds_the_metadata()
    {
        var (context, _) = _CreateContext(requiresIfMatch: false);
        // MapControllers().WithMetadata(...) adds to the routed endpoint only, never to the action descriptor.
        context.HttpContext.SetEndpoint(
            new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new RequireIfMatchAttribute()), "PUT")
        );

        await new IfMatchActionFilter().OnActionExecutionAsync(context, _Next);

        context.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(428);
    }

    [Fact]
    public async Task should_expose_valid_strong_tag_through_scoped_context()
    {
        var (context, ifMatch) = _CreateContext("\"revision-42\"");
        var called = false;

        await new IfMatchActionFilter().OnActionExecutionAsync(context, () =>
        {
            called = true;
            return Task.FromResult(new ActionExecutedContext(context, [], new object()));
        });

        called.Should().BeTrue();
        ifMatch.EntityTag.Should().Be(EntityTag.CreateStrong("revision-42"));
    }

    [Fact]
    public async Task should_return_400_when_configured_if_match_validator_rejects_tag()
    {
        var (context, _) = _CreateContext("\"revision-42\"", configure: options =>
            options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)
        );

        await new IfMatchActionFilter().OnActionExecutionAsync(context, _Next);

        context.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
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
        var (context, ifMatch) = _CreateContext(expected.HeaderValue, configure: options =>
            options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)
        );

        await new IfMatchActionFilter().OnActionExecutionAsync(context, () =>
            Task.FromResult(new ActionExecutedContext(context, [], new object()))
        );

        ifMatch.EntityTag.Should().Be(expected);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("W/\"revision-42\"")]
    [InlineData("\"one\", \"two\"")]
    [InlineData("revision-42")]
    public async Task should_return_400_when_if_match_is_not_one_strong_entity_tag(string value)
    {
        var (context, _) = _CreateContext(value);

        await new IfMatchActionFilter().OnActionExecutionAsync(context, _Next);

        context.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        context
            .HttpContext.RequestServices.GetRequiredService<IProblemDetailsCreator>()
            .Received(1)
            .BadRequest(
                Arg.Any<string>(),
                Arg.Is<ErrorDescriptor>(descriptor => descriptor.Code == GeneralErrors.Codes.IfMatchInvalid)
            );
    }

    [Fact]
    public async Task should_mark_the_request_create_only_when_the_action_allows_if_none_match_any()
    {
        var (context, ifMatch) = _CreateContext(ifNoneMatch: "*", allowCreateOnly: true);
        var called = false;

        await new IfMatchActionFilter().OnActionExecutionAsync(context, () =>
        {
            called = true;
            return Task.FromResult(new ActionExecutedContext(context, [], new object()));
        });

        called.Should().BeTrue();
        ifMatch.IsCreateOnly.Should().BeTrue();
        ifMatch.EntityTag.Should().BeNull();
    }

    [Fact]
    public async Task should_return_428_for_if_none_match_any_when_the_action_does_not_allow_create_only()
    {
        var (context, ifMatch) = _CreateContext(ifNoneMatch: "*");

        await new IfMatchActionFilter().OnActionExecutionAsync(context, _Next);

        context.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(428);
        ifMatch.IsCreateOnly.Should().BeFalse();
    }

    [Fact]
    public async Task should_let_the_action_attribute_decide_create_only_over_a_controller_convention()
    {
        var (allowedByAction, allowedIfMatch) = _CreateContext(ifNoneMatch: "*", allowCreateOnly: true);
        allowedByAction.HttpContext.SetEndpoint(_ConventionEndpoint(new RequireIfMatchAttribute()));
        var (strictAction, strictIfMatch) = _CreateContext(ifNoneMatch: "*");
        strictAction.HttpContext.SetEndpoint(
            _ConventionEndpoint(new RequireIfMatchAttribute { AllowCreateOnly = true })
        );

        await new IfMatchActionFilter().OnActionExecutionAsync(allowedByAction, () =>
            Task.FromResult(new ActionExecutedContext(allowedByAction, [], new object()))
        );
        await new IfMatchActionFilter().OnActionExecutionAsync(strictAction, _Next);

        allowedByAction.Result.Should().BeNull();
        allowedIfMatch.IsCreateOnly.Should().BeTrue();
        strictAction.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(428);
        strictIfMatch.IsCreateOnly.Should().BeFalse();
    }

    // ASP.NET Core lists a controller's attributes before the action's in the action descriptor's metadata.
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task should_let_the_action_attribute_decide_create_only_over_its_controller_attribute(
        bool controllerAllowsCreateOnly,
        bool actionAllowsCreateOnly,
        bool expectedCreateOnly
    )
    {
        var (context, ifMatch) = _CreateContext(requiresIfMatch: false, ifNoneMatch: "*");
        context.ActionDescriptor.EndpointMetadata =
        [
            new RequireIfMatchAttribute { AllowCreateOnly = controllerAllowsCreateOnly },
            new RequireIfMatchAttribute { AllowCreateOnly = actionAllowsCreateOnly },
        ];

        await new IfMatchActionFilter().OnActionExecutionAsync(context, () =>
            Task.FromResult(new ActionExecutedContext(context, [], new object()))
        );

        ifMatch.IsCreateOnly.Should().Be(expectedCreateOnly);
        if (expectedCreateOnly)
        {
            context.Result.Should().BeNull();
        }
        else
        {
            context.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(428);
        }
    }

    [Theory]
    [InlineData(null, "\"revision-42\"")]
    [InlineData("\"revision-42\"", "*")]
    [InlineData(null, "*, \"revision-42\"")]
    public async Task should_return_400_when_a_create_only_action_gets_another_if_none_match(
        string? ifMatchHeader,
        string ifNoneMatch
    )
    {
        var (context, ifMatch) = _CreateContext(ifMatchHeader, ifNoneMatch: ifNoneMatch, allowCreateOnly: true);

        await new IfMatchActionFilter().OnActionExecutionAsync(context, _Next);

        context.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        ifMatch.IsCreateOnly.Should().BeFalse();
        context
            .HttpContext.RequestServices.GetRequiredService<IProblemDetailsCreator>()
            .Received(1)
            .BadRequest(
                Arg.Any<string>(),
                Arg.Is<ErrorDescriptor>(descriptor => descriptor.Code == GeneralErrors.Codes.IfNoneMatchInvalid)
            );
    }

    [Fact]
    public async Task should_return_400_when_a_create_only_action_gets_two_if_none_match_fields()
    {
        var (context, ifMatch) = _CreateContext(allowCreateOnly: true);
        context.HttpContext.Request.Headers.IfNoneMatch = new StringValues(["*", "*"]);

        await new IfMatchActionFilter().OnActionExecutionAsync(context, _Next);

        context.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        ifMatch.IsCreateOnly.Should().BeFalse();
    }

    [Theory]
    [InlineData("invalid-tag", null, false, GeneralErrors.Codes.IfMatchInvalid, "Localized invalid If-Match.")]
    [InlineData(null, "\"v1\"", true, GeneralErrors.Codes.IfNoneMatchInvalid, "Localized invalid If-None-Match.")]
    public async Task should_localize_problem_detail_for_invalid_precondition_headers(
        string? ifMatchHeader,
        string? ifNoneMatchHeader,
        bool allowCreateOnly,
        string expectedCode,
        string localizedMessage
    )
    {
        var localizer = Substitute.For<IErrorDescriptionLocalizer>();
        localizer.Localize(Arg.Is<ErrorDescriptor>(e => e.Code == expectedCode)).Returns(localizedMessage);
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<Headless.Context.IBuildInformationAccessor>());
        services.AddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.AddHeadlessProblemDetails();
        services.AddSingleton(localizer);
        services.AddHeadlessMvcEntityTagConcurrency();
        await using var provider = services.BuildServiceProvider();

        var http = new DefaultHttpContext { RequestServices = provider };
        if (ifMatchHeader is not null)
        {
            http.Request.Headers.IfMatch = ifMatchHeader;
        }

        if (ifNoneMatchHeader is not null)
        {
            http.Request.Headers.IfNoneMatch = ifNoneMatchHeader;
        }

        var descriptor = new ActionDescriptor
        {
            EndpointMetadata = [new RequireIfMatchAttribute { AllowCreateOnly = allowCreateOnly }],
        };
        var context = new ActionExecutingContext(
            new ActionContext(http, new RouteData(), descriptor),
            [],
            new Dictionary<string, object?>(StringComparer.Ordinal),
            new object()
        );

        await new IfMatchActionFilter().OnActionExecutionAsync(context, _Next);

        var problem = context
            .Result.Should()
            .BeOfType<ObjectResult>()
            .Which.Value.Should()
            .BeOfType<ProblemDetails>()
            .Which;
        problem.Detail.Should().Be(localizedMessage);
        problem
            .Extensions["error"]
            .Should()
            .BeOfType<ErrorDescriptor>()
            .Which.Description.Should()
            .Be(localizedMessage);
    }

    [Fact]
    public async Task should_ignore_unmarked_actions()
    {
        var (context, _) = _CreateContext(requiresIfMatch: false);
        var called = false;

        await new IfMatchActionFilter().OnActionExecutionAsync(context, () =>
        {
            called = true;
            return Task.FromResult(new ActionExecutedContext(context, [], new object()));
        });

        called.Should().BeTrue();
        context.Result.Should().BeNull();
    }

    private static (ActionExecutingContext Context, IIfMatchContext IfMatch) _CreateContext(
        string? header = null,
        bool requiresIfMatch = true,
        Action<EntityTagConcurrencyOptions>? configure = null,
        string? ifNoneMatch = null,
        bool allowCreateOnly = false
    )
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
        var services = new ServiceCollection().AddSingleton(creator);
        _ = configure is null
            ? services.AddHeadlessMvcEntityTagConcurrency()
            : services.AddHeadlessMvcEntityTagConcurrency(configure);
        var provider = services.BuildServiceProvider();
        var ifMatch = provider.GetRequiredService<IIfMatchContext>();
        var http = new DefaultHttpContext { RequestServices = provider };
        if (header is not null)
        {
            http.Request.Headers.IfMatch = header;
        }

        if (ifNoneMatch is not null)
        {
            http.Request.Headers.IfNoneMatch = ifNoneMatch;
        }

        var descriptor = new ActionDescriptor
        {
            EndpointMetadata = requiresIfMatch
                ? [new RequireIfMatchAttribute { AllowCreateOnly = allowCreateOnly }]
                : [],
        };
        var action = new ActionContext(http, new RouteData(), descriptor);
        return (
            new ActionExecutingContext(
                action,
                [],
                new Dictionary<string, object?>(StringComparer.Ordinal),
                new object()
            ),
            ifMatch
        );
    }

    // The routed endpoint lists the action's attributes first and a MapControllers() convention's metadata after them.
    private static Endpoint _ConventionEndpoint(RequireIfMatchAttribute convention) =>
        new(_ => Task.CompletedTask, new EndpointMetadataCollection(new RequireIfMatchAttribute(), convention), "PUT");

    private static Task<ActionExecutedContext> _Next() =>
        throw new InvalidOperationException("Action should not execute.");
}
