// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Headless.Testing.AspNetCore;
using Headless.Testing.AspNetCore.Tests.TestHost;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class EndpointBindingAssertionsTests : TestBase
{
    [Fact]
    public async Task should_name_a_default_that_never_applies_with_its_endpoint_and_fix()
    {
        await using var app = await _StartAsync(static app =>
            app.MapGet("/orders", ([AsParameters] DefaultedPage page) => page.Size)
        );

        _Failure(app)
            .Should()
            .Contain("1 declaration(s)")
            .And.Contain(
                "'DefaultedPage.Size' has a default that never applies: a request without the value answers 400"
            )
            .And.Contain("Declare it nullable without a default and apply the default where the value is read")
            .And.Contain("Used by GET /orders.");
    }

    [Fact]
    public async Task should_report_every_kind_of_default_and_say_what_a_missing_value_does()
    {
        await using var app = await _StartAsync(static app =>
            app.MapGet("/orders", ([AsParameters] DefaultedQuery query) => query.Search)
        );

        _Failure(app)
            .Should()
            .Contain("4 declaration(s)")
            .And.Contain(
                "'DefaultedQuery.Size' has a default that never applies: a request without the value binds null"
            )
            .And.Contain("'DefaultedQuery.Zero' has a default")
            .And.Contain(
                "'DefaultedQuery.Search' has a default that never applies: a request without the value answers 400"
            )
            .And.Contain("'DefaultedQuery.Tags' has a default");
    }

    [Fact]
    public async Task should_find_the_type_behind_a_method_group_a_generic_wrapper_and_another_project()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/method-group", _HandlePage);
            app.MapGet("/generic", _Handle<DefaultedPage>);
            app.MapGet("/other-project", _Handle<TestHostPage>);
        });

        _Failure(app)
            .Should()
            .Contain("2 declaration(s)")
            .And.Contain("Used by GET /generic; GET /method-group.")
            .And.Contain("'TestHostPage.Size' has a default")
            .And.Contain("Used by GET /other-project.");
    }

    [Fact]
    public async Task should_report_a_type_it_cannot_create_as_unchecked()
    {
        await using var app = await _StartAsync(static app =>
            app.MapGet("/orders", ([AsParameters] BrokenPage page) => page.Size)
        );

        _Failure(app).Should().Contain("'BrokenPage' could not be created, so its defaults are unchecked: No clock.");
    }

    [Fact]
    public async Task should_report_a_sequence_that_binds_from_services()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/parameter", (IEnumerable<int> ids) => ids.Count());
            app.MapGet("/member", ([AsParameters] SequencePage page) => page.Tags.Count());
            app.MapGet("/services", (IEnumerable<IGreeter> greeters) => greeters.Count());
        });

        _Failure(app)
            .Should()
            .Contain("2 declaration(s)")
            .And.Contain("Parameter 'ids' is an IEnumerable<Int32>")
            .And.Contain("'SequencePage.Tags' is an IEnumerable<String>")
            .And.Contain("Declare it as String[].")
            .And.NotContain("greeters");
    }

    [Fact]
    public async Task should_report_an_array_read_from_the_body_until_it_names_its_source()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapPost("/inferred", (int[] ids) => ids.Length);
            app.MapPost("/inferred-member", ([AsParameters] ArrayPage page) => page.Tags.Length);
            app.MapPost("/query", ([FromQuery] int[] ids) => ids.Length);
            app.MapPost("/body", ([FromBody] int[] ids) => ids.Length);
            app.MapPost("/lines", (OrderLine[] lines) => lines.Length);
            app.MapGet("/get", (int[] ids) => ids.Length);
        });

        _Failure(app)
            .Should()
            .Contain("2 declaration(s)")
            .And.Contain("Parameter 'ids' is an array without a source")
            .And.Contain("Used by POST /inferred.")
            .And.Contain("'ArrayPage.Tags' is an array without a source")
            .And.Contain("Used by POST /inferred-member.");
    }

    [Fact]
    public async Task should_report_a_required_nullable_member_of_a_form_at_any_depth()
    {
        await using var app = await _StartAsync(static app =>
            app.MapPost("/profile", ([FromForm] ProfileForm profile) => profile.Name)
        );

        _Failure(app)
            .Should()
            .Contain("4 declaration(s)")
            .And.Contain("'ProfileForm.Nickname' is required and nullable")
            .And.Contain("'ProfileAddress.City' is required and nullable")
            .And.Contain("'ProfileContact.Phone' is required and nullable")
            .And.Contain("'ProfileBadge.Label' is required and nullable");
    }

    [Fact]
    public async Task should_report_an_optional_constructor_parameter_of_a_form_once_at_any_depth()
    {
        await using var app = await _StartAsync(static app =>
            app.MapPost("/visit", ([FromForm] VisitForm visit) => visit.Name)
        );

        _Failure(app)
            .Should()
            .Contain("4 declaration(s)")
            .And.Contain("'VisitForm.Nickname' is an optional constructor parameter of a form type")
            .And.Contain("'VisitForm.Guests' is an optional constructor parameter of a form type")
            .And.Contain("'VisitStop.Note' is an optional constructor parameter of a form type")
            .And.Contain("'VisitGuide.phone' is an optional constructor parameter of a form type")
            .And.Contain("Declare it as a nullable property")
            .And.Contain("Used by POST /visit.");
    }

    [Fact]
    public async Task should_report_a_nullable_struct_that_a_form_never_fills()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapPost("/place", ([FromForm] PlaceForm place) => place.Location is null ? "null" : "filled")
                .DisableAntiforgery();
            app.MapPost("/fixed", ([FromForm] FixedPlaceForm place) => $"{place.Location.X},{place.Location.Y}")
                .DisableAntiforgery();
        });
        using var filled = new FormUrlEncodedContent(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Name"] = "Home",
                ["Location.X"] = "1",
                ["Location.Y"] = "2",
            }
        );
        using var filledAgain = new FormUrlEncodedContent(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Location.X"] = "1", ["Location.Y"] = "2" }
        );

        using var nullable = await app.GetTestClient().PostAsync("/place", filled, AbortToken);
        using var plain = await app.GetTestClient().PostAsync("/fixed", filledAgain, AbortToken);

        (await nullable.Content.ReadAsStringAsync(AbortToken)).Should().Be("null");
        (await plain.Content.ReadAsStringAsync(AbortToken)).Should().Be("1,2");
        _Failure(app)
            .Should()
            .Contain("2 declaration(s)")
            .And.Contain("'PlaceForm.Location' holds a nullable struct, Point?, which ASP.NET Core never fills")
            .And.Contain("'PlaceForm.Stops' holds a nullable struct, Point?")
            .And.Contain("Declare Point as a class, or the value as non-nullable.");
    }

    [Fact]
    public async Task should_look_inside_a_collection_subclass_of_a_form()
    {
        await using var app = await _StartAsync(static app =>
            app.MapPost("/visits", ([FromForm] VisitBook book) => book.Stops?.Count ?? 0)
        );

        _Failure(app)
            .Should()
            .Contain("1 declaration(s)")
            .And.Contain("'VisitStop.Note' is an optional constructor parameter of a form type");
    }

    [Fact]
    public async Task should_pass_types_that_bind_as_declared()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/optional", ([AsParameters] OptionalPage page) => page.Size);
            app.MapGet("/positional", ([AsParameters] PositionalPage page) => page.Size);
            app.MapGet("/services", ([AsParameters] ServicePage page) => page.Greeter.GetType().Name);
            app.MapPost("/body", (DefaultedPage page) => page.Size);
            app.MapPost("/form", ([FromForm] RequiredForm form) => form.Name);
            app.MapGet("/raw", static (HttpContext context) => context.Response.WriteAsync("ok"));
        });

        var act = () => EndpointBindingAssertions.ShouldBindAsDeclared(app.Services);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_skip_mvc_actions()
    {
        await using var app = await _StartAsync(static app => app.MapControllers());

        app.Services.GetRequiredService<EndpointDataSource>().Endpoints.Should().NotBeEmpty();
        var act = () => EndpointBindingAssertions.ShouldBindAsDeclared(app.Services);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_fail_for_a_host_that_maps_no_endpoint()
    {
        await using var app = await _StartAsync(static _ => { });

        _Failure(app).Should().Contain("its EndpointDataSource lists none").And.Contain("Start the host");
    }

    [Fact]
    public void should_reject_null_services()
    {
        var act = () => EndpointBindingAssertions.ShouldBindAsDeclared(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    private static string _Failure(WebApplication app)
    {
        var act = () => EndpointBindingAssertions.ShouldBindAsDeclared(app.Services);

        return act.Should().Throw<Exception>().Which.Message;
    }

    private static async Task<WebApplication> _StartAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAntiforgery();
        builder.Services.AddSingleton<IGreeter, Greeter>();
        builder.Services.AddControllers().AddApplicationPart(typeof(DefaultedPageController).Assembly);

        var app = builder.Build();
        map(app);
        await app.StartAsync(AbortToken);

        return app;
    }

    private static int _HandlePage([AsParameters] DefaultedPage page) => page.Size;

    private static string _Handle<T>([AsParameters] T request)
        where T : class => request.ToString() ?? "";

    public interface IGreeter;

    private sealed class Greeter : IGreeter;

    public sealed class DefaultedPage
    {
        public int Size { get; init; } = 10;
    }

    private sealed class DefaultedQuery
    {
        public int? Size { get; init; } = 10;

        public int? Zero { get; init; } = 0;

        public string Search { get; init; } = "";

        public string[] Tags { get; init; } = ["new"];
    }

    private sealed class BrokenPage
    {
        public BrokenPage()
        {
            throw new InvalidOperationException("No clock.");
        }

        public int? Size { get; init; }
    }

    private sealed class SequencePage
    {
        public IEnumerable<string> Tags { get; init; } = null!;
    }

    private sealed class ArrayPage
    {
        public string[] Tags { get; init; } = [];
    }

    private sealed record OrderLine(string Sku);

    private sealed class ProfileForm
    {
        public required string Name { get; init; }

        public required string? Nickname { get; init; }

        public List<ProfileAddress> Addresses { get; init; } = [];

        public Dictionary<string, List<ProfileContact[]>> Contacts { get; init; } = [];

        public ImmutableArray<ProfileBadge> Badges { get; init; }
    }

    private sealed class ProfileBadge
    {
        public required string? Label { get; init; }
    }

    private sealed class ProfileContact
    {
        public required string? Phone { get; init; }
    }

    private sealed class ProfileAddress
    {
        public required string? City { get; init; }

        public string? Street { get; init; }

        public ProfileAddress? Billing { get; init; }
    }

    private sealed record VisitForm(string Name, string? Nickname, VisitStop[] Stops, VisitGuide Guide, int Guests = 1);

    private sealed record VisitStop(string City, string? Note);

    private sealed class VisitGuide(string? phone)
    {
        public string? Contact => phone;
    }

    private sealed class PlaceForm
    {
        public string? Name { get; init; }

        public Point? Location { get; init; }

        public List<Point?>? Stops { get; init; }
    }

    private sealed class FixedPlaceForm
    {
        public Point Location { get; init; }
    }

    [StructLayout(LayoutKind.Auto)]
    private record struct Point(int X, int Y);

    private sealed class VisitBook
    {
        public VisitStops? Stops { get; init; }

        public VisitIndex? Index { get; init; }

        public VisitGroups? Groups { get; init; }
    }

    private sealed class VisitStops : List<VisitStop>;

    private sealed class VisitIndex : Dictionary<string, VisitStop>;

    private sealed class VisitGroups : List<VisitGroups>;

    private sealed record RequiredForm(string Name, int Count)
    {
        public string? Note { get; init; }
    }

    private sealed class OptionalPage
    {
        public int? Size { get; init; }

        public int Offset { get; init; }

        public required string Search { get; init; }

        public string[] Tags { get; init; } = [];
    }

    private sealed record PositionalPage(int Size = 10, string? Search = null);

    private sealed class ServicePage
    {
        public IGreeter Greeter { get; init; } = new Greeter();
    }
}

[ApiController]
[Route("mvc/pages")]
public sealed class DefaultedPageController : ControllerBase
{
    [HttpGet]
    public int Get([FromQuery] EndpointBindingAssertionsTests.DefaultedPage page, IEnumerable<string> tags) =>
        page.Size + tags.Count();
}
