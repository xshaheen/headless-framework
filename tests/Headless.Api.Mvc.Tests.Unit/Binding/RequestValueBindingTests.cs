// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Serialization;
using Headless.Api;
using Headless.Context;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Binding;

/// <summary>
/// Pins how an MVC action binds an enum outside the body (by name in any casing, never by number) and what a value that
/// cannot be bound answers (400 naming it, instead of running the action with the default).
/// </summary>
public sealed class RequestValueBindingTests : TestBase
{
    [Theory]
    [InlineData("active")]
    [InlineData("Active")]
    [InlineData("ACTIVE")]
    public async Task should_bind_an_enum_query_value_by_name_in_any_casing(string value)
    {
        await using var app = await _StartAsync();

        var status = await app.GetTestClient().GetStringAsync($"/bindings/query?status={value}", AbortToken);

        status.Should().Be("Active");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("-1")]
    [InlineData("bogus")]
    // A [JsonStringEnumMemberName] alias binds only from the body.
    [InlineData("on-hold")]
    public async Task should_answer_400_naming_the_parameter_when_an_enum_query_value_is_not_a_name(string value)
    {
        await using var app = await _StartAsync();

        using var response = await app.GetTestClient().GetAsync($"/bindings/query?status={value}", AbortToken);

        await _ShouldBeInvalidParameterAsync(response, "status");
    }

    [Fact]
    public async Task should_answer_400_when_a_non_flags_enum_combines_names_into_an_undefined_value()
    {
        await using var app = await _StartAsync();

        using var response = await app.GetTestClient().GetAsync("/bindings/state?state=Pending,Cancelled", AbortToken);

        await _ShouldBeInvalidParameterAsync(response, "state");
    }

    [Fact]
    public async Task should_localize_problem_detail_for_invalid_parameter_when_custom_localizer_is_registered()
    {
        var localizer = Substitute.For<IErrorDescriptionLocalizer>();
        localizer
            .Localize(Arg.Is<Headless.Primitives.Error>(e => e.Code == "g:invalid_parameter_value"))
            .Returns("Localized invalid parameter.");
        await using var app = await _StartAsync(configureServices: services => services.AddSingleton(localizer));

        using var response = await app.GetTestClient().GetAsync("/bindings/query?status=1", AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("detail").GetString().Should().Be("Localized invalid parameter.");
        body.RootElement.GetProperty("error")
            .GetProperty("message")
            .GetString()
            .Should()
            .Be("Localized invalid parameter.");
    }

    [Fact]
    public async Task should_leave_an_omitted_enum_query_value_null()
    {
        await using var app = await _StartAsync();

        var status = await app.GetTestClient().GetStringAsync("/bindings/query", AbortToken);

        status.Should().Be("none");
    }

    [Fact]
    public async Task should_bind_an_aliased_member_by_its_name_and_a_flags_combination()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        (await client.GetStringAsync("/bindings/query?status=onhold", AbortToken)).Should().Be("OnHold");
        (await client.GetStringAsync("/bindings/access?access=read,Write", AbortToken)).Should().Be("Read, Write");
    }

    [Fact]
    public async Task should_answer_400_when_a_flags_combination_mixes_in_a_number()
    {
        await using var app = await _StartAsync();

        // MVC's own enum converter would bind this as Read, Write.
        using var response = await app.GetTestClient().GetAsync("/bindings/access?access=Read,2", AbortToken);

        await _ShouldBeInvalidParameterAsync(response, "access");
    }

    [Fact]
    public async Task should_bind_an_enum_form_field_by_name_and_reject_its_number()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        using var nameForm = new FormUrlEncodedContent([new("Status", "inactive")]);
        using var byName = await client.PostAsync("/bindings/form", nameForm, AbortToken);
        (await byName.Content.ReadAsStringAsync(AbortToken)).Should().Be("Inactive");

        using var numberForm = new FormUrlEncodedContent([new("Status", "2")]);
        using var byNumber = await client.PostAsync("/bindings/form", numberForm, AbortToken);
        await _ShouldBeInvalidParameterAsync(byNumber, "Status");
    }

    [Fact]
    public async Task should_answer_400_when_a_number_query_value_is_not_a_number()
    {
        await using var app = await _StartAsync();

        using var response = await app.GetTestClient().GetAsync("/bindings/page?index=abc", AbortToken);

        await _ShouldBeInvalidParameterAsync(response, "index");
    }

    [Fact]
    public async Task should_bind_a_json_body_enum_by_name_and_answer_the_bad_request_problem_for_its_number()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        using var byName = await client.PostAsJsonAsync("/bindings/body", new { status = "active" }, AbortToken);
        (await byName.Content.ReadAsStringAsync(AbortToken)).Should().Be("Active");

        // A body that does not read is not a parameter value; a Minimal API endpoint answers the same problem.
        using var byNumber = await client.PostAsJsonAsync("/bindings/body", new { status = 1 }, AbortToken);
        byNumber.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await byNumber.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("title")
            .GetString()
            .Should()
            .Be(HeadlessProblemDetailsConstants.Titles.BadRequest);
        body.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("g:invalid_request");
    }

    [Fact]
    public async Task should_bind_an_enum_header_value_by_name_and_reject_its_number()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        using var byName = new HttpRequestMessage(HttpMethod.Get, "/bindings/header");
        byName.Headers.Add("X-Status", "inactive");
        using var named = await client.SendAsync(byName, AbortToken);
        (await named.Content.ReadAsStringAsync(AbortToken)).Should().Be("Inactive");

        using var byNumber = new HttpRequestMessage(HttpMethod.Get, "/bindings/header");
        byNumber.Headers.Add("X-Status", "2");
        using var numbered = await client.SendAsync(byNumber, AbortToken);
        await _ShouldBeInvalidParameterAsync(numbered, "X-Status");
    }

    [Fact]
    public async Task should_bind_an_enum_route_value_by_name_and_reject_its_number()
    {
        await using var app = await _StartAsync();
        var client = app.GetTestClient();

        (await client.GetStringAsync("/bindings/route/OnHold", AbortToken)).Should().Be("OnHold");

        using var byNumber = await client.GetAsync("/bindings/route/3", AbortToken);
        await _ShouldBeInvalidParameterAsync(byNumber, "status");
    }

    [Fact]
    public async Task should_use_an_explicit_model_binder_over_the_enum_binder()
    {
        await using var app = await _StartAsync();

        var status = await app.GetTestClient().GetStringAsync("/bindings/custom?status=active", AbortToken);

        status.Should().Be("OnHold");
    }

    [Theory]
    [InlineData("query?status=INACTIVE", "Inactive")]
    [InlineData("query?status=on-hold", "OnHold")]
    [InlineData("query", "none")]
    [InlineData("query?status=", "none")]
    [InlineData("access?access=read,WRITE", "Read, Write")]
    [InlineData("access?access=read&access=WRITE", "Read, Write")]
    [InlineData("access?access=read,&access=WRITE", "Read, Write")]
    [InlineData("list?status=ACTIVE&status=on-hold", "Active|OnHold")]
    [InlineData("route/on-hold", "OnHold")]
    [InlineData("map?map[on-hold]=a&map[ACTIVE]=b", "Active=b|OnHold=a")]
    [InlineData("map?map[0].Key=on-hold&map[0].Value=a", "OnHold=a")]
    [InlineData("map", "")]
    [InlineData("service", "OnHold=registered")]
    // An explicit [ModelBinder] wins over the naming too.
    [InlineData("custom?status=anything", "OnHold")]
    public async Task should_bind_the_spelling_of_the_host_naming(string url, string expected)
    {
        await using var app = await _StartAsync(JsonNamingPolicy.SnakeCaseUpper);

        (await app.GetTestClient().GetStringAsync($"/bindings/{url}", AbortToken)).Should().Be(expected);
    }

    [Theory]
    [InlineData("query?status=1", "status")]
    [InlineData("query?status=bogus", "status")]
    [InlineData("query?status=ACTIVE&status=2", "status")]
    [InlineData("access?access=read&access=2", "access")]
    [InlineData("access?access=read&access=%20", "access")]
    [InlineData("access?access=&access=read", "access")]
    // The naming spells this member on-hold.
    [InlineData("query?status=OnHold", "status")]
    [InlineData("access?access=read,2", "access")]
    [InlineData("route/3", "status")]
    [InlineData("map?map[3]=a", "map[3]")]
    [InlineData("map?map[bogus]=a", "map[bogus]")]
    public async Task should_answer_400_for_a_value_the_host_naming_does_not_know(string url, string parameter)
    {
        await using var app = await _StartAsync(JsonNamingPolicy.SnakeCaseUpper);

        using var response = await app.GetTestClient().GetAsync($"/bindings/{url}", AbortToken);

        await _ShouldBeInvalidParameterAsync(response, parameter);
    }

    [Fact]
    public async Task should_bind_a_form_field_and_a_header_by_the_host_naming()
    {
        await using var app = await _StartAsync(JsonNamingPolicy.SnakeCaseUpper);
        var client = app.GetTestClient();

        using var form = new FormUrlEncodedContent([new("Status", "on-hold")]);
        using var posted = await client.PostAsync("/bindings/form", form, AbortToken);
        (await posted.Content.ReadAsStringAsync(AbortToken)).Should().Be("OnHold");

        using var named = new HttpRequestMessage(HttpMethod.Get, "/bindings/header");
        named.Headers.Add("X-Status", "on-hold");
        using var bound = await client.SendAsync(named, AbortToken);
        (await bound.Content.ReadAsStringAsync(AbortToken)).Should().Be("OnHold");

        using var numbered = new HttpRequestMessage(HttpMethod.Get, "/bindings/header");
        numbered.Headers.Add("X-Status", "3");
        using var refused = await client.SendAsync(numbered, AbortToken);
        await _ShouldBeInvalidParameterAsync(refused, "X-Status");
    }

    private static async Task _ShouldBeInvalidParameterAsync(HttpResponseMessage response, string parameter)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        var error = body.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("g:invalid_parameter_value");
        error.GetProperty("params").GetProperty("parameter").GetString().Should().Be(parameter);
    }

    private static async Task<WebApplication> _StartAsync(
        JsonNamingPolicy? enumNaming = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHeadlessProblemDetails();
        builder
            .Services.AddControllers()
            .ConfigureApplicationPartManager(manager =>
            {
                manager.ApplicationParts.Clear();
                manager.FeatureProviders.Add(new BindingsControllerFeature());
            });
        builder.Services.ConfigureHeadlessMvc();
        builder.Services.AddSingleton<IDictionary<MemberStatus, string>>(
            new Dictionary<MemberStatus, string> { [MemberStatus.OnHold] = "registered" }
        );

        if (enumNaming is not null)
        {
            builder.Services.AddHeadlessEnumNaming(enumNaming, EnumStorageNaming.MemberName);
        }

        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync(AbortToken);

        return app;
    }

    private sealed class BindingsControllerFeature : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(BindingsController).GetTypeInfo());
    }
}

#pragma warning disable CA1008 // Deliberate: the case under test is an enum with no zero member, as many application enums start at 1.
public enum MemberStatus
{
    Active = 1,
    Inactive = 2,

    [JsonStringEnumMemberName("on-hold")]
    OnHold = 3,
}
#pragma warning restore CA1008

#pragma warning disable CA1008 // Deliberate: non-flags enum with power-of-two values so bitwise OR produces an undefined value.
public enum OrderState
{
    Pending = 1,
    Paid = 2,
    Cancelled = 4,
}
#pragma warning restore CA1008

[Flags]
public enum Access
{
    None = 0,
    Read = 1,
    Write = 2,
}

public sealed class StatusForm
{
    public MemberStatus? Status { get; init; }
}

public sealed record StatusBody(MemberStatus Status);

[NonController]
[ApiController]
[Route("bindings")]
public sealed class BindingsController : ControllerBase
{
    [HttpGet("query")]
    public string Query([FromQuery] MemberStatus? status) => status?.ToString() ?? "none";

    [HttpGet("state")]
    public string State([FromQuery] OrderState? state) => state?.ToString() ?? "none";

    [HttpGet("access")]
    public string Flags([FromQuery] Access access) => access.ToString();

    [HttpGet("list")]
    public string List([FromQuery] MemberStatus[] status) => string.Join('|', status);

    [HttpGet("map")]
    public string Map([FromQuery] Dictionary<MemberStatus, string> map) =>
        string.Join('|', map.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value}"));

    [HttpGet("service")]
    public string Service([FromServices] IDictionary<MemberStatus, string> names) =>
        string.Join('|', names.Select(x => $"{x.Key}={x.Value}"));

    [HttpGet("page")]
    public string Page([FromQuery] int index) => index.ToString(CultureInfo.InvariantCulture);

    [HttpPost("form")]
    public string Form([FromForm] StatusForm form) => form.Status?.ToString() ?? "none";

    [HttpPost("body")]
    public string Body(StatusBody body) => body.Status.ToString();

    [HttpGet("header")]
    public string Header([FromHeader(Name = "X-Status")] MemberStatus? status) => status?.ToString() ?? "none";

    [HttpGet("route/{status}")]
    public string Route([FromRoute] MemberStatus status) => status.ToString();

    [HttpGet("custom")]
    public string Custom([FromQuery, ModelBinder(typeof(OnHoldBinder))] MemberStatus status) => status.ToString();
}

/// <summary>Binds every value as <see cref="MemberStatus.OnHold"/>, so a test can tell it ran.</summary>
public sealed class OnHoldBinder : IModelBinder
{
    public Task BindModelAsync(ModelBindingContext bindingContext)
    {
        bindingContext.Result = ModelBindingResult.Success(MemberStatus.OnHold);

        return Task.CompletedTask;
    }
}
