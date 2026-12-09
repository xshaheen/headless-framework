// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Captcha;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>Builder/DI behavior for Turnstile: default resolution, keyed multi-provider selection, validation.</summary>
public sealed class TurnstileSetupTests
{
    [Theory]
    [InlineData("action")]
    [InlineData("config")]
    [InlineData("factory")]
    public void default_overloads_configure_options_and_resolve(string mode)
    {
        using var sp = _BuildProvider(builder =>
        {
            _ = mode switch
            {
                "action" => builder.UseTurnstile(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                }),
                "config" => builder.UseTurnstile(_Section("Turnstile", "k", "s")),
                "factory" => builder.UseTurnstile(
                    (o, _) =>
                    {
                        o.SiteKey = "k";
                        o.SiteSecret = "s";
                    }
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };
        });

        sp.GetRequiredService<ICaptchaVerifier>().Should().BeAssignableTo<ITurnstileVerifier>();
        sp.GetRequiredService<ITurnstileVerifier>().Should().NotBeNull();
        sp.GetRequiredService<ICaptchaProvider>()
            .GetVerifier(CaptchaConstants.TurnstileProvider)
            .Should()
            .BeAssignableTo<ITurnstileVerifier>();

        var options = _Options(sp);
        options.SiteKey.Should().Be("k");
        options.SiteSecret.Should().Be("s");
    }

    [Theory]
    [InlineData("action")]
    [InlineData("config")]
    [InlineData("factory")]
    public void named_overloads_resolve_by_name(string mode)
    {
        using var sp = _BuildProvider(builder =>
            builder.AddNamed(
                "ts",
                instance =>
                {
                    _ = mode switch
                    {
                        "action" => instance.UseTurnstile(static _ => { }),
                        "config" => instance.UseTurnstile(_Section("ts", "ck", "cs")),
                        "factory" => instance.UseTurnstile(static (_, _) => { }),
                        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
                    };
                }
            )
        );

        sp.GetRequiredService<ICaptchaProvider>().GetVerifier("ts").Should().BeAssignableTo<ITurnstileVerifier>();
    }

    [Fact]
    public void registering_turnstile_and_recaptcha_resolves_each_and_lists_names()
    {
        using var sp = _BuildProvider(static builder =>
            builder.UseTurnstile(static _ => { }).AddNamed("recaptcha", static i => i.UseReCaptchaV3(static _ => { }))
        );
        var provider = sp.GetRequiredService<ICaptchaProvider>();

        provider.RegisteredNames.Should().BeEquivalentTo([CaptchaConstants.TurnstileProvider, "recaptcha"]);
        provider.GetVerifier("recaptcha").Should().BeAssignableTo<IReCaptchaV3Verifier>();
        provider.GetVerifier(CaptchaConstants.TurnstileProvider).Should().BeAssignableTo<ITurnstileVerifier>();
        sp.GetRequiredService<ICaptchaVerifier>().Should().BeAssignableTo<ITurnstileVerifier>();
    }

    [Theory]
    [InlineData("k", "", null)]
    [InlineData("k", "s", "not-a-url")]
    [InlineData("k", "s", "http://captcha.example.com/")]
    [InlineData("k", "s", "http://10.0.0.10/")]
    [InlineData("k", "s", "https://user:password@captcha.example.com/")]
    public void invalid_options_fail_validation(string key, string secret, string? verifyBaseUrl)
    {
        using var sp = _BuildProvider(builder =>
            builder.UseTurnstile(_Section("Turnstile", key, secret, verifyBaseUrl))
        );

        var act = () => _Options(sp);

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("http://localhost:5000/")]
    [InlineData("http://127.0.0.1:5000/")]
    [InlineData("http://[::1]:5000/")]
    public void loopback_http_verify_base_url_passes_options_validation(string verifyBaseUrl)
    {
        using var sp = _BuildProvider(builder => builder.UseTurnstile(_Section("Turnstile", "k", "s", verifyBaseUrl)));

        _Options(sp).VerifyBaseUrl.Should().Be(verifyBaseUrl);
    }

    [Fact]
    public void resolving_unregistered_name_throws_actionable_error()
    {
        using var sp = _BuildProvider(static builder => builder.UseTurnstile(static _ => { }));
        var provider = sp.GetRequiredService<ICaptchaProvider>();

        var act = () => provider.GetVerifier("nonexistent");

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*nonexistent*")
            .WithMessage($"*{CaptchaConstants.TurnstileProvider}*");
    }

    private static ServiceProvider _BuildProvider(Action<HeadlessCaptchaSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessCaptcha(configure);

        return services.BuildServiceProvider();
    }

    private static TurnstileOptions _Options(ServiceProvider sp)
    {
        return sp.GetRequiredService<IOptionsMonitor<TurnstileOptions>>().Get(CaptchaConstants.TurnstileProvider);
    }

    private static IConfigurationSection _Section(
        string section,
        string key,
        string secret,
        string? verifyBaseUrl = null
    )
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [$"{section}:SiteKey"] = key,
            [$"{section}:SiteSecret"] = secret,
        };

        if (verifyBaseUrl is not null)
        {
            values[$"{section}:VerifyBaseUrl"] = verifyBaseUrl;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection(section);
    }
}
