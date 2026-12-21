// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Dashboard;
using Headless.DevInbox.Dashboard;
using Headless.HtmlRendering;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Developer-registered Razor template previews in the Dev inbox module: registration validation, startup checks,
/// listing, search, culture/sample switching, sandboxed HTML headers, error reporting, counts, and id resolution.
/// </summary>
public sealed class TemplatePreviewTests : TestBase
{
    [Fact]
    public async Task should_start_with_only_templates_registered_and_no_capture_stores()
    {
        // given
        await using var app = await DevInboxTestHost.StartAsync(
            AbortToken,
            emails: false,
            sms: false,
            push: false,
            configure: services =>
            {
                services.AddHeadlessHtmlRendering();
                services.AddDevInboxTemplates(templates =>
                    templates.Add<WelcomeTemplate, WelcomeModel>(
                        "welcome",
                        "Welcome email",
                        new WelcomeModel("Ada Lovelace", 1234.50m)
                    )
                );
            }
        );
        using var client = DevInboxTestHost.Client(app);

        // when
        using var response = await DevInboxTestHost.GetAsync(client, DevInboxTestHost.Api + "/templates", AbortToken);
        var json = await DevInboxTestHost.ReadAsync(response, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl.NoStore.Should().BeTrue();
        json.GetProperty("configured").GetBoolean().Should().BeTrue();
        var item = json.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("id").GetString().Should().Be("welcome");
        item.GetProperty("name").GetString().Should().Be("Welcome email");
        item.GetProperty("sampleCount").GetInt32().Should().Be(1);
        item.GetProperty("cultureCount").GetInt32().Should().Be(2);
        item.GetProperty("plainTextSource").GetString().Should().Be("derived");
    }

    [Fact]
    public async Task should_auto_derive_plain_text_from_rendered_html_and_honor_plain_text_options()
    {
        // given
        await using var app = await DevInboxTestHost.StartAsync(
            AbortToken,
            emails: false,
            sms: false,
            push: false,
            configure: services =>
            {
                services.AddHeadlessHtmlRendering();
                services.AddDevInboxTemplates(templates =>
                {
                    templates.Add<RichEmailTemplate, WelcomeModel>(
                        "auto",
                        "Auto plain text",
                        new WelcomeModel("Ada", 42.50m)
                    );
                    templates.Add<RichEmailTemplate, WelcomeModel>(
                        "auto-no-links",
                        "No link URLs",
                        new WelcomeModel("Ada", 42.50m),
                        t => t.WithPlainTextOptions(new HtmlPlainTextOptions { PreserveLinks = false })
                    );
                    templates.Add<StaticNoticeTemplate>("notice", "Notice");
                });
            }
        );
        using var client = DevInboxTestHost.Client(app);

        // when
        var autoEn = await DevInboxTestHost.GetJsonAsync(
            client,
            DevInboxTestHost.Api + "/templates/auto/preview?culture=en-US",
            AbortToken
        );
        var autoNoLinks = await DevInboxTestHost.GetJsonAsync(
            client,
            DevInboxTestHost.Api + "/templates/auto-no-links/preview?culture=en-US",
            AbortToken
        );
        var noticeAr = await DevInboxTestHost.GetJsonAsync(
            client,
            DevInboxTestHost.Api + "/templates/notice/preview?culture=ar-EG",
            AbortToken
        );

        // then
        autoEn.GetProperty("plainTextSource").GetString().Should().Be("derived");
        autoEn
            .GetProperty("textBody")
            .GetString()
            .Should()
            .Contain("Ada — 42.50")
            .And.Contain("Confirm email (https://example.com/confirm)")
            .And.NotContain("Hidden preheader");

        autoNoLinks.GetProperty("plainTextSource").GetString().Should().Be("derived");
        autoNoLinks
            .GetProperty("textBody")
            .GetString()
            .Should()
            .Contain("Confirm email")
            .And.NotContain("https://example.com/confirm");

        noticeAr.GetProperty("plainTextSource").GetString().Should().Be("derived");
        noticeAr.GetProperty("textBody").GetString().Should().Be("صيانة مجدولة");
    }

    [Fact]
    public async Task should_fail_to_start_naming_html_rendering_when_templates_are_registered_without_renderer()
    {
        // when
        var start = () =>
            DevInboxTestHost.StartAsync(AbortToken, configure: services =>
                services.AddDevInboxTemplates(templates =>
                    templates.Add<StaticNoticeTemplate>("notice", "Maintenance notice")
                )
            );

        // then
        var failure = await start.Should().ThrowAsync<InvalidOperationException>();
        failure.Which.Message.Should().Contain("AddDevInboxTemplates").And.Contain("AddHeadlessHtmlRendering()");
    }

    [Fact]
    public async Task should_fail_to_start_in_production_even_when_templates_are_registered()
    {
        // when
        var start = () =>
            DevInboxTestHost.StartAsync(
                AbortToken,
                environment: "Production",
                emails: false,
                sms: false,
                push: false,
                configure: services =>
                {
                    services.AddHeadlessHtmlRendering();
                    services.AddDevInboxTemplates(templates =>
                        templates.Add<StaticNoticeTemplate>("notice", "Maintenance notice")
                    );
                }
            );

        // then
        var failure = await start.Should().ThrowAsync<InvalidOperationException>();
        failure.Which.Message.Should().Contain("AddDevInbox").And.Contain("Development").And.Contain("'Production'");
    }

    [Fact]
    public async Task should_report_unconfigured_and_omit_templates_count_when_no_templates_are_registered()
    {
        // given
        await using var app = await DevInboxTestHost.StartAsync(AbortToken);
        using var client = DevInboxTestHost.Client(app);

        // when
        var list = await DevInboxTestHost.GetJsonAsync(client, DevInboxTestHost.Api + "/templates", AbortToken);
        var counts = await DevInboxTestHost.GetJsonAsync(client, "/headless/api/counts?product=dev-inbox", AbortToken);

        // then
        list.GetProperty("configured").GetBoolean().Should().BeFalse();
        list.GetProperty("items").EnumerateArray().Should().BeEmpty();
        counts.GetProperty("counts").TryGetProperty("templates", out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_merge_multiple_registrations_in_any_order_and_apply_global_cultures()
    {
        // given
        await using var app = await DevInboxTestHost.StartAsync(
            AbortToken,
            emails: false,
            sms: false,
            push: false,
            dashboard: setup =>
            {
                setup.Services.AddDevInboxTemplates(templates =>
                {
                    templates
                        .AddCulture("en-US", label: "English")
                        .AddCulture("en-US", uiCulture: "ar-EG", label: "Arabic (Western digits)");
                    templates.Add<StaticNoticeTemplate>("notice", "Maintenance notice", t =>
                        t.WithCategory("Operations").WithDescription("Planned maintenance window.")
                    );
                });
                setup.AddDevInbox();
            },
            configure: services =>
            {
                services.AddHeadlessHtmlRendering();
                services.AddDevInboxTemplates(templates =>
                    templates.Add<WelcomeTemplate, WelcomeModel>(
                        "welcome",
                        "Welcome email",
                        new WelcomeModel("Ada", 42m),
                        t => t.WithCategory("Identity").AddCulture("fr-FR", label: "French")
                    )
                );
            }
        );
        using var client = DevInboxTestHost.Client(app);

        // when
        var list = await DevInboxTestHost.GetJsonAsync(client, DevInboxTestHost.Api + "/templates", AbortToken);
        var filtered = await DevInboxTestHost.GetJsonAsync(
            client,
            DevInboxTestHost.Api + "/templates?search=operations",
            AbortToken
        );
        var noticeDetail = await DevInboxTestHost.GetJsonAsync(
            client,
            DevInboxTestHost.Api + "/templates/notice",
            AbortToken
        );
        var welcomeDetail = await DevInboxTestHost.GetJsonAsync(
            client,
            DevInboxTestHost.Api + "/templates/welcome",
            AbortToken
        );
        var counts = await DevInboxTestHost.GetJsonAsync(client, "/headless/api/counts?product=dev-inbox", AbortToken);

        // then
        list.GetProperty("items")
            .EnumerateArray()
            .Select(static item => item.GetProperty("id").GetString())
            .Should()
            .Equal("notice", "welcome");
        filtered
            .GetProperty("items")
            .EnumerateArray()
            .Select(static item => item.GetProperty("id").GetString())
            .Should()
            .Equal("notice");
        noticeDetail
            .GetProperty("cultures")
            .EnumerateArray()
            .Select(static c => (c.GetProperty("key").GetString(), c.GetProperty("direction").GetString()))
            .Should()
            .Equal(("en-US", "ltr"), ("en-US|ar-EG", "rtl"));
        welcomeDetail
            .GetProperty("cultures")
            .EnumerateArray()
            .Select(static c => (c.GetProperty("key").GetString(), c.GetProperty("label").GetString()))
            .Should()
            .Equal(("fr-FR", "French"));
        counts.GetProperty("counts").GetProperty("templates").GetProperty("count").GetInt64().Should().Be(2);
    }

    [Fact]
    public async Task should_render_html_and_plain_text_across_samples_and_ltr_rtl_cultures()
    {
        // given
        await using var app = await DevInboxTestHost.StartAsync(
            AbortToken,
            emails: false,
            sms: false,
            push: false,
            configure: services =>
            {
                services.AddHeadlessHtmlRendering();
                services.AddDevInboxTemplates(templates =>
                {
                    templates
                        .AddCulture("en-US", label: "English")
                        .AddCulture("ar-EG", label: "Arabic")
                        .AddCulture("en-US", uiCulture: "ar-EG", label: "Arabic (Western digits)");
                    templates.Add<WelcomeTemplate, WelcomeModel>("welcome", "Welcome email", t =>
                        t.WithCategory("Identity")
                            .WithSubject(
                                (model, ctx) => ctx.IsRightToLeft ? $"مرحباً {model.Name}" : $"Welcome {model.Name}"
                            )
                            .WithPlainText(
                                (model, ctx) =>
                                    $"{(ctx.IsRightToLeft ? "مرحباً" : "Hello")} {model.Name}: {model.Amount.ToString("N2", ctx.Culture)}"
                            )
                            .AddSample("default", "Default", new WelcomeModel("Ada <Lovelace>", 1234.50m))
                            .AddSample("localized", "Localized", ctx => new WelcomeModel(
                                ctx.IsRightToLeft ? "أحمد" : "Grace",
                                9876.25m
                            ))
                    );
                });
            }
        );
        using var client = DevInboxTestHost.Client(app);

        // when: default sample + en-US
        var enPreview = await DevInboxTestHost.GetJsonAsync(
            client,
            DevInboxTestHost.Api + "/templates/welcome/preview",
            AbortToken
        );
        using var enHtmlResponse = await DevInboxTestHost.GetAsync(
            client,
            DevInboxTestHost.Api + "/templates/welcome/html",
            AbortToken
        );
        var enHtml = await enHtmlResponse.Content.ReadAsStringAsync(AbortToken);

        // when: localized sample + distinct en-US formatting / ar-EG UI culture
        var arPreview = await DevInboxTestHost.GetJsonAsync(
            client,
            DevInboxTestHost.Api + "/templates/welcome/preview?sample=localized&culture=en-US%7Car-EG",
            AbortToken
        );
        using var arHtmlResponse = await DevInboxTestHost.GetAsync(
            client,
            DevInboxTestHost.Api + "/templates/welcome/html?sample=localized&culture=en-US%7Car-EG",
            AbortToken
        );
        var arHtml = await arHtmlResponse.Content.ReadAsStringAsync(AbortToken);

        // then
        enPreview.GetProperty("sample").GetString().Should().Be("default");
        enPreview.GetProperty("direction").GetString().Should().Be("ltr");
        enPreview.GetProperty("subject").GetString().Should().Be("Welcome Ada <Lovelace>");
        enPreview.GetProperty("hasHtml").GetBoolean().Should().BeTrue();
        enPreview.GetProperty("textBody").GetString().Should().Be("Hello Ada <Lovelace>: 1,234.50");
        enPreview.GetProperty("plainTextSource").GetString().Should().Be("custom");

        enHtmlResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        enHtmlResponse.Content.Headers.ContentType.Should().NotBeNull();
        enHtmlResponse.Content.Headers.ContentType.MediaType.Should().Be("text/html");
        enHtmlResponse
            .Headers.GetValues("Content-Security-Policy")
            .Single()
            .Should()
            .StartWith("sandbox; default-src 'none';");
        enHtmlResponse.Headers.CacheControl.Should().NotBeNull();
        enHtmlResponse.Headers.CacheControl.NoStore.Should().BeTrue();
        enHtmlResponse.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        enHtmlResponse.Headers.GetValues("Referrer-Policy").Single().Should().Be("no-referrer");
        enHtml.Should().Contain("lang=\"en-US\"").And.Contain("dir=\"ltr\"").And.Contain("Ada &lt;Lovelace&gt;");

        arPreview.GetProperty("sample").GetString().Should().Be("localized");
        arPreview.GetProperty("formatCulture").GetString().Should().Be("en-US");
        arPreview.GetProperty("uiCulture").GetString().Should().Be("ar-EG");
        arPreview.GetProperty("direction").GetString().Should().Be("rtl");
        arPreview.GetProperty("subject").GetString().Should().Be("مرحباً أحمد");
        arPreview.GetProperty("textBody").GetString().Should().Be("مرحباً أحمد: 9,876.25");
        arHtml
            .Should()
            .Contain("lang=\"ar-EG\"")
            .And.Contain("dir=\"rtl\"")
            .And.Contain("أحمد")
            .And.Contain("9,876.25");
    }

    [Fact]
    public async Task should_report_render_error_in_preview_payload_without_failing_the_endpoint()
    {
        // given
        await using var app = await DevInboxTestHost.StartAsync(
            AbortToken,
            emails: false,
            sms: false,
            push: false,
            configure: services =>
            {
                services.AddHeadlessHtmlRendering();
                services.AddDevInboxTemplates(templates =>
                    templates.Add<ThrowingTemplate>("broken", "Broken template")
                );
            }
        );
        using var client = DevInboxTestHost.Client(app);

        // when
        var preview = await DevInboxTestHost.GetJsonAsync(
            client,
            DevInboxTestHost.Api + "/templates/broken/preview",
            AbortToken
        );

        // then
        preview.GetProperty("hasHtml").GetBoolean().Should().BeFalse();
        var error = preview.GetProperty("renderError");
        error.GetProperty("type").GetString().Should().Be(typeof(InvalidOperationException).FullName);
        error.GetProperty("message").GetString().Should().Be("Simulated template bug.");
    }

    [Fact]
    public async Task should_return_404_for_unknown_template_and_400_for_unknown_sample_or_culture()
    {
        // given
        await using var app = await DevInboxTestHost.StartAsync(
            AbortToken,
            emails: false,
            sms: false,
            push: false,
            configure: services =>
            {
                services.AddHeadlessHtmlRendering();
                services.AddDevInboxTemplates(templates => templates.Add<StaticNoticeTemplate>("notice", "Notice"));
            }
        );
        using var client = DevInboxTestHost.Client(app);

        // when
        using var missingDetail = await DevInboxTestHost.GetAsync(
            client,
            DevInboxTestHost.Api + "/templates/does-not-exist",
            AbortToken
        );
        using var missingHtml = await DevInboxTestHost.GetAsync(
            client,
            DevInboxTestHost.Api + "/templates/does-not-exist/html",
            AbortToken
        );
        using var badSample = await DevInboxTestHost.GetAsync(
            client,
            DevInboxTestHost.Api + "/templates/notice/preview?sample=unknown",
            AbortToken
        );
        using var badCulture = await DevInboxTestHost.GetAsync(
            client,
            DevInboxTestHost.Api + "/templates/notice/html?culture=xx-UNKNOWN",
            AbortToken
        );

        // then
        missingDetail.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missingHtml.StatusCode.Should().Be(HttpStatusCode.NotFound);

        badSample.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var sampleProblem = await DevInboxTestHost.ReadAsync(badSample, AbortToken);
        sampleProblem.GetProperty("errors").TryGetProperty("sample", out _).Should().BeTrue();

        badCulture.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var cultureProblem = await DevInboxTestHost.ReadAsync(badCulture, AbortToken);
        cultureProblem.GetProperty("errors").TryGetProperty("culture", out _).Should().BeTrue();
    }

    [Fact]
    public async Task should_resolve_registered_template_by_exact_id_and_honor_view_policy()
    {
        // given
        await using var app = await DevInboxTestHost.StartAsync(
            AbortToken,
            emails: false,
            sms: false,
            push: false,
            roles: true,
            configure: services =>
            {
                services.AddHeadlessHtmlRendering();
                services.AddDevInboxTemplates(templates =>
                    templates.Add<StaticNoticeTemplate>("billing.invoice", "Invoice email", t =>
                        t.WithCategory("Billing")
                    )
                );
            }
        );
        using var client = DevInboxTestHost.Client(app);

        // when: unauthenticated
        using var unauthenticated = await DevInboxTestHost.GetAsync(
            client,
            DevInboxTestHost.Api + "/templates",
            AbortToken
        );

        // when: viewer signs in and resolves template id
        var viewerCookie = await DevInboxTestHost.SignInAsync(client, "viewer", AbortToken);
        using var authorizedList = await DevInboxTestHost.GetAsync(
            client,
            DevInboxTestHost.Api + "/templates",
            AbortToken,
            viewerCookie
        );
        using var resolvedResponse = await DevInboxTestHost.PostAsync(
            client,
            "/headless/api/resolve",
            new { query = "billing.invoice" },
            AbortToken,
            viewerCookie
        );
        var resolved = await DevInboxTestHost.ReadAsync(resolvedResponse, AbortToken);

        // then
        unauthenticated.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        authorizedList.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = resolved
            .GetProperty("modules")
            .EnumerateArray()
            .Single(static m => string.Equals(m.GetProperty("id").GetString(), "dev-inbox", StringComparison.Ordinal))
            .GetProperty("items")
            .EnumerateArray()
            .Should()
            .ContainSingle()
            .Subject;
        item.GetProperty("target").GetProperty("kind").GetString().Should().Be("template");
        item.GetProperty("target").GetProperty("id").GetString().Should().Be("billing.invoice");
        item.GetProperty("title").GetString().Should().Be("Invoice email");
    }

    [Fact]
    public async Task should_reject_duplicate_template_ids_across_registrations()
    {
        // when
        var start = () =>
            DevInboxTestHost.StartAsync(AbortToken, emails: false, sms: false, push: false, configure: services =>
            {
                services.AddHeadlessHtmlRendering();
                services.AddDevInboxTemplates(t => t.Add<StaticNoticeTemplate>("dup", "First"));
                services.AddDevInboxTemplates(t => t.Add<StaticNoticeTemplate>("dup", "Second"));
            });

        // then
        var failure = await start.Should().ThrowAsync<InvalidOperationException>();
        failure.Which.Message.Should().Contain("dup");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UpperCase")]
    [InlineData("with spaces")]
    [InlineData("bad/slash")]
    [InlineData("-leading-dash")]
    public void should_reject_invalid_template_ids_at_registration(string invalidId)
    {
        // given
        var services = new ServiceCollection();

        // when
        var register = () => services.AddDevInboxTemplates(t => t.Add<StaticNoticeTemplate>(invalidId, "Notice"));

        // then
        register.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_invalid_culture_duplicate_sample_and_missing_samples_at_registration()
    {
        // given
        var services = new ServiceCollection();

        // when / then
        var badCulture = () => services.AddDevInboxTemplates(t => t.AddCulture("xx-INVALID"));
        badCulture.Should().Throw<ArgumentException>();

        var duplicateCulture = () => services.AddDevInboxTemplates(t => t.AddCulture("en-US").AddCulture("en-US"));
        duplicateCulture.Should().Throw<ArgumentException>();

        var noSamples = () =>
            services.AddDevInboxTemplates(t => t.Add<WelcomeTemplate, WelcomeModel>("welcome", "Welcome", _ => { }));
        noSamples.Should().Throw<InvalidOperationException>().WithMessage("*AddSample*");

        var duplicateSample = () =>
            services.AddDevInboxTemplates(t =>
                t.Add<WelcomeTemplate, WelcomeModel>("welcome", "Welcome", new WelcomeModel("Ada", 10m), entry =>
                    entry.AddSample("default", "Duplicate", new WelcomeModel("Grace", 20m))
                )
            );
        duplicateSample.Should().Throw<ArgumentException>();
    }

    private sealed record WelcomeModel(string Name, decimal Amount);

    private sealed class WelcomeTemplate : HtmlTemplateBase<WelcomeModel>
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "html");
            builder.AddAttribute(1, "lang", Language);
            builder.AddAttribute(2, "dir", Direction);
            builder.OpenElement(3, "body");
            builder.OpenElement(4, "p");
            builder.AddContent(5, $"{Model.Name} — {Model.Amount.ToString("N2", Culture)}");
            builder.CloseElement();
            builder.CloseElement();
            builder.CloseElement();
        }
    }

    private sealed class StaticNoticeTemplate : HtmlComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "html");
            builder.AddAttribute(1, "lang", Language);
            builder.AddAttribute(2, "dir", Direction);
            builder.OpenElement(3, "body");
            builder.AddContent(4, IsRightToLeft ? "صيانة مجدولة" : "Scheduled maintenance");
            builder.CloseElement();
            builder.CloseElement();
        }
    }

    private sealed class ThrowingTemplate : HtmlComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            throw new InvalidOperationException("Simulated template bug.");
        }
    }

    private sealed class RichEmailTemplate : HtmlTemplateBase<WelcomeModel>
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "html");
            builder.AddAttribute(1, "lang", Language);
            builder.AddAttribute(2, "dir", Direction);
            builder.OpenElement(3, "body");
            builder.OpenElement(4, "div");
            builder.AddAttribute(5, "data-skip-in-text", "true");
            builder.AddContent(6, "Hidden preheader");
            builder.CloseElement();
            builder.OpenElement(7, "p");
            builder.AddContent(8, $"{Model.Name} — {Model.Amount.ToString("N2", Culture)}");
            builder.CloseElement();
            builder.OpenElement(9, "p");
            builder.OpenElement(10, "a");
            builder.AddAttribute(11, "href", "https://example.com/confirm");
            builder.AddContent(12, "Confirm email");
            builder.CloseElement();
            builder.CloseElement();
            builder.CloseElement();
            builder.CloseElement();
        }
    }
}
