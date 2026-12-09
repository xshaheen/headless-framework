// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;

namespace Tests.Filters;

public sealed class VaryByAcceptLanguageAttributeTests : TestBase
{
    [Fact]
    public async Task should_add_accept_language_and_run_the_result_when_response_has_no_vary()
    {
        // given
        var attribute = new VaryByAcceptLanguageAttribute();
        var context = _CreateContext();
        var nextCalled = false;

        // when
        await attribute.OnResultExecutionAsync(
            context,
            () =>
            {
                nextCalled = true;
                return Task.FromResult<ResultExecutedContext>(null!);
            }
        );

        // then
        nextCalled.Should().BeTrue();
        context.HttpContext.Response.Headers.Vary.ToArray().Should().Equal("Accept-Language");
    }

    [Fact]
    public async Task should_keep_existing_vary_and_add_accept_language_when_absent()
    {
        // given
        var attribute = new VaryByAcceptLanguageAttribute();
        var context = _CreateContext();
        context.HttpContext.Response.Headers.Vary = "Origin";

        // when
        await attribute.OnResultExecutionAsync(context, () => Task.FromResult<ResultExecutedContext>(null!));

        // then
        context.HttpContext.Response.Headers.Vary.ToArray().Should().Equal("Origin", "Accept-Language");
    }

    [Fact]
    public async Task should_not_add_accept_language_again_when_a_comma_joined_vary_lists_it_in_another_case()
    {
        // given
        var attribute = new VaryByAcceptLanguageAttribute();
        var context = _CreateContext();
        context.HttpContext.Response.Headers.Vary = "Origin, accept-language";

        // when
        await attribute.OnResultExecutionAsync(context, () => Task.FromResult<ResultExecutedContext>(null!));

        // then
        context.HttpContext.Response.Headers.Vary.ToArray().Should().Equal("Origin, accept-language");
    }

    [Fact]
    public async Task should_throw_when_context_is_null()
    {
        // given
        var attribute = new VaryByAcceptLanguageAttribute();

        // when
        var act = () => attribute.OnResultExecutionAsync(null!, () => Task.FromResult<ResultExecutedContext>(null!));

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    private static ResultExecutingContext _CreateContext()
    {
        var actionContext = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        return new ResultExecutingContext(actionContext, [], new OkResult(), controller: new object());
    }
}
