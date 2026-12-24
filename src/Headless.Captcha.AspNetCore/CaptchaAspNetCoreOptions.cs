// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Captcha;

/// <summary>
/// Where the CAPTCHA filters read the client token from, how much they read, and which verifier an endpoint without
/// its own provider name uses. Configure it with <c>AddHeadlessCaptchaAspNetCore</c>.
/// </summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class CaptchaAspNetCoreOptions
{
    /// <summary>The canonical configuration section path for CAPTCHA ASP.NET Core options (<c>Headless:Captcha:AspNetCore</c>).</summary>
    public const string SectionPath = "Headless:Captcha:AspNetCore";

    /// <summary>The default for <see cref="HeaderName"/>.</summary>
    public const string DefaultHeaderName = "X-Captcha-Token";

    /// <summary>
    /// The request header the filters read the token from first. Defaults to <see cref="DefaultHeaderName"/>.
    /// </summary>
    public string HeaderName { get; set; } = DefaultHeaderName;

    /// <summary>
    /// The form fields the filters read the token from, in order, when the header is absent. Left empty, it becomes
    /// <c>["cf-turnstile-response", "g-recaptcha-response"]</c>, the fields the Turnstile and reCAPTCHA widgets post.
    /// </summary>
    // Empty rather than pre-filled: configuration binding appends to a collection that already holds items, so a
    // non-empty default would survive every configured list.
    public IList<string> FormFieldNames { get; set; } = [];

    /// <summary>
    /// Whether the filters read the token from an <c>application/x-www-form-urlencoded</c> body when the header is
    /// absent. Defaults to <see langword="true"/>. When <see langword="false"/>, the filters read no body at all,
    /// <see cref="AllowMultipartFormToken"/> included.
    /// </summary>
    public bool AllowFormToken { get; set; } = true;

    /// <summary>
    /// Whether the filters also read the token from a <c>multipart/form-data</c> body. Defaults to
    /// <see langword="false"/>, because reading a multipart body buffers every uploaded file before the token is
    /// checked. Applies only when <see cref="AllowFormToken"/> is <see langword="true"/>, and uses the application's
    /// own form limits.
    /// </summary>
    public bool AllowMultipartFormToken { get; set; }

    /// <summary>
    /// The largest <c>application/x-www-form-urlencoded</c> body, in bytes, the filters read to find the token.
    /// Defaults to 64 KiB. A larger body is refused with <c>400</c> <see cref="CaptchaErrors.Codes.InvalidCaptcha"/>.
    /// </summary>
    public int MaxFormBodyBytes { get; set; } = 64 * 1024;

    /// <summary>
    /// The longest token, in characters, the filters send to the provider. Defaults to 4096. A longer token is refused
    /// with <c>400</c> <see cref="CaptchaErrors.Codes.InvalidCaptcha"/> without calling the provider.
    /// </summary>
    public int MaxTokenLength { get; set; } = 4096;

    /// <summary>
    /// The named provider an endpoint without its own provider name verifies against, resolved through
    /// <see cref="ICaptchaProvider.GetVerifier"/>. Defaults to <see langword="null"/>: the default (unkeyed)
    /// <see cref="ICaptchaVerifier"/>.
    /// </summary>
    public string? DefaultProviderName { get; set; }
}

internal sealed class CaptchaAspNetCoreOptionsValidator : AbstractValidator<CaptchaAspNetCoreOptions>
{
    public CaptchaAspNetCoreOptionsValidator()
    {
        RuleFor(x => x.HeaderName).NotEmpty();
        RuleFor(x => x.FormFieldNames).NotNull();
        RuleForEach(x => x.FormFieldNames).NotEmpty();
        RuleFor(x => x.MaxFormBodyBytes).GreaterThan(0);
        RuleFor(x => x.MaxTokenLength).GreaterThan(0);
        RuleFor(x => x.DefaultProviderName)
            .Must(name => name is null || !string.IsNullOrWhiteSpace(name))
            .WithMessage("DefaultProviderName must be null or a non-empty provider name.");
    }
}
