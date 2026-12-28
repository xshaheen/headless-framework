// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Json;
using Headless.Api;
using Headless.Context;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Tests.Binding;

/// <summary>
/// Pins that a Minimal API endpoint with plain enum parameters binds them by the host's enum naming, the spelling its
/// JSON body uses, and refuses everything else with a 400 naming the parameter.
/// </summary>
public sealed class EnumNamingBindingTests : TestBase
{
    [Theory]
    [InlineData("/query?status=in_active", "InActive")]
    [InlineData("/dynamic?status=in_active", "InActive")]
    // The JSON body keeps reading the C# name of a renamed member, so a parameter does too.
    [InlineData("/query?status=inactive", "InActive")]
    [InlineData("/query?STATUS=in_active", "InActive")]
    [InlineData("/query?status=on-hold", "OnHold")]
    [InlineData("/query", "none")]
    [InlineData("/default", "OnHold")]
    [InlineData("/list?status=in_active&status=active", "InActive|Active")]
    [InlineData("/access?access=can_read,can_write", "CanRead, CanWrite")]
    [InlineData("/route/in_active", "InActive")]
    [InlineData("/filter?status=in_active&page=3", "InActive:3")]
    [InlineData("/access?access=can_read&access=can_write", "CanRead, CanWrite")]
    [InlineData("/several-constructors?status=in_active", "InActive")]
    [InlineData("/twice?status=on-hold", "OnHold,OnHold")]
    [InlineData("/view?STATUS=in_active&q=keep&other=on-hold", "InActive|OnHold|STATUS=InActive,q=keep,other=OnHold")]
    [InlineData(
        "/view?st%61tus=in%5Factive&q=a+b%26c&other=on%2Dhold",
        "InActive|OnHold|status=InActive,q=a b&c,other=OnHold"
    )]
    // ASP.NET Core keeps the casing of the second of several names and the order of their values.
    [InlineData(
        "/view?status=active&other=on-hold&Q=1&q=2&flag&&q=3",
        "Active|OnHold|status=Active,other=OnHold,q=1,2,3,flag="
    )]
    [InlineData("/view?status=active&other=on-hold&Q=1&q=2&Q=3", "Active|OnHold|status=Active,other=OnHold,q=1,2,3")]
    [InlineData("/two-enums?value=in_active", "InActive,InActive")]
    // The second enum does not read the C# name the first one's value is rewritten to.
    [InlineData("/two-enums-route/in_active", "InActive,InActive")]
    [InlineData("/access?access=can_read,&access=can_write", "CanRead, CanWrite")]
    public async Task should_bind_the_spelling_of_the_naming(string url, string expected)
    {
        await using var app = await _StartAsync();
        // Middleware that logs or authorizes by the query leaves it parsed, which takes another path.
        await using var readEarly = await _StartAsync(readsQueryFirst: true);

        (await app.GetTestClient().GetStringAsync(url, AbortToken)).Should().Be(expected);
        (await readEarly.GetTestClient().GetStringAsync(url, AbortToken)).Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_bind_and_refuse_a_value_of_a_long_query(bool readsQueryFirst)
    {
        await using var app = await _StartAsync(readsQueryFirst: readsQueryFirst);
        var others = string.Join('&', Enumerable.Range(0, 40).Select(x => $"p{x}={x}"));

        using var refused = await app.GetTestClient().GetAsync($"/query?{others}&status=2", AbortToken);

        (await app.GetTestClient().GetStringAsync($"/view?{others}&status=in_active&other=on-hold&p0=1", AbortToken))
            .Should()
            .StartWith("InActive|OnHold|p0=0,1,p1=1,")
            .And.EndWith("p39=39,status=InActive,other=OnHold");
        await _ShouldBeInvalidParameterAsync(refused, "status");
    }

    [Fact]
    public async Task should_refuse_a_value_only_one_of_two_enums_of_a_name_knows()
    {
        await using var app = await _StartAsync();

        using var response = await app.GetTestClient().GetAsync("/two-enums?value=on-hold", AbortToken);

        await _ShouldBeInvalidParameterAsync(response, "value");
    }

    [Theory]
    [InlineData("/query?status=2", "status")]
    [InlineData("/dynamic?status=2", "status")]
    [InlineData("/query?status=IN_ACTIVE", "status")]
    // An attribute replaces the C# name.
    [InlineData("/query?status=OnHold", "status")]
    [InlineData("/query?status=bogus", "status")]
    [InlineData("/query?status=active,on-hold", "status")]
    [InlineData("/list?status=active&status=2", "status")]
    [InlineData("/access?access=can_read,2", "access")]
    [InlineData("/access?access=can_read&access=%20", "access")]
    [InlineData("/access?access=&access=can_read", "access")]
    [InlineData("/route/2", "status")]
    [InlineData("/route/OnHold", "status")]
    [InlineData("/filter?status=2", "Status")]
    // ASP.NET Core would combine the two into OnHold.
    [InlineData("/query?status=active&status=in_active", "status")]
    [InlineData("/several-constructors?status=2", "Status")]
    public async Task should_answer_400_naming_the_parameter_for_any_other_value(string url, string parameter)
    {
        await using var app = await _StartAsync();
        await using var readEarly = await _StartAsync(readsQueryFirst: true);

        using var response = await app.GetTestClient().GetAsync(url, AbortToken);
        using var second = await readEarly.GetTestClient().GetAsync(url, AbortToken);

        await _ShouldBeInvalidParameterAsync(response, parameter);
        await _ShouldBeInvalidParameterAsync(second, parameter);
    }

    [Fact]
    public async Task should_leave_an_empty_value_to_asp_net_core()
    {
        await using var app = await _StartAsync();
        await using var unnamed = await _StartAsync(naming: null);

        foreach (var url in (string[])["/query?status=", "/list?status=", "/default?status="])
        {
            using var named = await app.GetTestClient().GetAsync(url, AbortToken);
            using var plain = await unnamed.GetTestClient().GetAsync(url, AbortToken);

            named.StatusCode.Should().Be(plain.StatusCode, url);
        }
    }

    [Fact]
    public async Task should_bind_a_header_and_refuse_its_number()
    {
        await using var app = await _StartAsync();

        using var named = await _SendHeaderAsync(app, "in_active");
        using var numbered = await _SendHeaderAsync(app, "2");

        (await named.Content.ReadAsStringAsync(AbortToken)).Should().Be("InActive");
        await _ShouldBeInvalidParameterAsync(numbered, "X-Status");
    }

    [Fact]
    public async Task should_bind_a_header_list_written_on_one_line()
    {
        await using var app = await _StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/header-list");
        request.Headers.Add("X-Status", "in_active, on-hold");

        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("InActive|OnHold");
    }

    [Fact]
    public async Task should_keep_the_raw_query_string_of_the_client()
    {
        await using var app = await _StartAsync();

        (await app.GetTestClient().GetStringAsync("/link?status=on-hold&q=a%20b", AbortToken))
            .Should()
            .Be("OnHold ?status=on-hold&q=a%20b");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_read_the_query_a_re_executed_error_page_is_given(bool readsQueryFirst)
    {
        await using var app = await _StartAsync(readsQueryFirst: readsQueryFirst);

        (await app.GetTestClient().GetStringAsync("/replaced-query?status=on-hold", AbortToken))
            .Should()
            .Be("OnHold then 404 then 500");
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    // Too many values for the framework's own parse.
    [InlineData(
        false,
        "&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1&a=1"
    )]
    public async Task should_bind_the_same_query_and_header_again_on_a_re_executed_error_page(
        bool readsQueryFirst,
        string others
    )
    {
        await using var app = await _StartAsync(readsQueryFirst: readsQueryFirst, errorPage: "/failed");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/fail?status=on-hold{others}");
        request.Headers.Add("X-Status", "on-hold");

        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("OnHold,OnHold");
    }

    [Fact]
    public async Task should_bind_the_same_form_again_on_a_re_executed_error_page()
    {
        await using var app = await _StartAsync(errorPage: "/failed-form");
        using var form = new FormUrlEncodedContent([new("status", "on-hold")]);

        using var response = await app.GetTestClient().PostAsync("/fail-form", form, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("OnHold");
    }

    [Theory]
    [InlineData("in_active", "InActive")]
    [InlineData("2", null)]
    public async Task should_check_a_query_feature_middleware_put_in_place_of_an_empty_query_string(
        string value,
        string? expected
    )
    {
        await using var app = await _StartAsync(replacedStatus: value);

        using var response = await app.GetTestClient().GetAsync("/query", AbortToken);

        if (expected is null)
        {
            await _ShouldBeInvalidParameterAsync(response, "status");
        }
        else
        {
            (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be(expected);
        }
    }

    [Fact]
    public async Task should_bind_two_enums_that_read_the_same_header()
    {
        await using var app = await _StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/two-enums-header");
        request.Headers.Add("X-Status", "in_active");

        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("InActive,InActive,InActive");
    }

    [Fact]
    public async Task should_bind_compatible_flags_collection_and_scalar_sharing_a_header()
    {
        await using var app = await _StartAsync();
        using var singleRequest = new HttpRequestMessage(HttpMethod.Get, "/flags-collection-and-scalar");
        singleRequest.Headers.Add("X-Access", "can_read, can_write");

        using var singleResponse = await app.GetTestClient().SendAsync(singleRequest, AbortToken);

        singleResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await singleResponse.Content.ReadAsStringAsync(AbortToken)).Should().Be("CanRead|CanWrite;CanRead, CanWrite");

        using var multiRequest = new HttpRequestMessage(HttpMethod.Get, "/flags-collection-and-scalar");
        multiRequest.Headers.Add("X-Access", "can_read, can_write");
        multiRequest.Headers.Add("X-Access", "none");

        using var multiResponse = await app.GetTestClient().SendAsync(multiRequest, AbortToken);

        multiResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await multiResponse.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be("CanRead|CanWrite|None;CanRead, CanWrite");
    }

    [Fact]
    public async Task should_throw_when_two_enums_rewrite_the_same_query_header_or_form_to_different_members()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        var queryConflict = () => client.GetAsync("/two-conflicting-query?value=in_active", AbortToken);
        await queryConflict.Should().ThrowAsync<InvalidOperationException>();

        var casingConflict = () => client.GetAsync("/two-casing-conflicting-route/in_active", AbortToken);
        await casingConflict.Should().ThrowAsync<InvalidOperationException>();

        var headerConflict = async () =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/two-conflicting-header");
            req.Headers.Add("X-Status", "in_active");
            return await client.SendAsync(req, AbortToken);
        };
        await headerConflict.Should().ThrowAsync<InvalidOperationException>();

        var plainFormConflict = async () =>
        {
            using var form = new FormUrlEncodedContent([new("value", "in_active")]);
            return await client.PostAsync("/two-conflicting-plain-form", form, AbortToken);
        };
        await plainFormConflict.Should().ThrowAsync<InvalidOperationException>();

        var nestedFormConflict = async () =>
        {
            using var form = new FormUrlEncodedContent([new("Status", "in_active")]);
            return await client.PostAsync("/two-conflicting-nested-form", form, AbortToken);
        };
        await nestedFormConflict.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_reject_invalid_value_for_second_enum_in_nested_form()
    {
        await using var app = await _StartAsync();
        using var form = new FormUrlEncodedContent([new("Status", "on-hold")]);

        using var response = await app.GetTestClient().PostAsync("/two-conflicting-nested-form", form, AbortToken);

        await _ShouldBeInvalidParameterAsync(response, "Status");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_refuse_a_null_query_key_as_asp_net_core_does(bool readsQueryFirst)
    {
        await using var app = await _StartAsync(readsQueryFirst: readsQueryFirst);

        (await app.GetTestClient().GetStringAsync("/null-key?status=active&=secret", AbortToken))
            .Should()
            .Be(nameof(ArgumentNullException));
    }

    [Theory]
    [InlineData("application/x-www-form-urlencoded-bogus")]
    [InlineData("multipart/form-data; invalid")]
    public async Task should_answer_a_content_type_that_is_no_form_as_asp_net_core_does(string contentType)
    {
        await using var app = await _StartAsync();
        await using var unnamed = await _StartAsync(naming: null);

        using var named = await _PostRawAsync(app, contentType);
        using var plain = await _PostRawAsync(unnamed, contentType);

        plain.StatusCode.Should().BeOneOf(HttpStatusCode.UnsupportedMediaType, HttpStatusCode.BadRequest);
        named.StatusCode.Should().Be(plain.StatusCode);
    }

    [Fact]
    public async Task should_not_check_the_query_for_an_array_the_body_carries()
    {
        await using var app = await _StartAsync();

        using var response = await app.GetTestClient()
            .PostAsJsonAsync("/batch?statuses=2", (string[])["in_active", "on-hold"], AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("InActive|OnHold");
    }

    [Theory]
    [InlineData("/record-form", "Name=a&Status=in_active", "a:InActive")]
    [InlineData("/map-form", "ByName[first]=in_active&Set[0]=on-hold&renamed=active", "first=InActive;OnHold;Active")]
    [InlineData("/root-list-form", "[0].Status=in_active&[1].Status=on-hold", "InActive,OnHold")]
    public async Task should_bind_the_enums_of_every_form_shape_asp_net_core_maps(
        string url,
        string form,
        string expected
    )
    {
        await using var app = await _StartAsync();
        using var content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded");

        using var response = await app.GetTestClient().PostAsync(url, content, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be(expected);
    }

    [Theory]
    [InlineData("/record-form", "Name=a&Status=2", "Status")]
    [InlineData("/map-form", "ByName[first]=2", "ByName[first]")]
    [InlineData("/map-form", "Set[0]=2", "Set[0]")]
    public async Task should_refuse_a_number_in_every_form_shape(string url, string form, string parameter)
    {
        await using var app = await _StartAsync();
        using var content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded");

        using var response = await app.GetTestClient().PostAsync(url, content, AbortToken);

        await _ShouldBeInvalidParameterAsync(response, parameter);
    }

    [Fact]
    public async Task should_bind_every_enum_of_a_form_and_refuse_a_nested_number()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        using var valid = new FormUrlEncodedContent([
            new("Status", "in_active"),
            new("Statuses[0]", "active"),
            new("Statuses[1]", "on-hold"),
            new("Lines[0].Status", "in_active"),
            new("Lines[1].Status", "active"),
        ]);
        using var bound = await client.PostAsync("/form", valid, AbortToken);
        (await bound.Content.ReadAsStringAsync(AbortToken)).Should().Be("InActive;Active,OnHold;InActive,Active");

        using var invalid = new FormUrlEncodedContent([new("Lines[1].Status", "1")]);
        using var refused = await client.PostAsync("/form", invalid, AbortToken);
        await _ShouldBeInvalidParameterAsync(refused, "Lines[1].Status");
    }

    [Theory]
    [InlineData("/tree-form", "Status=active&Children[0].Children[0].Status=in_active")]
    [InlineData("/tree-list-form", "[0].Status=active&[0].Children[0].Children[0].Status=in_active")]
    [InlineData("/owned-tree-form", "Status=active&Owner.Tree.Owner.Tree.Status=in_active")]
    public async Task should_bind_the_enums_of_every_level_of_a_recursive_form(string url, string form)
    {
        await using var app = await _StartAsync();
        using var content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded");

        using var response = await app.GetTestClient().PostAsync(url, content, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("Active,InActive");
    }

    [Theory]
    [InlineData("/tree-form", "Children[0].Children[1].Status")]
    [InlineData("/owned-tree-form", "Owner.Tree.Owner.Tree.Status")]
    public async Task should_refuse_a_number_at_an_inner_level_of_a_recursive_form(string url, string name)
    {
        await using var app = await _StartAsync();
        using var content = new FormUrlEncodedContent([new(name, "2")]);

        using var response = await app.GetTestClient().PostAsync(url, content, AbortToken);

        await _ShouldBeInvalidParameterAsync(response, name);
    }

    [Fact]
    public async Task should_not_read_a_longer_member_name_as_a_recursive_level()
    {
        await using var app = await _StartAsync();
        using var content = new FormUrlEncodedContent([new("Status", "active"), new("ChildrenStatus", "2")]);

        using var response = await app.GetTestClient().PostAsync("/tree-form", content, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("Active");
    }

    [Fact]
    public async Task should_serve_the_other_endpoints_beside_a_form_list_of_itself()
    {
        await using var app = await _StartAsync();

        (await app.GetTestClient().GetStringAsync("/query?status=in_active", AbortToken)).Should().Be("InActive");
        app.Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Should()
            .Contain(x => x.RoutePattern.RawText == "/self-list-form");
    }

    [Theory]
    [InlineData("/array-and-scalar")]
    [InlineData("/scalar-and-array")]
    public async Task should_refuse_a_repeated_value_a_single_parameter_reads_too(string url)
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        (await client.GetStringAsync($"{url}?s=on-hold", AbortToken)).Should().Be("OnHold;OnHold");
        // Enum.TryParse would OR the two members into a third one.
        using var repeated = await client.GetAsync($"{url}?s=active&s=in_active", AbortToken);
        await _ShouldBeInvalidParameterAsync(repeated, "s");
    }

    [Fact]
    public async Task should_keep_a_quoted_flags_combination_of_a_header_list_together()
    {
        await using var app = await _StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/header-access");
        request.Headers.TryAddWithoutValidation("X-Access", "\"can_read, can_write\", can_read");

        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("CanRead, CanWrite|CanRead");
    }

    [Fact]
    public async Task should_ignore_the_static_properties_of_a_form_type()
    {
        await using var app = await _StartAsync();
        using var form = new FormUrlEncodedContent([new("Status", "in_active"), new("Default", "other")]);

        using var posted = await app.GetTestClient().PostAsync("/static-form", form, AbortToken);

        (await posted.Content.ReadAsStringAsync(AbortToken)).Should().Be("InActive");
    }

    [Fact]
    public async Task should_bind_the_endpoint_another_policy_puts_in_place_of_a_dynamic_one()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        (await client.GetStringAsync("/replaced?status=in_active", AbortToken)).Should().Be("replacement:InActive");
        using var number = await client.GetAsync("/replaced?status=2", AbortToken);
        await _ShouldBeInvalidParameterAsync(number, "status");
    }

    [Fact]
    public async Task should_keep_the_files_of_a_multipart_form()
    {
        await using var app = await _StartAsync();
        using var form = new MultipartFormDataContent
        {
            { new StringContent("in_active"), "status" },
            { new ByteArrayContent([1, 2, 3]), "file", "a.bin" },
        };

        using var response = await app.GetTestClient().PostAsync("/upload", form, AbortToken);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("InActive:3");
    }

    [Fact]
    public async Task should_leave_a_form_without_its_antiforgery_token_to_asp_net_core_400()
    {
        await using var app = await _StartAsync();
        using var form = new FormUrlEncodedContent([new("status", "in_active")]);

        using var response = await app.GetTestClient().PostAsync("/protected-form", form, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task should_read_and_write_the_same_spelling_in_the_body()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        using var valid = await client.PostAsJsonAsync("/body", new { status = "in_active" }, AbortToken);
        (await valid.Content.ReadAsStringAsync(AbortToken)).Should().Be("""{"status":"in_active"}""");

        foreach (var value in (object[])["OnHold", "bogus", 2, "2", "active,in_active"])
        {
            using var invalid = await client.PostAsJsonAsync("/body", new { status = value }, AbortToken);
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{value}");
        }
    }

    [Fact]
    public async Task should_bind_the_naming_under_the_enum_number_convention()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        (await client.GetStringAsync("/surface/query?status=in_active", AbortToken)).Should().Be("InActive");
        using var number = await client.GetAsync("/surface/query?status=2", AbortToken);
        await _ShouldBeInvalidParameterAsync(number, "status");
    }

    [Fact]
    public async Task should_bind_the_endpoint_a_shared_route_selects_by_method()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        (await client.GetStringAsync("/shared/in_active", AbortToken)).Should().Be("get:InActive");
        using var posted = await client.PostAsync("/shared/in_active", content: null, AbortToken);
        (await posted.Content.ReadAsStringAsync(AbortToken)).Should().Be("post:in_active");
    }

    [Fact]
    public async Task should_keep_the_member_name_binding_without_a_naming()
    {
        await using var app = await _StartAsync(naming: null);
        var client = app.GetTestClient();

        (await client.GetStringAsync("/query?status=InActive", AbortToken)).Should().Be("InActive");
        (await client.GetStringAsync("/query?status=2", AbortToken)).Should().Be("InActive");
        using var policyName = await client.GetAsync("/query?status=in_active", AbortToken);
        policyName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task should_rewrite_root_level_repeated_enum_collection_in_form_binding()
    {
        await using var app = await _StartAsync();
        using var form = new FormUrlEncodedContent([new("", "in_active"), new("", "active")]);

        using var response = await app.GetTestClient().PostAsync("/root-enum-list-form", form, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("InActive|Active");
    }

    [Fact]
    public async Task should_fail_when_two_enums_sharing_a_key_rewrite_the_same_token_to_different_member_names()
    {
        await using var app = await _StartAsync();

        var act = () => app.GetTestClient().GetAsync("/two-conflicting-enums/in_active", AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    private static async Task<HttpResponseMessage> _SendHeaderAsync(WebApplication app, string value)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/header");
        request.Headers.Add("X-Status", value);

        return await app.GetTestClient().SendAsync(request, AbortToken);
    }

    private static async Task<HttpResponseMessage> _PostRawAsync(WebApplication app, string contentType)
    {
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("Status=Active"));
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);

        return await app.GetTestClient().PostAsync("/form", content, AbortToken);
    }

    private static async Task _ShouldBeInvalidParameterAsync(HttpResponseMessage response, string parameter)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        var error = body.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("g:invalid_parameter_value");
        error.GetProperty("params").GetProperty("parameter").GetString().Should().Be(parameter);
    }

    private static Task<WebApplication> _StartAsync(
        bool readsQueryFirst = false,
        string? errorPage = null,
        string? replacedStatus = null
    ) => _StartAsync(JsonNamingPolicy.SnakeCaseLower, readsQueryFirst, errorPage, replacedStatus);

    private static async Task<WebApplication> _StartAsync(
        JsonNamingPolicy? naming,
        bool readsQueryFirst = false,
        string? errorPage = null,
        string? replacedStatus = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.AddAntiforgery();
        builder.Services.ConfigureHeadlessMinimalApi();

        if (naming is not null)
        {
            builder.Services.AddHeadlessEnumNaming(naming, EnumStorageNaming.MemberName);
        }

        builder.Services.AddSingleton<MatcherPolicy, ReplacingPolicy>();

        var app = builder.Build();

        if (errorPage is not null)
        {
            app.UseExceptionHandler(errorPage);
        }

        if (replacedStatus is not null)
        {
            app.Use(
                (context, next) =>
                {
                    context.Features.Set<IQueryFeature>(
                        new QueryFeature(
                            new QueryCollection(
                                new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
                                {
                                    ["status"] = replacedStatus,
                                }
                            )
                        )
                    );

                    return next(context);
                }
            );
        }

        if (readsQueryFirst)
        {
            app.Use(
                (context, next) =>
                {
                    context.Response.Headers["X-Query-Count"] = context.Request.Query.Count.ToString(
                        CultureInfo.InvariantCulture
                    );

                    return next(context);
                }
            );
        }

        app.UseAntiforgery();
        _Map(app);
        await app.StartAsync(AbortToken);

        return app;
    }

    private sealed class DynamicRoute : IDynamicEndpointMetadata
    {
        public bool IsDynamic => true;
    }

    private sealed class ReplacedRoute : IDynamicEndpointMetadata
    {
        public bool IsDynamic => true;
    }

    /// <summary>Picks the endpoint for each request, the way a dynamic page or a proxy route does.</summary>
    private sealed class ReplacingPolicy(EndpointDataSource endpoints) : MatcherPolicy, IEndpointSelectorPolicy
    {
        public override int Order => 0;

        public bool AppliesToEndpoints(IReadOnlyList<Endpoint> candidates) =>
            candidates.Any(x => x.Metadata.GetMetadata<ReplacedRoute>() is not null);

        public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
        {
            var replacement = endpoints
                .Endpoints.OfType<RouteEndpoint>()
                .Single(x => string.Equals(x.RoutePattern.RawText, "/replacement", StringComparison.Ordinal));

            for (var index = 0; index < candidates.Count; index++)
            {
                if (candidates[index].Endpoint.Metadata.GetMetadata<ReplacedRoute>() is not null)
                {
                    candidates.ReplaceEndpoint(index, replacement, candidates[index].Values);
                }
            }

            return Task.CompletedTask;
        }
    }

    private static void _Map(WebApplication app)
    {
        app.MapGet("/replaced", () => "original").WithMetadata(new ReplacedRoute());
        app.MapGet("/replacement", (NamedStatus status) => $"replacement:{status}");
        app.MapPost("/tree-form", ([FromForm] NamedTree tree) => string.Join(',', tree.All())).DisableAntiforgery();
        app.MapPost("/tree-list-form", ([FromForm] List<NamedTree> trees) =>
                string.Join(',', trees.SelectMany(x => x.All()))
            )
            .DisableAntiforgery();
        app.MapPost("/owned-tree-form", ([FromForm] NamedOwnedTree tree) =>
                $"{tree.Status},{tree.Owner?.Tree?.Owner?.Tree?.Status}"
            )
            .DisableAntiforgery();
        app.MapGet(
            "/array-and-scalar",
            ([FromQuery(Name = "s")] NamedStatus[] all, [FromQuery(Name = "s")] NamedStatus one) =>
                $"{string.Join('|', all)};{one}"
        );
        app.MapGet(
            "/scalar-and-array",
            ([FromQuery(Name = "s")] NamedStatus one, [FromQuery(Name = "s")] NamedStatus[] all) =>
                $"{string.Join('|', all)};{one}"
        );
        app.MapGet("/header-access", ([FromHeader(Name = "X-Access")] NamedAccess[] access) =>
            string.Join('|', access)
        );
        app.MapPost("/static-form", ([FromForm] NamedStatic value) => value.Status.ToString()).DisableAntiforgery();
        app.MapPost("/self-list-form", ([FromForm] NamedSelfList list) => list.Count).DisableAntiforgery();
        app.MapGet("/query", (NamedStatus? status) => status?.ToString() ?? "none");
        app.MapGet("/dynamic", (NamedStatus status) => status.ToString()).WithMetadata(new DynamicRoute());
        app.MapGet("/default", (NamedStatus status = NamedStatus.OnHold) => status.ToString());
        app.MapGet("/list", ([FromQuery] NamedStatus[] status) => string.Join('|', status));
        app.MapGet("/access", (NamedAccess access) => access.ToString());
        app.MapGet("/route/{status}", (NamedStatus status) => status.ToString());
        app.MapGet("/filter", ([AsParameters] NamedFilter filter) => $"{filter.Status}:{filter.Page}");
        app.MapGet("/header", ([FromHeader(Name = "X-Status")] NamedStatus? status) => status?.ToString() ?? "none");
        app.MapGet("/header-list", ([FromHeader(Name = "X-Status")] NamedStatus[] status) => string.Join('|', status));
        app.MapPost("/batch", (NamedStatus[] statuses) => string.Join('|', statuses));
        app.MapGet("/several-constructors", ([AsParameters] NamedSearch search) => $"{search.Status}");
        app.MapGet("/twice", (NamedStatus status, [FromQuery(Name = "STATUS")] NamedStatus again) =>
            $"{status},{again}"
        );
        app.MapGet("/two-enums", (NamedStatus value, [FromQuery(Name = "value")] NamedPhase phase) =>
            $"{value},{phase}"
        );
        app.MapGet("/two-enums-route/{value}", (NamedStatus value, [FromRoute(Name = "value")] NamedAlias alias) =>
            $"{value},{alias}"
        );
        app.MapGet(
            "/two-conflicting-enums/{value}",
            (NamedStatus value, [FromRoute(Name = "value")] NamedRenamedAlias alias) => $"{value},{alias}"
        );
        app.MapGet(
            "/two-casing-conflicting-route/{value}",
            (NamedStatus value, [FromRoute(Name = "value")] NamedLowercaseAlias alias) => $"{value},{alias}"
        );
        app.MapGet("/two-conflicting-query", (NamedStatus value, [FromQuery(Name = "value")] NamedRenamedAlias alias) =>
            $"{value},{alias}"
        );
        app.MapGet(
            "/two-conflicting-header",
            (
                [FromHeader(Name = "X-Status")] NamedStatus status,
                [FromHeader(Name = "X-Status")] NamedRenamedAlias alias
            ) => $"{status},{alias}"
        );
        app.MapPost(
                "/two-conflicting-plain-form",
                ([FromForm(Name = "value")] NamedStatus status, [FromForm(Name = "VALUE")] NamedRenamedAlias alias) =>
                    $"{status},{alias}"
            )
            .DisableAntiforgery();
        app.MapPost("/two-conflicting-nested-form", ([FromForm] NamedForm form, [FromForm] NamedRenamedForm other) =>
                $"{form.Status},{other.Status}"
            )
            .DisableAntiforgery();
        app.MapGet(
            "/flags-collection-and-scalar",
            (
                [FromHeader(Name = "X-Access")] NamedAccess[] list,
                [FromHeader(Name = "X-Access")] NamedAccessAlias all
            ) => $"{string.Join('|', list)};{all}"
        );
        app.MapPost("/root-enum-list-form", ([FromForm] List<NamedStatus> statuses) => string.Join('|', statuses))
            .DisableAntiforgery();
        app.MapGet(
            "/two-enums-header",
            (
                [FromHeader(Name = "X-Status")] NamedStatus status,
                [FromHeader(Name = "X-Status")] NamedAlias alias,
                [FromHeader(Name = "X-Status")] NamedPhase[] phases
            ) => $"{status},{alias},{string.Join('|', phases)}"
        );
        app.MapGet("/fail", string (NamedStatus status, [FromHeader(Name = "X-Status")] NamedStatus header) =>
            throw new InvalidOperationException($"{status},{header}")
        );
        app.MapGet("/failed", (NamedStatus status, [FromHeader(Name = "X-Status")] NamedStatus header) =>
            $"{status},{header}"
        );
        app.MapPost("/fail-form", string ([FromForm] NamedStatus status) =>
                throw new InvalidOperationException($"{status}")
            )
            .DisableAntiforgery();
        app.MapPost("/failed-form", ([FromForm] NamedStatus status) => status.ToString()).DisableAntiforgery();
        app.MapGet("/null-key", (NamedStatus status, HttpRequest request) =>
        {
            try
            {
                return $"{status}:{request.Query[null!]}";
            }
            catch (ArgumentNullException)
            {
                return nameof(ArgumentNullException);
            }
        });
        app.MapGet("/link", (NamedStatus status, HttpRequest request) => $"{status} {request.QueryString}");
        app.MapGet("/view", (NamedStatus status, NamedStatus other, HttpRequest request) =>
            $"{status}|{other}|{string.Join(',', request.Query.Select(x => $"{x.Key}={x.Value}"))}"
        );
        app.MapGet("/replaced-query", (NamedStatus status, HttpRequest request) =>
        {
            request.QueryString = new QueryString("?code=404");

            var first = request.Query["code"];
            request.Query = new QueryCollection(
                new Dictionary<string, StringValues>(StringComparer.Ordinal) { ["code"] = "500" }
            );

            return $"{status} then {first} then {request.Query["code"]}";
        });
        app.MapPost("/record-form", ([FromForm] NamedRecordForm form) => $"{form.Name}:{form.Status}")
            .DisableAntiforgery();
        app.MapPost("/map-form", ([FromForm] NamedMapForm form) =>
                $"{string.Join(',', form.ByName.Select(x => $"{x.Key}={x.Value}"))};{string.Join(',', form.Set)};{form.Renamed}"
            )
            .DisableAntiforgery();
        app.MapPost("/root-list-form", ([FromForm] List<NamedLine> lines) =>
                string.Join(',', lines.Select(x => x.Status))
            )
            .DisableAntiforgery();
        app.MapPost("/form", ([FromForm] NamedForm form) =>
                $"{form.Status};{string.Join(',', form.Statuses)};{string.Join(',', form.Lines.Select(x => x.Status))}"
            )
            .DisableAntiforgery();
        app.MapPost("/upload", ([FromForm] NamedStatus status, IFormFile file) =>
                string.Create(CultureInfo.InvariantCulture, $"{status}:{file.Length}")
            )
            .DisableAntiforgery();
        app.MapPost("/protected-form", ([FromForm] NamedStatus status) => status.ToString());
        app.MapPost("/body", (NamedBody body) => body);
        app.MapGroup("/surface")
            .RejectEnumNumbers()
            .MapGet("/query", (NamedStatus? status) => status?.ToString() ?? "none");
        app.MapGet("/shared/{status}", (NamedStatus status) => $"get:{status}");
        app.MapPost("/shared/{status}", (string status) => $"post:{status}");
    }
}

#pragma warning disable CA1008 // Deliberate: the case under test is an enum with no zero member, as many application enums start at 1.
public enum NamedStatus
{
    Active = 1,
    InActive = 2,

    [System.Text.Json.Serialization.JsonStringEnumMemberName("on-hold")]
    OnHold = 3,
}
#pragma warning restore CA1008

public enum NamedAlias
{
    [System.Text.Json.Serialization.JsonStringEnumMemberName("in_active")]
    InActive = 0,
    Active = 1,
}

public enum NamedRenamedAlias
{
    [System.Text.Json.Serialization.JsonStringEnumMemberName("in_active")]
    Disabled = 0,
    Active = 1,
}

public enum NamedLowercaseAlias
{
    [System.Text.Json.Serialization.JsonStringEnumMemberName("in_active")]
    Inactive = 0,
    Active = 1,
}

public enum NamedPhase
{
    InActive = 0,
    Active = 1,
}

[Flags]
public enum NamedAccess
{
    None = 0,
    CanRead = 1,
    CanWrite = 2,
}

[Flags]
public enum NamedAccessAlias
{
    None = 0,
    CanRead = 1,
    CanWrite = 2,
}

public sealed class NamedRenamedForm
{
    public NamedRenamedAlias? Status { get; set; }
}

public sealed record NamedFilter(NamedStatus? Status, int Page = 1);

public sealed record NamedBody(NamedStatus Status);

public sealed class NamedForm
{
    public NamedStatus? Status { get; set; }

    public List<NamedStatus> Statuses { get; set; } = [];

    public List<NamedLine> Lines { get; set; } = [];
}

public sealed record NamedRecordForm(string Name)
{
    public NamedStatus Status { get; init; }
}

public sealed class NamedMapForm
{
    public Dictionary<string, NamedStatus> ByName { get; set; } = [];

    public HashSet<NamedStatus> Set { get; set; } = [];

    [System.Runtime.Serialization.DataMember(Name = "renamed")]
    public NamedStatus? Renamed { get; set; }
}

/// <summary>ASP.NET Core picks the parameterless constructor and sets the properties.</summary>
public sealed class NamedSearch
{
    public NamedSearch() { }

    public NamedSearch(int page) => Page = page;

    public int? Page { get; set; }

    public NamedStatus? Status { get; set; }
}

public sealed class NamedTree
{
    public NamedStatus? Status { get; set; }

    public string? ChildrenStatus { get; set; }

    public List<NamedTree>? Children { get; set; }

    /// <summary>The statuses that are set, outer levels first.</summary>
    public IEnumerable<NamedStatus> All() =>
        [.. Status is { } status ? (NamedStatus[])[status] : [], .. (Children ?? []).SelectMany(x => x.All())];
}

/// <summary>Contains itself through another type.</summary>
public sealed class NamedOwnedTree
{
    public NamedStatus? Status { get; set; }

    public NamedTreeOwner? Owner { get; set; }
}

public sealed class NamedTreeOwner
{
    public NamedOwnedTree? Tree { get; set; }
}

public sealed class NamedStatic
{
    public static NamedStatus Default { get; set; } = NamedStatus.Active;

    public NamedStatus Status { get; set; }
}

public sealed class NamedSelfList : List<NamedSelfList>;

public sealed class NamedLine
{
    public NamedStatus Status { get; set; }
}
