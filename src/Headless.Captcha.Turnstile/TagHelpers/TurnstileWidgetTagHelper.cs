// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Mvc.TagHelpers;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.Extensions.Options;

namespace Headless.Captcha;

/// <summary>
/// Emits the Cloudflare Turnstile widget element — a <c>div.cf-turnstile</c> carrying <c>data-sitekey</c> (from the
/// default Turnstile options) and the optional widget configuration attributes. The language defaults to
/// <see cref="ICaptchaLanguageCodeProvider"/> and is rendered as <c>data-language</c> (Cloudflare's widget language
/// attribute).
/// </summary>
/// <remarks>
/// An unset or blank property renders no attribute, so Cloudflare's own default applies. Booleans render as
/// <see langword="true"/> or <see langword="false"/>, and numbers render with the invariant culture whatever the
/// request culture is.
/// </remarks>
[HtmlTargetElement("turnstile-widget", TagStructure = TagStructure.WithoutEndTag)]
public sealed class TurnstileWidgetTagHelper(
    IOptionsSnapshot<TurnstileOptions> optionsAccessor,
    ICaptchaLanguageCodeProvider languageCodeProvider
) : TagHelper
{
    private readonly TurnstileOptions _options = optionsAccessor.Get(CaptchaConstants.TurnstileProvider);

    /// <summary>Optional. Widget colour theme rendered as <c>data-theme</c> (for example <c>light</c>, <c>dark</c>, or <c>auto</c>).</summary>
    public string? Theme { get; set; }

    /// <summary>Optional. Widget size rendered as <c>data-size</c> (for example <c>normal</c>, <c>compact</c>, or <c>flexible</c>).</summary>
    public string? Size { get; set; }

    /// <summary>Optional. Name of the JavaScript callback invoked on a successful challenge, rendered as <c>data-callback</c>.</summary>
    public string? Callback { get; set; }

    /// <summary>Optional. Name of the JavaScript callback invoked on an error, rendered as <c>data-error-callback</c>.</summary>
    public string? ErrorCallback { get; set; }

    /// <summary>Optional. Name of the JavaScript callback invoked when the token expires, rendered as <c>data-expired-callback</c>.</summary>
    public string? ExpiredCallback { get; set; }

    /// <summary>Optional. Customer-defined action label rendered as <c>data-action</c> for analytics and challenge scoping.</summary>
    public string? Action { get; set; }

    /// <summary>Optional. Customer data payload rendered as <c>data-cdata</c> and returned with the verification response.</summary>
    public string? CData { get; set; }

    /// <summary>Optional. Overrides the language code; defaults to <see cref="ICaptchaLanguageCodeProvider"/>.</summary>
    public string? Language { get; set; }

    /// <summary>
    /// Optional. When the widget is visible, rendered as <c>data-appearance</c>: <c>always</c>, <c>execute</c>, or
    /// <c>interaction-only</c>.
    /// </summary>
    public string? Appearance { get; set; }

    /// <summary>
    /// Optional. When the challenge runs, rendered as <c>data-execution</c>: <c>render</c>, or <c>execute</c> to wait
    /// for an explicit <c>turnstile.execute()</c> call.
    /// </summary>
    public string? Execution { get; set; }

    /// <summary>Optional. Whether a failed challenge retries, rendered as <c>data-retry</c>: <c>auto</c> or <c>never</c>.</summary>
    public string? Retry { get; set; }

    /// <summary>
    /// Optional. Milliseconds between automatic retries, rendered as <c>data-retry-interval</c>. Cloudflare accepts a
    /// positive value below 900000.
    /// </summary>
    public int? RetryInterval { get; set; }

    /// <summary>
    /// Optional. What happens when the token expires, rendered as <c>data-refresh-expired</c>: <c>auto</c>,
    /// <c>manual</c>, or <c>never</c>.
    /// </summary>
    public string? RefreshExpired { get; set; }

    /// <summary>
    /// Optional. What happens when an interactive challenge times out, rendered as <c>data-refresh-timeout</c>:
    /// <c>auto</c>, <c>manual</c>, or <c>never</c>.
    /// </summary>
    public string? RefreshTimeout { get; set; }

    /// <summary>
    /// Optional. Whether the widget adds a hidden input carrying the token to its form, rendered as
    /// <c>data-response-field</c>. Set <see langword="false"/> only when script sends the token itself.
    /// </summary>
    public bool? ResponseField { get; set; }

    /// <summary>
    /// Optional. Name of the hidden token input, rendered as <c>data-response-field-name</c>. Cloudflare's default is
    /// <c>cf-turnstile-response</c>; a server that reads another field must be told the new name.
    /// </summary>
    public string? ResponseFieldName { get; set; }

    /// <summary>Optional. The widget's tab order, rendered as <c>data-tabindex</c>.</summary>
    public int? TabIndex { get; set; }

    /// <summary>
    /// Optional. Name of the JavaScript callback invoked when an interactive challenge times out, rendered as
    /// <c>data-timeout-callback</c>.
    /// </summary>
    public string? TimeoutCallback { get; set; }

    /// <summary>
    /// Optional. Name of the JavaScript callback invoked before the challenge turns interactive, rendered as
    /// <c>data-before-interactive-callback</c>.
    /// </summary>
    public string? BeforeInteractiveCallback { get; set; }

    /// <summary>
    /// Optional. Name of the JavaScript callback invoked after an interactive challenge, rendered as
    /// <c>data-after-interactive-callback</c>.
    /// </summary>
    public string? AfterInteractiveCallback { get; set; }

    /// <summary>
    /// Optional. Name of the JavaScript callback invoked when the browser cannot run Turnstile, rendered as
    /// <c>data-unsupported-callback</c>.
    /// </summary>
    public string? UnsupportedCallback { get; set; }

    /// <summary>
    /// Optional. Whether the visitor may send feedback when a challenge fails, rendered as
    /// <c>data-feedback-enabled</c>.
    /// </summary>
    public bool? FeedbackEnabled { get; set; }

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        /*
        <div class="cf-turnstile"
             data-sitekey="_your_site_key_"
             data-callback="onSubmit"
             data-theme="auto">
        </div>
        */

        if (string.IsNullOrWhiteSpace(_options.SiteKey))
        {
            throw new InvalidOperationException(
                "Turnstile tag helpers render the default provider; register it with "
                    + "AddHeadlessCaptcha(b => b.UseTurnstile(...)) — a named-only registration is not rendered by tag helpers."
            );
        }

        output.TagName = "div";
        output.TagMode = TagMode.StartTagAndEndTag;

        output.AddClass("cf-turnstile", HtmlEncoder.Default);
        output.Attributes.Add("data-sitekey", _options.SiteKey);

        _AddIfPresent(output, "data-theme", Theme);
        _AddIfPresent(output, "data-size", Size);
        _AddIfPresent(output, "data-callback", Callback);
        _AddIfPresent(output, "data-error-callback", ErrorCallback);
        _AddIfPresent(output, "data-expired-callback", ExpiredCallback);
        _AddIfPresent(output, "data-action", Action);
        _AddIfPresent(output, "data-cdata", CData);
        _AddIfPresent(output, "data-appearance", Appearance);
        _AddIfPresent(output, "data-execution", Execution);
        _AddIfPresent(output, "data-retry", Retry);
        _AddIfPresent(output, "data-retry-interval", RetryInterval);
        _AddIfPresent(output, "data-refresh-expired", RefreshExpired);
        _AddIfPresent(output, "data-refresh-timeout", RefreshTimeout);
        _AddIfPresent(output, "data-response-field", ResponseField);
        _AddIfPresent(output, "data-response-field-name", ResponseFieldName);
        _AddIfPresent(output, "data-tabindex", TabIndex);
        _AddIfPresent(output, "data-timeout-callback", TimeoutCallback);
        _AddIfPresent(output, "data-before-interactive-callback", BeforeInteractiveCallback);
        _AddIfPresent(output, "data-after-interactive-callback", AfterInteractiveCallback);
        _AddIfPresent(output, "data-unsupported-callback", UnsupportedCallback);
        _AddIfPresent(output, "data-feedback-enabled", FeedbackEnabled);

        var language = string.IsNullOrWhiteSpace(Language) ? languageCodeProvider.GetLanguageCode() : Language;

        _AddIfPresent(output, "data-language", language);
    }

    private static void _AddIfPresent(TagHelperOutput output, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            output.Attributes.Add(name, value);
        }
    }

    private static void _AddIfPresent(TagHelperOutput output, string name, int? value)
    {
        if (value.HasValue)
        {
            // Invariant: a culture with another minus sign or digits would render a value the widget cannot parse.
            output.Attributes.Add(name, value.Value.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void _AddIfPresent(TagHelperOutput output, string name, bool? value)
    {
        if (value.HasValue)
        {
            // bool.ToString() renders "True"/"False"; the widget reads the lowercase JavaScript literals.
            output.Attributes.Add(name, value.Value ? "true" : "false");
        }
    }
}
