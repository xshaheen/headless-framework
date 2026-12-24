// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Api;
using Headless.Context;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Tests.Binding;

/// <summary>
/// Proves what a handler receives for a form field sent blank, with and without
/// <c>TreatBlankFormValuesAsMissing()</c>.
/// </summary>
public sealed class BlankFormValuesTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_bind_null_to_optional_members_sent_blank(bool multipart)
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _PostAsync(
            app,
            "/forms/profile",
            multipart,
            ("FirstName", "Ada"),
            ("MiddleName", ""),
            ("Address.City", " "),
            ("Address.Street", ""),
            ("Size", "")
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be("""{"firstName":"Ada","middleName":null,"address":null,"size":null}""");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_answer_400_when_a_required_member_is_sent_blank(bool multipart)
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _PostAsync(app, "/forms/profile", multipart, ("FirstName", ""), ("MiddleName", "M"));

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/forms/profile")]
    [InlineData("/forms/name")]
    [InlineData("/forms/member")]
    public async Task should_answer_400_without_running_the_handler_when_every_field_is_blank(string url)
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var blank = await _PostAsync(app, url, multipart: false, ("FirstName", ""), ("name", " "));
        using var sent = await _PostAsync(app, url, multipart: false, ("FirstName", "Ada"), ("name", "Ada"));

        // then
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        sent.StatusCode.Should().Be(HttpStatusCode.OK);
        app.Services.GetRequiredService<HandlerCalls>().Count.Should().Be(1);
    }

    [Fact]
    public async Task should_pass_null_to_a_nullable_form_parameter_when_every_field_is_blank()
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _PostAsync(app, "/forms/optional", multipart: false, ("FirstName", ""));

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("none");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_bind_null_to_a_blank_enum_whichever_naming_the_host_uses(bool enumNaming)
    {
        // given
        await using var app = await _StartAsync(enumNaming);

        // when
        using var blank = await _PostAsync(app, "/forms/size", multipart: false, ("size", ""), ("other", "x"));
        using var repeated = await _PostAsync(app, "/forms/size", multipart: false, ("size", ""), ("size", " "));
        using var sent = await _PostAsync(
            app,
            "/forms/size",
            multipart: false,
            ("size", enumNaming ? "extra_large" : "ExtraLarge"),
            ("other", "x")
        );

        // then
        (await blank.Content.ReadAsStringAsync(AbortToken)).Should().Be("none");
        (await repeated.Content.ReadAsStringAsync(AbortToken)).Should().Be("none");
        (await sent.Content.ReadAsStringAsync(AbortToken)).Should().Be("ExtraLarge");
    }

    [Fact]
    public async Task should_keep_every_value_of_a_field_that_has_one_and_drop_a_field_that_has_none()
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var mixed = await _PostAsync(app, "/forms/fields", multipart: false, ("Tags", ""), ("Tags", "a"));
        using var blank = await _PostAsync(app, "/forms/fields", multipart: false, ("Tags", ""), ("Name", "x"));

        // then
        (await mixed.Content.ReadAsStringAsync(AbortToken)).Should().Be("Tags=,a");
        (await blank.Content.ReadAsStringAsync(AbortToken)).Should().Be("Name=x");
    }

    [Fact]
    public async Task should_keep_the_items_after_a_blank_one_in_a_collection()
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _PostAsync(
            app,
            "/forms/order",
            multipart: false,
            ("Phones[0]", ""),
            ("Phones[1]", "0123"),
            ("Rows[0].Name", ""),
            ("Rows[0].Note", ""),
            ("Rows[1].Name", "Pen"),
            ("Rows[1].Note", "")
        );

        // then: the second row still loses its blank note, because the row keeps a field
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be("""{"phones":["","0123"],"rows":[{"name":"","note":""},{"name":"Pen","note":null}]}""");
    }

    [Fact]
    public async Task should_drop_the_blank_fields_of_an_item_that_was_sent_as_a_file()
    {
        // given
        await using var app = await _StartAsync();
        using var content = new MultipartFormDataContent
        {
            { new StringContent(""), "Pages[0].Number" },
            { new StringContent("first"), "Pages[0].Scan", "first.pdf" },
            { new StringContent("2"), "Pages[1].Number" },
            { new StringContent("second"), "Pages[1].Scan", "second.pdf" },
        };

        // when
        using var response = await app.GetTestClient().PostAsync("/forms/scans", content, AbortToken);

        // then
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("first.pdf=none;second.pdf=2");
    }

    [Theory]
    [InlineData("/forms/named-scans", "Pages[front]")]
    [InlineData("/forms/numbered-scans", "Pages[7]")]
    public async Task should_keep_an_entry_of_a_dictionary_that_was_sent_as_a_file(string url, string entry)
    {
        // given
        await using var app = await _StartAsync();
        using var content = new MultipartFormDataContent
        {
            { new StringContent(""), $"{entry}.Number" },
            { new StringContent("scan"), $"{entry}.Scan", "scan.pdf" },
        };

        // when
        using var response = await app.GetTestClient().PostAsync(url, content, AbortToken);

        // then
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("scan.pdf=none");
    }

    [Fact]
    public async Task should_drop_a_blank_entry_of_a_dictionary()
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _PostAsync(
            app,
            "/forms/labels",
            multipart: false,
            ("Labels[color]", ""),
            ("Labels[size]", "xl")
        );

        // then
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("size=xl");
    }

    [Fact]
    public async Task should_not_copy_every_index_of_a_deeply_indexed_form()
    {
        // given: about 2 MB of keys, within ASP.NET Core's default limits on the count and length of form fields
        await using var app = await _StartAsync();
        var endpoint = app
            .Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Single(x => string.Equals(x.RoutePattern.RawText, "/forms/size", StringComparison.Ordinal));
        var indexes = string.Concat(Enumerable.Repeat("[0]", 680));
        var fields = Enumerable
            .Range(0, 1_000)
            .ToDictionary(x => $"a{x}{indexes}", static _ => new StringValues("x"), StringComparer.Ordinal);
        fields.Add("size", "");
        await using var scope = app.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Post;
        context.Request.Form = new FormCollection(fields);

        // when: the form is already read, so the whole endpoint runs on this thread
        var before = GC.GetAllocatedBytesForCurrentThread();
        var running = endpoint.RequestDelegate!(context);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await running;

        // then
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        allocated.Should().BeLessThan(4 * 1024 * 1024);
    }

    [Fact]
    public async Task should_leave_the_body_to_a_handler_that_reads_it_itself()
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _PostAsync(app, "/forms/raw", multipart: true, ("Name", ""), ("Other", "x"));

        // then
        (await response.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Contain("name=Name")
            .And.Contain("name=Other")
            .And.EndWith("--\r\n");
    }

    [Fact]
    public async Task should_keep_uploaded_files_when_it_drops_a_blank_field()
    {
        // given
        await using var app = await _StartAsync();
        using var content = new MultipartFormDataContent
        {
            { new StringContent(""), "title" },
            { new StringContent("file text"), "file", "notes.txt" },
        };

        // when
        using var response = await app.GetTestClient().PostAsync("/forms/upload", content, AbortToken);

        // then
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("notes.txt 9 none");
    }

    [Fact]
    public async Task should_leave_a_form_over_its_limits_and_one_without_a_token_to_the_host()
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var tooManyFields = await _PostAsync(
            app,
            "/forms/limited",
            multipart: false,
            ("FirstName", "Ada"),
            ("MiddleName", ""),
            ("Size", "")
        );
        using var withoutToken = await _PostAsync(app, "/forms/guarded", multipart: false, ("FirstName", "Ada"));
        using var withoutConvention = await _PostAsync(
            app,
            "/plain/limited",
            multipart: false,
            ("FirstName", "Ada"),
            ("MiddleName", ""),
            ("Size", "")
        );

        // then
        tooManyFields.StatusCode.Should().Be(withoutConvention.StatusCode);
        tooManyFields.IsSuccessStatusCode.Should().BeFalse();
        withoutToken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        app.Services.GetRequiredService<HandlerCalls>().Count.Should().Be(0);
    }

    [Fact]
    public async Task should_bind_an_empty_string_without_the_convention()
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _PostAsync(
            app,
            "/plain/profile",
            multipart: false,
            ("FirstName", "Ada"),
            ("MiddleName", "")
        );

        // then
        (await response.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be("""{"firstName":"Ada","middleName":"","address":null,"size":null}""");
    }

    [Theory]
    [InlineData("Nickname", HttpStatusCode.BadRequest)]
    [InlineData("Note", HttpStatusCode.OK)]
    public async Task should_require_a_blank_constructor_parameter_and_bind_null_to_a_blank_property(
        string blank,
        HttpStatusCode expected
    )
    {
        // given
        await using var app = await _StartAsync();
        var other = blank is "Note" ? "Nickname" : "Note";

        // when
        using var response = await _PostAsync(
            app,
            "/forms/visitor",
            multipart: false,
            ("Name", "Ada"),
            (other, "sent"),
            (blank, "")
        );

        // then
        response.StatusCode.Should().Be(expected);
    }

    [Theory]
    [InlineData("/forms/note", "Note.Title", "none")]
    [InlineData("/forms/scanned-note", "Note.Title", null)]
    [InlineData("/forms/titled-scans", "Scans.Title", "none with 0 files")]
    [InlineData("/forms/tagged-note", "Note.Title", "no note")]
    [InlineData("/forms/tagged-note", "Note.Tags[0]", "none with 1 tags")]
    [InlineData("/forms/tagged-note", "Note.Tags[1]", "no note")]
    [InlineData("/forms/scanned-tree", "Note.Title", "no note")]
    [InlineData("/forms/titled-tags", "Note.Tags[0]", null)]
    [InlineData("/forms/required-note", "Note.Title", null)]
    [InlineData("/forms/nested-scans", "Note.Title", null)]
    public async Task should_bind_null_to_a_blank_object_unless_it_holds_a_list_of_files_or_a_blank_item(
        string url,
        string blank,
        string? expected
    )
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _PostAsync(app, url, multipart: true, ("Name", "Ada"), (blank, ""));

        // then
        response.StatusCode.Should().Be(expected is null ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be(expected ?? "");
    }

    [Fact]
    public async Task should_show_the_original_form_again_after_the_endpoint_ran()
    {
        // given
        await using var app = await _StartAsync();

        // when
        using var response = await _PostAsync(
            app,
            "/forms/profile",
            multipart: false,
            ("FirstName", "Ada"),
            ("MiddleName", "")
        );

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        app.Services.GetRequiredService<HandlerCalls>().FieldsAfter.Should().Be(2);
    }

    [Fact]
    public void should_reject_a_null_builder()
    {
        // when
        var act = () => ((RouteGroupBuilder)null!).TreatBlankFormValuesAsMissing();

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    private static async Task<HttpResponseMessage> _PostAsync(
        WebApplication app,
        string url,
        bool multipart,
        params (string Name, string Value)[] fields
    )
    {
        if (!multipart)
        {
            using var urlEncoded = new FormUrlEncodedContent(
                fields.Select(field => KeyValuePair.Create(field.Name, field.Value))
            );

            return await app.GetTestClient().PostAsync(url, urlEncoded, AbortToken);
        }

        using var content = new MultipartFormDataContent();

        foreach (var (name, value) in fields)
        {
#pragma warning disable CA2000 // False positive: the multipart content disposes the parts it holds.
            content.Add(new StringContent(value), name);
#pragma warning restore CA2000
        }

        return await app.GetTestClient().PostAsync(url, content, AbortToken);
    }

    private static async Task<WebApplication> _StartAsync(bool enumNaming = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<HandlerCalls>();
        builder.Services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddAntiforgery();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.ConfigureHeadlessMinimalApi();

        if (enumNaming)
        {
            builder.Services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        }

        var app = builder.Build();
        var calls = app.Services.GetRequiredService<HandlerCalls>();
        app.Use(
            async (context, next) =>
            {
                await next(context);

                if (
                    context.GetEndpoint()?.DisplayName?.Contains("/profile", StringComparison.Ordinal) is true
                    && context.Request.HasFormContentType
                )
                {
                    calls.FieldsAfter = (await context.Request.ReadFormAsync(AbortToken)).Count;
                }
            }
        );
        app.UseRouting();
        app.UseAntiforgery();
        _Map(app.MapGroup("/forms").TreatBlankFormValuesAsMissing());
        _Map(app.MapGroup("/plain"));
        await app.StartAsync(AbortToken);

        return app;
    }

    private static void _Map(RouteGroupBuilder group)
    {
        group.MapPost("/guarded", ([FromForm] Profile profile, HandlerCalls calls) => calls.Ran(profile));
        group = group.MapGroup("").DisableAntiforgery();
        group.MapPost("/profile", ([FromForm] Profile profile, HandlerCalls calls) => calls.Ran(profile));
        group.MapPost("/name", ([FromForm] string name, HandlerCalls calls) => calls.Ran(name));
        group.MapPost("/visitor", ([FromForm] Visitor visitor) => $"{visitor.Nickname} {visitor.Note ?? "none"}");
        group.MapPost("/note", ([FromForm] Noted<Note> form) => form.Note?.Title ?? "none");
        group.MapPost("/scanned-note", ([FromForm] Noted<ScannedNote> form) => form.Note?.Title ?? "none");
        group.MapPost("/tagged-note", ([FromForm] Noted<TaggedNote> form) =>
            form.Note is { } note ? $"{note.Title ?? "none"} with {note.Tags?.Count} tags" : "no note"
        );
        group.MapPost("/titled-tags", ([FromForm] Noted<TitledTags> form) => form.Note?.Title ?? "none");
        group.MapPost("/required-note", ([FromForm] Noted<RequiredNote> form) => form.Note?.Title ?? "none");
        group.MapPost("/nested-scans", ([FromForm] Noted<NestedScans> form) => form.Note?.Title ?? "none");
        group.MapPost("/scanned-tree", ([FromForm] Noted<ScannedTree> form) => form.Note?.Title ?? "no note");
        group.MapPost("/titled-scans", ([FromForm] TitledScansForm form) =>
            $"{form.Scans?.Title ?? "none"} with {form.Scans?.Files?.Count} files"
        );
        group.MapPost("/member", ([AsParameters] ProfileForm form, HandlerCalls calls) => calls.Ran(form.Name));
        group.MapPost("/optional", ([FromForm] Profile? profile) => profile?.FirstName ?? "none");
        group.MapPost("/size", ([FromForm] Size? size) => size?.ToString() ?? "none");
        group.MapPost("/fields", (IFormCollection form) =>
            string.Join(';', form.Select(field => $"{field.Key}={string.Join(',', field.Value!)}"))
        );
        group.MapPost("/order", ([FromForm] Order order) => order);
        group.MapPost("/labels", ([FromForm] Tagged tagged) =>
            string.Join(';', tagged.Labels.Select(label => $"{label.Key}={label.Value}"))
        );
        group.MapPost("/scans", ([FromForm] Scans scans) => _Describe(scans.Pages));
        group.MapPost("/named-scans", ([FromForm] NamedScans scans) => _Describe(scans.Pages.Values));
        group.MapPost("/numbered-scans", ([FromForm] NumberedScans scans) => _Describe(scans.Pages.Values));
        group.MapPost("/upload", (IFormFile file, [FromForm] string? title) =>
            $"{file.FileName} {file.Length} {title ?? "none"}"
        );
        group.MapPost("/raw", async (HttpRequest request) =>
        {
            using var reader = new StreamReader(request.Body);

            return Results.Text(await reader.ReadToEndAsync(AbortToken));
        });
        group
            .MapPost("/limited", ([FromForm] Profile profile, HandlerCalls calls) => calls.Ran(profile))
            .WithFormOptions(valueCountLimit: 2);
    }

    private static string _Describe(IEnumerable<ScannedPage> pages) =>
        string.Join(';', pages.Select(page => $"{page.Scan?.FileName}={page.Number ?? "none"}"));

    public sealed class Profile
    {
        public required string FirstName { get; init; }

        public string? MiddleName { get; init; }

        public Address? Address { get; init; }

        public Size? Size { get; init; }
    }

    public sealed record Visitor(string Name, string? Nickname)
    {
        public string? Note { get; init; }
    }

    public sealed class Noted<T>
        where T : class
    {
        public string? Name { get; init; }

        public T? Note { get; init; }
    }

    public sealed record Note(string Title);

    public sealed record ScannedNote(string Title, IFormFileCollection Scans);

    public sealed class TaggedNote
    {
        public string? Title { get; init; }

        public List<string>? Tags { get; init; }
    }

    public sealed record TitledTags(string Title, List<string> Tags);

    /// <summary>Nullable, and still required.</summary>
    public sealed class RequiredNote
    {
        public required string? Title { get; init; }

        public IFormFileCollection? Scans { get; init; }
    }

    /// <summary>Holds its files in a nested object only.</summary>
    public sealed class NestedScans
    {
        public required string Title { get; init; }

        public TitledScans? Extra { get; init; }
    }

    public sealed class ScannedTree
    {
        public required string Title { get; init; }

        public IFormFileCollection? Files { get; init; }

        public ScannedTree? Child { get; init; }
    }

    public sealed class TitledScansForm
    {
        public string? Name { get; init; }

        public TitledScans? Scans { get; init; }
    }

    public sealed class TitledScans
    {
        public string? Title { get; init; }

        public IFormFileCollection? Files { get; init; }
    }

    public sealed class Address
    {
        public string? City { get; init; }

        public string? Street { get; init; }
    }

    public sealed class Order
    {
        public List<string> Phones { get; init; } = [];

        public List<Row> Rows { get; init; } = [];
    }

    public sealed class Row
    {
        public string? Name { get; init; }

        public string? Note { get; init; }
    }

    public sealed class Tagged
    {
        public Dictionary<string, string> Labels { get; init; } = [];
    }

    public sealed class Scans
    {
        public List<ScannedPage> Pages { get; init; } = [];
    }

    public sealed class NamedScans
    {
        public Dictionary<string, ScannedPage> Pages { get; init; } = [];
    }

    public sealed class NumberedScans
    {
        public Dictionary<int, ScannedPage> Pages { get; init; } = [];
    }

    public sealed class ScannedPage
    {
        public string? Number { get; init; }

        public IFormFile? Scan { get; init; }
    }

    public enum Size
    {
        Small = 0,
        ExtraLarge = 1,
    }

    private sealed record ProfileForm([FromForm] string Name);

    private sealed class HandlerCalls
    {
        public int Count { get; private set; }

        public int FieldsAfter { get; set; }

        public T Ran<T>(T value)
        {
            Count++;

            return value;
        }
    }
}
