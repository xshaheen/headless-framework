// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Captcha;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>Builds a TestServer host with the CAPTCHA filters, a substitute default verifier, and a named one.</summary>
internal sealed class CaptchaTestHost
{
    public const string NamedProvider = "secondary";

    public ICaptchaVerifier DefaultVerifier { get; } = Substitute.For<ICaptchaVerifier>();

    public ICaptchaVerifier NamedVerifier { get; } = Substitute.For<ICaptchaVerifier>();

    public List<CaptchaVerifyRequest> DefaultRequests { get; } = [];

    public List<CaptchaVerifyRequest> NamedRequests { get; } = [];

    public CaptchaTestHost()
    {
        DefaultVerifier
            .VerifyAsync(Arg.Do<CaptchaVerifyRequest>(DefaultRequests.Add), Arg.Any<CancellationToken>())
            .Returns(new CaptchaVerifyResult { Success = true, Action = "login" });

        NamedVerifier
            .VerifyAsync(Arg.Do<CaptchaVerifyRequest>(NamedRequests.Add), Arg.Any<CancellationToken>())
            .Returns(new CaptchaVerifyResult { Success = true, Action = "signup" });
    }

    public async Task<WebApplication> StartAsync(
        Action<WebApplication> map,
        Action<CaptchaAspNetCoreOptions>? configure = null,
        bool registerCaptcha = true,
        Action<IServiceCollection>? services = null,
        Action<WebApplication>? middleware = null,
        CancellationToken cancellationToken = default
    )
    {
        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions { EnvironmentName = Environments.Production }
        );

        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(CaptchaTestHost).Assembly);

        if (configure is null)
        {
            builder.Services.AddHeadlessCaptchaAspNetCore();
        }
        else
        {
            builder.Services.AddHeadlessCaptchaAspNetCore(configure);
        }

        if (registerCaptcha)
        {
            var defaultVerifier = DefaultVerifier;
            var namedVerifier = NamedVerifier;

            builder.Services.AddHeadlessCaptcha(setup =>
            {
                setup.RegisterDefault(
                    CaptchaConstants.TurnstileProvider,
                    s =>
                    {
                        s.AddKeyedSingleton(CaptchaConstants.TurnstileProvider, defaultVerifier);
                        s.TryAddSingleton(defaultVerifier);
                    }
                );
                setup.AddNamed(
                    NamedProvider,
                    instance => instance.RegisterProvider(s => s.AddKeyedSingleton(NamedProvider, namedVerifier))
                );
            });
        }

        services?.Invoke(builder.Services);

        var app = builder.Build();

        app.UseRequestLocalization(options =>
            options
                .SetDefaultCulture("en")
                .AddSupportedCultures("en", "ar", "ar-EG")
                .AddSupportedUICultures("en", "ar", "ar-EG")
        );

        middleware?.Invoke(app);
        map(app);

        await app.StartAsync(cancellationToken);

        return app;
    }
}

public sealed record CaptchaJsonBody(string Name);

public sealed class CaptchaFormModel
{
    public string? Name { get; set; }
}

[ApiController]
[Route("mvc")]
public sealed class CaptchaActionsController : ControllerBase
{
    [HttpPost("json")]
    [RequireCaptcha]
    public IActionResult Json([FromBody] CaptchaJsonBody body) => Ok(body.Name);

    [HttpPost("form")]
    [RequireCaptcha]
    public IActionResult Form([FromForm] CaptchaFormModel model) => Ok(model.Name);

    [HttpPost("named")]
    [RequireCaptcha(ProviderName = CaptchaTestHost.NamedProvider, ExpectedAction = "signup")]
    public IActionResult Named() => Ok("named");

    [HttpPost("open")]
    public IActionResult Open() => Ok("open");
}

[ApiController]
[Route("mvc-protected")]
[RequireCaptcha]
public sealed class CaptchaProtectedController : ControllerBase
{
    [HttpPost("plain")]
    public IActionResult Plain() => Ok("plain");

    [HttpPost("login")]
    [RequireCaptcha(ExpectedAction = "login")]
    public IActionResult Login() => Ok("login");

    [HttpPost("checkout")]
    [RequireCaptcha(ExpectedAction = "checkout")]
    public IActionResult Checkout() => Ok("checkout");

    [HttpPost("skip")]
    [SkipCaptcha]
    public IActionResult Skip() => Ok("skip");
}

[ApiController]
[Route("mvc-skipped")]
[SkipCaptcha]
public sealed class CaptchaSkippedController : ControllerBase
{
    [HttpPost]
    [RequireCaptcha]
    public IActionResult Post() => Ok("skipped");
}
