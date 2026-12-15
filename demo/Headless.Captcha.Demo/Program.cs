// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Captcha;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();

// Compose multiple CAPTCHA providers behind one abstraction, bound from the Headless:Captcha:* sections:
//  - Turnstile as the default provider (its tag helpers render the default widget),
//  - reCAPTCHA v3 as a named provider, selected at runtime through ICaptchaProvider.
builder.Services.AddHeadlessCaptcha(captcha =>
    captcha
        .UseTurnstile(builder.Configuration.GetSection("Headless:Captcha:Turnstile"))
        .AddNamed("recaptcha", i => i.UseReCaptchaV3(builder.Configuration.GetSection("Headless:Captcha:ReCaptchaV3")))
);

// Endpoint filters that refuse a request without a valid token before the endpoint binds its body.
builder.Services.AddHeadlessCaptchaAspNetCore();

var app = builder.Build();

app.UseDeveloperExceptionPage();
app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();
app.MapRazorPages();

// A script client sends the token in the X-Captcha-Token header; a form post sends the widget's hidden field.
// Without a valid token the endpoint answers 400 with error.code g:captcha_required or g:invalid_captcha.
app.MapPost("/api/contact", () => Results.Ok(new { received = true })).RequireCaptcha();

await app.RunAsync();
