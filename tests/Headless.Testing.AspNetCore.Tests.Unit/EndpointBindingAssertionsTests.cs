// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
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
    public async Task should_look_inside_a_form_member_that_only_has_a_try_parse_method()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapPost("/trip", ([FromForm] TripForm trip) => $"{trip.Days?.From}").DisableAntiforgery();
            app.MapPost("/days", ([FromForm] DayRange days) => $"{days.From}").DisableAntiforgery();
        });
        using var partial = _Form(("Days.To", "2"));
        using var filled = _Form(("Days.From", "1"), ("Days.To", "2"));
        using var single = _Form(("days", "7"));

        using var withoutFrom = await app.GetTestClient().PostAsync("/trip", partial, AbortToken);
        using var withDays = await app.GetTestClient().PostAsync("/trip", filled, AbortToken);
        using var asParameter = await app.GetTestClient().PostAsync("/days", single, AbortToken);

        withoutFrom.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await withDays.Content.ReadAsStringAsync(AbortToken)).Should().Be("1");
        (await asParameter.Content.ReadAsStringAsync(AbortToken)).Should().Be("7");
        _Failure(app)
            .Should()
            .Contain("3 declaration(s)")
            .And.Contain("'DayRange.From' is an optional constructor parameter of a form type")
            .And.Contain("'DayRange.To' is an optional constructor parameter of a form type")
            .And.Contain("'TripForm.Spot' holds a nullable struct, Spot?")
            .And.Contain("Used by POST /trip.")
            .And.NotContain("/days");
    }

    [Fact]
    public async Task should_pass_a_form_member_that_implements_its_parser_explicitly()
    {
        await using var app = await _StartAsync(static app =>
            app.MapPost("/coupon", ([FromForm] CouponForm form) => $"{form.Code?.Value},{form.Backup.Value}")
                .DisableAntiforgery()
        );
        using var filled = _Form(("Code", "abc"), ("Backup", "def"));

        using var response = await app.GetTestClient().PostAsync("/coupon", filled, AbortToken);
        var act = () => EndpointBindingAssertions.ShouldBindAsDeclared(app.Services);

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("abc,def");
        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_name_a_form_member_type_nested_in_a_generic_type()
    {
        await using var app = await _StartAsync(static app =>
            app.MapPost("/envelope", ([FromForm] EnvelopeForm form) => form.Item?.Note ?? "")
        );

        _Failure(app)
            .Should()
            .Contain("2 declaration(s)")
            .And.Contain("'Item.Label' is required and nullable")
            .And.Contain("'Envelope<Int32>.Label' is required and nullable");
    }

    [Fact]
    public async Task should_skip_a_form_member_that_binding_ignores()
    {
        await using var app = await _StartAsync(static app =>
            app.MapPost("/ignored", ([FromForm] IgnoringForm form) => form.Name ?? "")
        );

        var act = () => EndpointBindingAssertions.ShouldBindAsDeclared(app.Services);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_report_a_form_type_that_cannot_be_created()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapPost("/ambiguous", ([FromForm] AmbiguousForm? form) => form is null ? "null" : "bound")
                .DisableAntiforgery();
            app.MapPost("/interface", ([FromForm] InterfaceForm? form) => form is null ? "null" : "bound")
                .DisableAntiforgery();
            app.MapPost("/hidden", ([FromForm] HiddenForm? form) => form is null ? "null" : "bound")
                .DisableAntiforgery();
            app.MapPost("/root", ([FromForm] Shape? form) => form is null ? "null" : "bound").DisableAntiforgery();
        });

        foreach (var path in new[] { "/ambiguous", "/interface", "/hidden", "/root" })
        {
            using var filled = _Form(("Name", "a"));
            using var response = await app.GetTestClient().PostAsync(path, filled, AbortToken);

            (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("null", path);
        }

        _Failure(app)
            .Should()
            .Contain("4 declaration(s)")
            .And.Contain("'AmbiguousForm.Owner' holds TwoWays, which ASP.NET Core cannot create from a form")
            .And.Contain("'InterfaceForm.Owner' holds IGreeter,")
            .And.Contain("'HiddenForm.Owner' holds Hidden,")
            .And.Contain("Parameter 'form' holds Shape,")
            .And.Contain("so the whole form binds null without an error")
            .And.Contain("Declare a class with exactly one public constructor.");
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

    private static FormUrlEncodedContent _Form(params (string Name, string Value)[] fields) =>
        new(fields.Select(static x => KeyValuePair.Create(x.Name, x.Value)));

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

    private sealed class TripForm
    {
        public string? Name { get; init; }

        public DayRange? Days { get; init; }

        public Spot? Spot { get; init; }
    }

    private sealed record DayRange(int? From, int? To)
    {
        public static bool TryParse(string? value, out DayRange? result)
        {
            result = int.TryParse(value, CultureInfo.InvariantCulture, out var day) ? new DayRange(day, day) : null;

            return result is not null;
        }
    }

    [StructLayout(LayoutKind.Auto)]
    private record struct Spot(int X, int Y)
    {
        public static bool TryParse(string? value, out Spot result)
        {
            result = default;

            return value is null;
        }
    }

    private sealed class CouponForm
    {
        public Coupon? Code { get; init; }

        public Coupon Backup { get; init; }
    }

    private readonly record struct Coupon(string? Value = null) : IParsable<Coupon>
    {
        static Coupon IParsable<Coupon>.Parse(string s, IFormatProvider? provider) => new(s);

        static bool IParsable<Coupon>.TryParse(string? s, IFormatProvider? provider, out Coupon result)
        {
            result = new Coupon(s);

            return true;
        }
    }

    private sealed class EnvelopeForm
    {
        public Envelope<int>.Item? Item { get; init; }

        public Envelope<int>? Whole { get; init; }
    }

    private sealed class Envelope<T>
    {
        public T? Value { get; init; }

        public required string? Label { get; init; }

        public sealed class Item
        {
            public string? Note { get; init; }

            public required string? Label { get; init; }
        }
    }

    private sealed class IgnoringForm
    {
        public string? Name { get; init; }

        [IgnoreDataMember]
        public VisitStop? Stop { get; init; }
    }

    private sealed class AmbiguousForm
    {
        public string? Name { get; init; }

        public TwoWays? Owner { get; init; }
    }

    private sealed class TwoWays
    {
        public TwoWays() { }

        public TwoWays(string name)
        {
            Name = name;
        }

        public string? Name { get; init; }
    }

    private sealed class InterfaceForm
    {
        public string? Name { get; init; }

        public IGreeter? Owner { get; init; }
    }

    private sealed class HiddenForm
    {
        public string? Name { get; init; }

        public Hidden? Owner { get; init; }
    }

    private sealed class Hidden
    {
        private Hidden() { }

        public string? Name { get; init; }
    }

    private abstract class Shape
    {
        public string? Name { get; init; }
    }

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
