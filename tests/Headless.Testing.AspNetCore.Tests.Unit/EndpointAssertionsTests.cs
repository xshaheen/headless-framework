// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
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

public sealed class EndpointAssertionsTests : TestBase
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
    public async Task should_match_explicit_iparsable_and_reject_non_binding_try_parse_signatures_in_simple_check()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapPost("/coupons", (Coupon[] codes) => codes.Length);
            app.MapPost("/days", (DayRange[] days) => days.Length);
            app.MapPost("/custom-orders", (OrderLineWithHelperTryParse[] lines) => lines.Length);
        });

        _Failure(app)
            .Should()
            .Contain("2 declaration(s)")
            .And.Contain("Parameter 'codes' is an array without a source")
            .And.Contain("Used by POST /coupons.")
            .And.Contain("Parameter 'days' is an array without a source")
            .And.Contain("Used by POST /days.")
            .And.NotContain("/custom-orders");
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

    [Theory]
    [InlineData("optional parameter", "Name=a", "NickForm.Nick", true)]
    [InlineData("defaulted parameter", "Name=a", "PagedForm.Page", true)]
    [InlineData("optional parameters of a nested object", "Name=a&Tag.Value=b", "Tag.Color", true)]
    [InlineData("only parameter of a nested object", "Name=a", "Label.Text", false)]
    [InlineData("only parameter of a list item", "Name=a", "Label.Text", false)]
    [InlineData("only parameter of a nullable form", "Other=a", "Label.Text", false)]
    [InlineData("one file", "Name=a", "PhotoForm.Photo", true)]
    [InlineData("array of files", "Name=a", "PhotoArrayForm.Photos", true)]
    [InlineData("list of files", "Name=a", "PhotoListForm.Photos", false)]
    [InlineData("collection of files", "Name=a", "PhotoCollectionForm.Photos", false)]
    [InlineData("object that holds files", "Name=a", "AlbumForm.Album", false)]
    [InlineData("optional parameter beside files", "Name=a", "CaptionedFiles.Caption", true)]
    [InlineData("required member", "Name=a", "RequiredNickForm.Nick", true)]
    [InlineData("only required member of a nested object", "Name=a", "RequiredLabel.Text", false)]
    [InlineData("required collection of files", "Name=a", "RequiredPhotosForm.Photos", false)]
    [InlineData("member its contract requires", "Name=a", "ContractForm.Nick", true)]
    [InlineData("optional parameter that holds files", "Name=a", "AttachedForm.Attachment", true)]
    [InlineData("optional member that holds files", "Name=a", "AttachingForm.Attachment", true)]
    [InlineData("optional member around one that holds files", "Name=a", "ForwardingForm.Forward", true)]
    [InlineData("optional form that holds files", "Other=a", "form", true)]
    [InlineData("object that holds itself and files", "Name=a", "FolderForm.Folder", true)]
    [InlineData("beside an empty type", "Name=a&Only.Extra=1", "Only<Nothing>.Text", false)]
    [InlineData("beside an untyped member", "Name=a&Only.Extra=1", "Only<Object>.Text", false)]
    [InlineData("beside a nullable struct", "Name=a&Only.Extra.X=1&Only.Extra.Y=2", "Only<Point?>.Text", false)]
    [InlineData("beside a member it hides", "Name=a", "Renumbered.Number", false)]
    [InlineData("beside a member of the same field", "Name=a", "Mirrored.First", false)]
    public async Task should_report_a_form_member_exactly_when_a_form_without_it_is_refused(
        string shape,
        string formWithoutIt,
        string member,
        bool refused
    )
    {
        await using var app = await _StartAsync(app => app.MapPost("/form", _FormShapes[shape]).DisableAntiforgery());
        using var form = new StringContent(
            formWithoutIt,
            new MediaTypeHeaderValue("application/x-www-form-urlencoded")
        );

        using var response = await app.GetTestClient().PostAsync("/form", form, AbortToken);
        var findings = _FindingsOf(app);

        response.StatusCode.Should().Be(refused ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        findings.Contains($"'{member}' is ", StringComparison.Ordinal).Should().Be(refused, findings);
    }

    [Fact]
    public async Task should_report_a_member_beside_files_that_bind_by_their_index()
    {
        await using var app = await _StartAsync(static app =>
            app.MapPost("/shoot", ([FromForm] ShootForm form) => form.Shoot is null ? "null" : "bound")
                .DisableAntiforgery()
        );
        using var repeated = _Files("Shoot.Photos", "Shoot.Photos");
        using var indexed = _Files("Shoot.Photos[0]", "Shoot.Photos[1]");

        using var unread = await app.GetTestClient().PostAsync("/shoot", repeated, AbortToken);
        using var refused = await app.GetTestClient().PostAsync("/shoot", indexed, AbortToken);

        (await unread.Content.ReadAsStringAsync(AbortToken)).Should().Be("null");
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _Failure(app).Should().Contain("1 declaration(s)").And.Contain("'Shoot.Place' is required and nullable");
    }

    [Fact]
    public async Task should_read_the_nullability_of_a_form_member_declared_as_a_type_parameter()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapPost("/box", ([FromForm] Box<string> box) => box.Value);
            app.MapPost("/slot", ([FromForm] Slot<string> slot) => slot.Value);
            app.MapPost("/box-of-nullable", ([FromForm] Box<int?> box) => box.Value);
            app.MapPost("/optional-box", ([FromForm] OptionalBox<string> box) => box.Value);
            app.MapPost("/optional-slot", ([FromForm] OptionalSlot<string> slot) => slot.Value);
        });

        _Failure(app)
            .Should()
            .Contain("3 declaration(s)")
            .And.Contain("'Box<Int32?>.Value' is an optional constructor parameter of a form type")
            .And.Contain("'OptionalBox<String>.Value' is an optional constructor parameter of a form type")
            .And.Contain("'OptionalSlot<String>.Value' is required and nullable");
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
        var act = () => EndpointAssertions.ShouldBeValid(app.Services);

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

        var act = () => EndpointAssertions.ShouldBeValid(app.Services);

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

        var act = () => EndpointAssertions.ShouldBeValid(app.Services);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_skip_mvc_actions()
    {
        await using var app = await _StartAsync(static app => app.MapControllers());

        app.Services.GetRequiredService<EndpointDataSource>().Endpoints.Should().NotBeEmpty();
        var act = () => EndpointAssertions.ShouldBeValid(app.Services);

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
        var act = () => EndpointAssertions.ShouldBeValid(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    private static FormUrlEncodedContent _Form(params (string Name, string Value)[] fields) =>
        new(fields.Select(static x => KeyValuePair.Create(x.Name, x.Value)));

    private static MultipartFormDataContent _Files(params string[] fields)
    {
        var form = new MultipartFormDataContent { { new StringContent("a"), "Name" } };

        foreach (var field in fields)
        {
            form.Add(new ByteArrayContent([1]), field, "photo.png");
        }

        return form;
    }

    private static string _FindingsOf(WebApplication app)
    {
        try
        {
            EndpointAssertions.ShouldBeValid(app.Services);
        }
        catch (Exception exception) when (exception.Message.Contains("declaration(s)", StringComparison.Ordinal))
        {
            return exception.Message;
        }

        return "";
    }

    private static string _Failure(WebApplication app)
    {
        var act = () => EndpointAssertions.ShouldBeValid(app.Services);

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

    private sealed record OrderLineWithHelperTryParse(string Sku)
    {
        public static OrderLineWithHelperTryParse? TryParse(string value) => new(value);

        public static bool TryParse(string value, int flags, out OrderLineWithHelperTryParse? result)
        {
            result = flags > 0 ? new(value) : null;
            return result is not null;
        }
    }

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
        public string? Icon { get; init; }

        public required string? Label { get; init; }
    }

    private sealed class ProfileContact
    {
        public string? Kind { get; init; }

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

    private sealed class VisitGuide(string name, string? phone)
    {
        public string Contact => $"{name} {phone}";
    }

    private static readonly Dictionary<string, Delegate> _FormShapes = new(StringComparer.Ordinal)
    {
        ["optional parameter"] = ([FromForm] NickForm form) => form.Name,
        ["defaulted parameter"] = ([FromForm] PagedForm form) => form.Name,
        ["optional parameters of a nested object"] = ([FromForm] TaggedForm form) => form.Name,
        ["only parameter of a nested object"] = ([FromForm] LabeledForm form) => form.Name,
        ["only parameter of a list item"] = ([FromForm] LabelsForm form) => form.Name,
        ["only parameter of a nullable form"] = ([FromForm] Label? form) => form?.Text ?? "null",
        ["one file"] = ([FromForm] PhotoForm form) => form.Name,
        ["array of files"] = ([FromForm] PhotoArrayForm form) => form.Name,
        ["list of files"] = ([FromForm] PhotoListForm form) => form.Name,
        ["collection of files"] = ([FromForm] PhotoCollectionForm form) => form.Name,
        ["object that holds files"] = ([FromForm] AlbumForm form) => form.Name,
        ["optional parameter beside files"] = ([FromForm] CaptionedForm form) => form.Name,
        ["required member"] = ([FromForm] RequiredNickForm form) => form.Name,
        ["only required member of a nested object"] = ([FromForm] RequiredLabelForm form) => form.Name,
        ["required collection of files"] = ([FromForm] RequiredPhotosForm form) => form.Name,
        ["member its contract requires"] = ([FromForm] ContractForm form) => form.Name,
        ["optional parameter that holds files"] = ([FromForm] AttachedForm form) => form.Name,
        ["optional member that holds files"] = ([FromForm] AttachingForm form) => form.Name,
        ["optional member around one that holds files"] = ([FromForm] ForwardingForm form) => form.Name,
        ["optional form that holds files"] = ([FromForm] Attachment? form) => form?.Note ?? "null",
        ["object that holds itself and files"] = ([FromForm] FolderForm form) => form.Name,
        ["beside an empty type"] = ([FromForm] OnlyForm<Only<Nothing>> form) => form.Name,
        ["beside an untyped member"] = ([FromForm] OnlyForm<Only<object>> form) => form.Name,
        ["beside a nullable struct"] = ([FromForm] OnlyForm<Only<Point?>> form) => form.Name,
        ["beside a member it hides"] = ([FromForm] OnlyForm<Renumbered> form) => form.Name,
        ["beside a member of the same field"] = ([FromForm] OnlyForm<Mirrored> form) => form.Name,
    };

    private sealed record NickForm(string Name, string? Nick);

    private sealed record PagedForm(string Name, int Page = 1);

    private sealed record Tag(string? Value, string? Color);

    private sealed record Label(string? Text);

    private sealed record PhotoForm(string Name, IFormFile? Photo);

    private sealed record PhotoArrayForm(string Name, IFormFile[]? Photos);

    private sealed record PhotoListForm(string Name, IReadOnlyList<IFormFile>? Photos);

    private sealed record PhotoCollectionForm(string Name, IFormFileCollection? Photos);

    private sealed record AlbumForm(string Name, Album? Album);

    private sealed record CaptionedFiles(string? Caption, IFormFileCollection Files);

    private sealed record Box<T>(T Value)
    {
        public string? Other { get; init; }
    }

    private sealed record OptionalBox<T>(T? Value)
    {
        public string? Other { get; init; }
    }

    private sealed class Slot<T>
    {
        public required T Value { get; init; }

        public string? Other { get; init; }
    }

    private sealed class OptionalSlot<T>
    {
        public required T? Value { get; init; }

        public string? Other { get; init; }
    }

    private sealed class TaggedForm
    {
        public string? Name { get; init; }

        public Tag? Tag { get; init; }
    }

    private sealed class LabeledForm
    {
        public string? Name { get; init; }

        public Label? Label { get; init; }
    }

    private sealed class LabelsForm
    {
        public string? Name { get; init; }

        public List<Label>? Labels { get; init; }
    }

    private sealed class Album
    {
        public string? Title { get; init; }

        public IReadOnlyList<IFormFile>? Pictures { get; init; }
    }

    private sealed class CaptionedForm
    {
        public string? Name { get; init; }

        public CaptionedFiles? Files { get; init; }
    }

    private sealed class RequiredNickForm
    {
        public string? Name { get; init; }

        public required string? Nick { get; init; }
    }

    private sealed class RequiredLabel
    {
        public required string? Text { get; init; }
    }

    private sealed class RequiredLabelForm
    {
        public string? Name { get; init; }

        public RequiredLabel? Label { get; init; }
    }

    private sealed class RequiredPhotosForm
    {
        public string? Name { get; init; }

        public required IFormFileCollection? Photos { get; init; }
    }

    private sealed class ContractForm
    {
        public string? Name { get; init; }

        [DataMember(Name = "nick", IsRequired = true)]
        public string? Nick { get; init; }
    }

    private sealed record Attachment(string Note, IFormFileCollection Files);

    private sealed record AttachedForm(string Name, Attachment? Attachment = null);

    private sealed class AttachingForm
    {
        public string? Name { get; init; }

        public Attachment? Attachment { get; init; }
    }

    private sealed class ForwardingForm
    {
        public string? Name { get; init; }

        public AttachingForm? Forward { get; init; }
    }

    private sealed record FolderForm(string Name, Folder? Folder);

    private sealed class Folder
    {
        public IReadOnlyList<IFormFile>? Files { get; init; }

        public Dictionary<string, Folder>? Folders { get; init; }
    }

    private sealed class OnlyForm<T>
        where T : class
    {
        public string? Name { get; init; }

        public T? Only { get; init; }
    }

    private sealed class Only<T>
    {
        public required string? Text { get; init; }

        public T? Extra { get; init; }
    }

    private sealed class Nothing;

    private class Numbered
    {
        public int? Number { get; init; }
    }

    private sealed class Renumbered : Numbered
    {
        public new required string? Number { get; init; }
    }

    private sealed class Mirrored
    {
        [DataMember(Name = "value")]
        public required string? First { get; init; }

        [DataMember(Name = "Value")]
        public string? Second { get; init; }
    }

    private sealed class ShootForm
    {
        public string? Name { get; init; }

        public Shoot? Shoot { get; init; }
    }

    private sealed class Shoot
    {
        public required string? Place { get; init; }

        public List<IFormFile>? Photos { get; init; }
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
    public int Get([FromQuery] EndpointAssertionsTests.DefaultedPage page, IEnumerable<string> tags) =>
        page.Size + tags.Count();
}
