// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;

namespace Tests;

public sealed class SameOriginRequestTests : TestBase
{
    [Theory]
    [InlineData("POST", "https", "app.example.com", "https://app.example.com")]
    [InlineData("POST", "https", "app.example.com:8443", "https://app.example.com:8443")]
    [InlineData("POST", "http", "localhost:5000", "http://LOCALHOST:5000")]
    [InlineData("DELETE", "http", "[::1]:5000", "http://[::1]:5000")]
    [InlineData("POST", "https", "app.example.com:443", "https://app.example.com")] // a Host that spells out the port
    public void should_pass_a_request_whose_origin_is_its_own(string method, string scheme, string host, string origin)
    {
        var request = _Request(method, scheme, host, origin: origin);

        SameOriginRequest.IsAllowed(request).Should().BeTrue();
    }

    [Theory]
    [InlineData("POST", "https://evil.example")]
    [InlineData("GET", "https://evil.example")]
    [InlineData("GET", "https://other.example.com")] // a sibling subdomain is same-site, not same-origin
    [InlineData("GET", "http://app.example.com")] // another scheme
    [InlineData("GET", "https://app.example.com:8443")] // another port
    [InlineData("GET", "null")] // the opaque origin of a sandboxed frame or a file page, with no fetch marker
    [InlineData("GET", "https://app.example.com/")] // not a serialized origin
    [InlineData("GET", "https://app.example.com:443")] // a browser never spells out the default port
    public void should_refuse_a_request_whose_origin_is_not_its_own_on_any_method(string method, string origin)
    {
        var request = _Request(method, "https", "app.example.com", origin: origin);

        SameOriginRequest.IsAllowed(request, MissingOriginPolicy.Allow).Should().BeFalse();
    }

    [Fact]
    public void should_refuse_a_request_with_two_origin_values()
    {
        var request = _Request("GET", "https", "app.example.com");
        request.Headers.Origin = new(["https://app.example.com", "https://app.example.com"]);

        SameOriginRequest.IsAllowed(request).Should().BeFalse();
    }

    [Fact]
    public void should_refuse_an_origin_when_the_request_has_no_host()
    {
        var request = _Request("GET", "https", host: null, origin: "https://app.example.com");

        SameOriginRequest.IsAllowed(request).Should().BeFalse();
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    [InlineData(" Cross-Site ")]
    public void should_refuse_a_request_the_browser_marks_as_another_site(string fetchSite)
    {
        var request = _Request("POST", "https", "app.example.com", fetchSite: fetchSite);

        SameOriginRequest.IsAllowed(request, MissingOriginPolicy.Allow).Should().BeFalse();
    }

    [Fact]
    public void should_refuse_a_same_origin_header_beside_a_cross_site_fetch_marker()
    {
        var request = _Request(
            "GET",
            "https",
            "app.example.com",
            origin: "https://app.example.com",
            fetchSite: "cross-site"
        );

        SameOriginRequest.IsAllowed(request).Should().BeFalse();
    }

    [Theory]
    [InlineData("same-origin")]
    [InlineData(" Same-Origin ")]
    public void should_pass_an_opaque_origin_the_browser_marks_as_same_origin(string fetchSite)
    {
        // A page served with Referrer-Policy: no-referrer sends Origin: null on its own form posts.
        var request = _Request("POST", "https", "app.example.com", origin: "null", fetchSite: fetchSite);

        SameOriginRequest.IsAllowed(request).Should().BeTrue();
    }

    [Theory]
    [InlineData("null", "cross-site")] // a sandboxed frame on another site
    [InlineData("null", "same-site")]
    [InlineData("null", "none")]
    [InlineData("NULL", "same-origin")] // the opaque origin serializes as lowercase 'null' only
    public void should_refuse_an_opaque_origin_without_a_same_origin_fetch_marker(string origin, string fetchSite)
    {
        var request = _Request("POST", "https", "app.example.com", origin: origin, fetchSite: fetchSite);

        SameOriginRequest.IsAllowed(request, MissingOriginPolicy.Allow).Should().BeFalse();
    }

    [Theory]
    [InlineData("null", "https://evil.example")]
    [InlineData("null", "null")]
    public void should_refuse_a_repeated_origin_even_when_the_first_is_opaque_and_marked_same_origin(
        string first,
        string second
    )
    {
        var request = _Request("POST", "https", "app.example.com", fetchSite: "same-origin");
        request.Headers.Origin = new([first, second]);

        SameOriginRequest.IsAllowed(request).Should().BeFalse();
    }

    [Fact]
    public void should_refuse_an_opaque_origin_when_any_fetch_marker_is_not_same_origin()
    {
        var request = _Request("POST", "https", "app.example.com", origin: "null");
        request.Headers["Sec-Fetch-Site"] = new(["same-origin", "cross-site"]);

        SameOriginRequest.IsAllowed(request).Should().BeFalse();
    }

    [Theory]
    [InlineData("same-origin")]
    [InlineData("none")] // the user typed the address or followed a bookmark
    public void should_pass_a_request_the_browser_marks_as_its_own_or_user_initiated(string fetchSite)
    {
        var request = _Request("POST", "https", "app.example.com", fetchSite: fetchSite);

        SameOriginRequest.IsAllowed(request).Should().BeTrue();
    }

    [Theory]
    [InlineData("GET", true)]
    [InlineData("HEAD", true)]
    [InlineData("OPTIONS", true)]
    [InlineData("TRACE", true)]
    [InlineData("POST", false)]
    [InlineData("PUT", false)]
    [InlineData("PATCH", false)]
    [InlineData("DELETE", false)]
    public void should_pass_only_safe_methods_without_either_header_by_default(string method, bool allowed)
    {
        var request = _Request(method, "https", "app.example.com");

        SameOriginRequest.IsAllowed(request).Should().Be(allowed);
    }

    [Fact]
    public void should_pass_a_write_without_either_header_when_the_policy_allows_it()
    {
        var request = _Request("POST", "https", "app.example.com");

        SameOriginRequest.IsAllowed(request, MissingOriginPolicy.Allow).Should().BeTrue();
    }

    [Theory]
    [InlineData("https://app.example.com")]
    [InlineData("http://localhost:8081")]
    [InlineData("capacitor://localhost")]
    [InlineData("http://[::1]:5000")]
    public void should_parse_a_serialized_origin(string value)
    {
        SameOriginRequest.TryParseOrigin(value, out var origin, out var problem).Should().BeTrue();

        origin.Should().Be(new Uri(value));
        problem.Should().BeNull();
    }

    [Theory]
    [InlineData(null, "must not be empty.")]
    [InlineData(" ", "must not be empty.")]
    [InlineData(" https://app.example.com", "must not contain leading or trailing whitespace.")]
    [InlineData("app.example.com", "must be an absolute origin")]
    [InlineData("file:///tmp/x", "must be an absolute origin")]
    [InlineData("https://user@app.example.com", "must not contain user info.")]
    [InlineData("https://app.example.com?x=1", "must not contain a query or fragment.")]
    [InlineData("https://app.example.com/", "must not contain a path or trailing slash.")]
    [InlineData("https://app.example.com:443", "must not spell out the default port")]
    public void should_say_why_a_value_is_not_a_serialized_origin(string? value, string expected)
    {
        SameOriginRequest.TryParseOrigin(value, out var origin, out var problem).Should().BeFalse();

        origin.Should().BeNull();
        problem.Should().StartWith(expected);
    }

    private static HttpRequest _Request(
        string method,
        string scheme,
        string? host,
        string? origin = null,
        string? fetchSite = null
    )
    {
        var request = new DefaultHttpContext().Request;
        request.Method = method;
        request.Scheme = scheme;

        if (host is not null)
        {
            request.Host = HostString.FromUriComponent(host);
        }

        if (origin is not null)
        {
            request.Headers.Origin = origin;
        }

        if (fetchSite is not null)
        {
            request.Headers["Sec-Fetch-Site"] = fetchSite;
        }

        return request;
    }
}
