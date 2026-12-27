// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Tests.Extensions;

public sealed class ControllerBaseExtensionsTests : TestBase
{
    [Theory]
    [InlineData("/items/café", "/items/caf%C3%A9")]
    [InlineData("/search?q=أحمد&a=hello world#sec 1", "/search?q=%D8%A3%D8%AD%D9%85%D8%AF&a=hello%20world#sec%201")]
    [InlineData("~/items/café?q=أحمد", "~/items/caf%C3%A9?q=%D8%A3%D8%AD%D9%85%D8%AF")]
    [InlineData("/items/caf%C3%A9?q=%D8%A3%D8%AD%D9%85%D8%AF", "/items/caf%C3%A9?q=%D8%A3%D8%AD%D9%85%D8%AF")]
    [InlineData("/items/plain?a=1", "/items/plain?a=1")]
    [InlineData("/search?q=100%", "/search?q=100%25")]
    [InlineData("/foo\r\nbar", "/foo%0D%0Abar")]
    [InlineData("//evil.com/path", "//evil.com/path")]
    public void should_escape_local_redirect_url_when_escape_url_is_true(string input, string expected)
    {
        var controller = new TestController();

        var result = controller.LocalRedirect(input, escapeUrl: true).Should().BeOfType<LocalRedirectResult>().Which;

        result.Url.Should().Be(expected);
    }

    [Fact]
    public void should_replace_lone_surrogate_when_escaping_relative_redirect_url()
    {
        var controller = new TestController();
        var input = string.Concat("/bad", '\uD800', "x");

        var result = controller.LocalRedirect(input, escapeUrl: true).Should().BeOfType<LocalRedirectResult>().Which;

        result.Url.Should().Be("/bad%EF%BF%BDx");
    }

    [Fact]
    public void should_leave_local_redirect_url_unchanged_when_escape_url_is_false()
    {
        var controller = new TestController();

        var result = controller
            .LocalRedirect("/items/café", escapeUrl: false)
            .Should()
            .BeOfType<LocalRedirectResult>()
            .Which;

        result.Url.Should().Be("/items/café");
    }

    [Theory]
    [InlineData("/items/café?q=hello world", "/items/caf%C3%A9?q=hello%20world")]
    [InlineData("items/café?q=أحمد", "items/caf%C3%A9?q=%D8%A3%D8%AD%D9%85%D8%AF")]
    [InlineData(
        "https://example.com/items/café?q=أحمد",
        "https://example.com/items/caf%C3%A9?q=%D8%A3%D8%AD%D9%85%D8%AF"
    )]
    [InlineData("//cdn.example.com/items/café?q=a b", "//cdn.example.com/items/caf%C3%A9?q=a%20b")]
    [InlineData("///foo/café", "///foo/caf%C3%A9")]
    public void should_escape_redirect_url_when_escape_url_is_true(string input, string expected)
    {
        var controller = new TestController();

        var result = controller.Redirect(input, escapeUrl: true).Should().BeOfType<RedirectResult>().Which;

        result.Url.Should().Be(expected);
    }

    [Fact]
    public void should_forbid_when_secondary_identity_is_authenticated_in_challenge_or_forbid()
    {
        var controller = new TestController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new System.Security.Claims.ClaimsPrincipal([
                        new System.Security.Claims.ClaimsIdentity(),
                        new System.Security.Claims.ClaimsIdentity([], "TestAuth"),
                    ]),
                },
            },
        };

        controller.ChallengeOrForbid().Should().BeOfType<ForbidResult>();
        controller.ChallengeOrForbid("Bearer").Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public void should_challenge_when_all_identities_are_unauthenticated_in_challenge_or_forbid()
    {
        var controller = new TestController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new System.Security.Claims.ClaimsPrincipal([
                        new System.Security.Claims.ClaimsIdentity(),
                        new System.Security.Claims.ClaimsIdentity(),
                    ]),
                },
            },
        };

        controller.ChallengeOrForbid().Should().BeOfType<ChallengeResult>();
        controller.ChallengeOrForbid("Bearer").Should().BeOfType<ChallengeResult>();
    }

    private sealed class TestController : ControllerBase;
}
