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
        using var sent = await _PostAsync(
            app,
            "/forms/size",
            multipart: false,
            ("size", enumNaming ? "extra_large" : "ExtraLarge"),
            ("other", "x")
        );

        // then
        (await blank.Content.ReadAsStringAsync(AbortToken)).Should().Be("none");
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
        group.MapPost("/member", ([AsParameters] ProfileForm form, HandlerCalls calls) => calls.Ran(form.Name));
        group.MapPost("/optional", ([FromForm] Profile? profile) => profile?.FirstName ?? "none");
        group.MapPost("/size", ([FromForm] Size? size) => size?.ToString() ?? "none");
        group.MapPost("/fields", (IFormCollection form) =>
            string.Join(';', form.Select(field => $"{field.Key}={string.Join(',', field.Value!)}"))
        );
        group.MapPost("/order", ([FromForm] Order order) => order);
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

    public sealed class Profile
    {
        public required string FirstName { get; init; }

        public string? MiddleName { get; init; }

        public Address? Address { get; init; }

        public Size? Size { get; init; }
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
