// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Captcha;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>Turnstile tag-helper rendering: script URL and the cf-turnstile widget attributes.</summary>
public sealed class TurnstileTagHelperTests
{
    [Fact]
    public void script_helper_emits_api_js_url_without_explicit_render_by_default()
    {
        var helper = new TurnstileScriptTagHelper(_Options(new TurnstileOptions { SiteKey = "k", SiteSecret = "s" }));
        var output = _NewOutput("turnstile-script");

        helper.Process(_NewContext(), output);

        // The src is emitted as an encoded output attribute (not raw SetHtmlContent), so the <script> tag renders.
        output.TagName.Should().Be("script");
        var src = _Src(output);
        src.Should().Contain("turnstile/v0/api.js");
        src.Should().NotContain("render=explicit");
    }

    [Fact]
    public void script_helper_appends_render_explicit_when_set()
    {
        var helper = new TurnstileScriptTagHelper(_Options(new TurnstileOptions { SiteKey = "k", SiteSecret = "s" }))
        {
            ExplicitRender = true,
        };
        var output = _NewOutput("turnstile-script");

        helper.Process(_NewContext(), output);

        _Src(output).Should().Contain("render=explicit");
    }

    [Fact]
    public void script_helper_throws_when_default_provider_not_registered()
    {
        // Empty SiteKey models a named-only registration (no default). The script helper must fail consistently with
        // the widget helper instead of silently emitting the API script.
        var helper = new TurnstileScriptTagHelper(_Options(new TurnstileOptions { SiteKey = "", SiteSecret = "s" }));
        var output = _NewOutput("turnstile-script");

        var act = () => helper.Process(_NewContext(), output);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void widget_helper_emits_cf_turnstile_div_with_attributes()
    {
        var languageProvider = Substitute.For<ICaptchaLanguageCodeProvider>();
        languageProvider.GetLanguageCode().Returns("en-US");

        var helper = new TurnstileWidgetTagHelper(
            _Options(new TurnstileOptions { SiteKey = "site-123", SiteSecret = "s" }),
            languageProvider
        )
        {
            Theme = "dark",
            Size = "compact",
            Action = "login",
            Callback = "onOk",
            CData = "cd-1",
        };
        var output = _NewOutput("turnstile-widget");

        helper.Process(_NewContext(), output);

        output.TagName.Should().Be("div");
        output.Attributes["class"].Value.Should().Be("cf-turnstile");
        output.Attributes["data-sitekey"].Value.Should().Be("site-123");
        output.Attributes["data-theme"].Value.Should().Be("dark");
        output.Attributes["data-size"].Value.Should().Be("compact");
        output.Attributes["data-action"].Value.Should().Be("login");
        output.Attributes["data-callback"].Value.Should().Be("onOk");
        output.Attributes["data-cdata"].Value.Should().Be("cd-1");
        output.Attributes["data-language"].Value.Should().Be("en-US");
    }

    [Fact]
    public void widget_helper_emits_every_configuration_attribute()
    {
        var helper = _NewWidget();
        helper.Appearance = "interaction-only";
        helper.Execution = "execute";
        helper.Retry = "never";
        helper.RetryInterval = 12000;
        helper.RefreshExpired = "manual";
        helper.RefreshTimeout = "auto";
        helper.ResponseField = false;
        helper.ResponseFieldName = "captcha";
        helper.TabIndex = 3;
        helper.TimeoutCallback = "onTimeout";
        helper.BeforeInteractiveCallback = "onBefore";
        helper.AfterInteractiveCallback = "onAfter";
        helper.UnsupportedCallback = "onUnsupported";
        helper.FeedbackEnabled = true;
        helper.ErrorCallback = "onError";
        helper.ExpiredCallback = "onExpired";
        var output = _NewOutput("turnstile-widget");

        helper.Process(_NewContext(), output);

        output.Attributes["data-appearance"].Value.Should().Be("interaction-only");
        output.Attributes["data-execution"].Value.Should().Be("execute");
        output.Attributes["data-retry"].Value.Should().Be("never");
        output.Attributes["data-retry-interval"].Value.Should().Be("12000");
        output.Attributes["data-refresh-expired"].Value.Should().Be("manual");
        output.Attributes["data-refresh-timeout"].Value.Should().Be("auto");
        output.Attributes["data-response-field"].Value.Should().Be("false");
        output.Attributes["data-response-field-name"].Value.Should().Be("captcha");
        output.Attributes["data-tabindex"].Value.Should().Be("3");
        output.Attributes["data-timeout-callback"].Value.Should().Be("onTimeout");
        output.Attributes["data-before-interactive-callback"].Value.Should().Be("onBefore");
        output.Attributes["data-after-interactive-callback"].Value.Should().Be("onAfter");
        output.Attributes["data-unsupported-callback"].Value.Should().Be("onUnsupported");
        output.Attributes["data-feedback-enabled"].Value.Should().Be("true");
        output.Attributes["data-error-callback"].Value.Should().Be("onError");
        output.Attributes["data-expired-callback"].Value.Should().Be("onExpired");
    }

    [Fact]
    public void widget_helper_merges_existing_class_attribute()
    {
        var helper = _NewWidget();
        var output = _NewOutput("turnstile-widget", new TagHelperAttribute("class", "my-4"));

        helper.Process(_NewContext(), output);

        var classes = output
            .Attributes.Where(a => string.Equals(a.Name, "class", StringComparison.OrdinalIgnoreCase))
            .ToList();
        classes.Should().ContainSingle();
        (classes[0].Value?.ToString()).Should().Be("my-4 cf-turnstile");
    }

    [Fact]
    public void widget_helper_omits_unset_and_blank_configuration_attributes()
    {
        var helper = _NewWidget();
        helper.Appearance = " ";
        helper.ResponseFieldName = "";
        var output = _NewOutput("turnstile-widget");

        helper.Process(_NewContext(), output);

        output.Attributes.Select(a => a.Name).Should().BeEquivalentTo("class", "data-sitekey", "data-language");
    }

    [Fact]
    public void widget_helper_renders_numbers_with_the_invariant_culture()
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("en-US").Clone();
        culture.NumberFormat.NegativeSign = "~";
        var previous = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = culture;

            var helper = _NewWidget();
            helper.TabIndex = -1;
            helper.RetryInterval = 8000;
            var output = _NewOutput("turnstile-widget");

            helper.Process(_NewContext(), output);

            output.Attributes["data-tabindex"].Value.Should().Be("-1");
            output.Attributes["data-retry-interval"].Value.Should().Be("8000");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void test_keys_match_cloudflare_dummy_keys()
    {
        TurnstileTestKeys.AlwaysPassesVisibleSiteKey.Should().Be("1x00000000000000000000AA");
        TurnstileTestKeys.AlwaysBlocksVisibleSiteKey.Should().Be("2x00000000000000000000AB");
        TurnstileTestKeys.AlwaysPassesInvisibleSiteKey.Should().Be("1x00000000000000000000BB");
        TurnstileTestKeys.AlwaysBlocksInvisibleSiteKey.Should().Be("2x00000000000000000000BB");
        TurnstileTestKeys.ForcesInteractiveChallengeSiteKey.Should().Be("3x00000000000000000000FF");
        TurnstileTestKeys.AlwaysPassesSecret.Should().Be("1x0000000000000000000000000000000AA");
        TurnstileTestKeys.AlwaysFailsSecret.Should().Be("2x0000000000000000000000000000000AA");
        TurnstileTestKeys.TokenAlreadySpentSecret.Should().Be("3x0000000000000000000000000000000AA");
        TurnstileTestKeys.DummyToken.Should().Be("XXXX.DUMMY.TOKEN.XXXX");
    }

    private static TurnstileWidgetTagHelper _NewWidget()
    {
        var languageProvider = Substitute.For<ICaptchaLanguageCodeProvider>();
        languageProvider.GetLanguageCode().Returns("en");

        return new(
            _Options(
                new TurnstileOptions
                {
                    SiteKey = TurnstileTestKeys.AlwaysPassesVisibleSiteKey,
                    SiteSecret = TurnstileTestKeys.AlwaysPassesSecret,
                }
            ),
            languageProvider
        );
    }

    private static string _Src(TagHelperOutput output)
    {
        return output.Attributes["src"].Value?.ToString() ?? "";
    }

    private static IOptionsSnapshot<TurnstileOptions> _Options(TurnstileOptions options)
    {
        var snapshot = Substitute.For<IOptionsSnapshot<TurnstileOptions>>();
        snapshot.Get(CaptchaConstants.TurnstileProvider).Returns(options);

        return snapshot;
    }

    private static TagHelperContext _NewContext()
    {
        return new([], new Dictionary<object, object>(), "test-id");
    }

    private static TagHelperOutput _NewOutput(string tagName, params TagHelperAttribute[] attributes)
    {
        return new(tagName, [.. attributes], (_, _) =>
            Task.FromResult<TagHelperContent>(new DefaultTagHelperContent())
        );
    }
}
