// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Captcha;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>Builder/DI behavior for Turnstile: default resolution, keyed multi-provider selection, validation.</summary>
public sealed class TurnstileSetupTests : TestBase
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
        using var sp = _BuildProvider(builder => builder.AddNamed("ts", instance =>
            {
                _ = mode switch
                {
                    "action" => instance.UseTurnstile(static _ => { }),
                    "config" => instance.UseTurnstile(_Section("ts", "ck", "cs")),
                    "factory" => instance.UseTurnstile(static (_, _) => { }),
                    _ => throw new ArgumentOutOfRangeException(nameof(mode)),
                };
            }));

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

    [Theory]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData(null, "")]
    [InlineData(null, " ")]
    public void blank_expected_action_or_hostname_fails_options_validation(
        string? expectedAction,
        string? expectedHostName
    )
    {
        using var sp = _BuildProvider(builder =>
            builder.UseTurnstile(options =>
            {
                options.SiteKey = "k";
                options.SiteSecret = "s";
                options.ExpectedAction = expectedAction;
                options.ExpectedHostName = expectedHostName;
            })
        );

        var act = () => _Options(sp);

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void null_verify_base_url_fails_options_validation()
    {
        using var sp = _BuildProvider(builder =>
            builder.UseTurnstile(options =>
            {
                options.SiteKey = "k";
                options.SiteSecret = "s";
                options.VerifyBaseUrl = null!;
            })
        );

        var act = () => _Options(sp);

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task verify_base_url_without_trailing_slash_preserves_path_prefix()
    {
        using var stub = new StubSiteVerifyHandler();
        stub.EnqueueJson(HttpStatusCode.OK, """{"success":true}""");

        var services = new ServiceCollection();
        services.AddHeadlessCaptcha(builder =>
            builder.UseTurnstile(o =>
            {
                o.SiteKey = "k";
                o.SiteSecret = "s";
                o.VerifyBaseUrl = "https://proxy.example.com/captcha";
            })
        );
        services.AddHttpClient(CaptchaConstants.TurnstileProvider).ConfigurePrimaryHttpMessageHandler(() => stub);

        await using var sp = services.BuildServiceProvider();
        var verifier = sp.GetRequiredService<ICaptchaVerifier>();

        var result = await verifier.VerifyAsync(new CaptchaVerifyRequest { Response = "token" }, AbortToken);

        result.Success.Should().BeTrue();
        stub.LastRequest!.RequestUri!.AbsoluteUri.Should()
            .Be("https://proxy.example.com/captcha/turnstile/v0/siteverify");
    }

    [Fact]
    public void primary_handler_disables_auto_redirect_including_host_handlers()
    {
        using var defaultProvider = _BuildProvider(builder =>
            builder.UseTurnstile(o =>
            {
                o.SiteKey = "k";
                o.SiteSecret = "s";
            })
        );

        using var defaultHandler = _BuildPrimaryHandler(defaultProvider, CaptchaConstants.TurnstileProvider);
        _GetAllowAutoRedirect(defaultHandler).Should().BeFalse();

        using var socketsHandler = new SocketsHttpHandler { AllowAutoRedirect = true };
        var socketsServices = new ServiceCollection();
        socketsServices.AddHeadlessCaptcha(builder =>
            builder.UseTurnstile(o =>
            {
                o.SiteKey = "k";
                o.SiteSecret = "s";
            })
        );
        socketsServices
            .AddHttpClient(CaptchaConstants.TurnstileProvider)
            .ConfigurePrimaryHttpMessageHandler(() => socketsHandler);

        using var socketsProvider = socketsServices.BuildServiceProvider();
        _BuildPrimaryHandler(socketsProvider, CaptchaConstants.TurnstileProvider).Should().BeSameAs(socketsHandler);
        socketsHandler.AllowAutoRedirect.Should().BeFalse();

        using var clientHandler = new HttpClientHandler { AllowAutoRedirect = true };
        var clientServices = new ServiceCollection();
        clientServices.AddHeadlessCaptcha(builder =>
            builder.UseTurnstile(o =>
            {
                o.SiteKey = "k";
                o.SiteSecret = "s";
            })
        );
        clientServices
            .AddHttpClient(CaptchaConstants.TurnstileProvider)
            .ConfigurePrimaryHttpMessageHandler(() => clientHandler);

        using var clientProvider = clientServices.BuildServiceProvider();
        _BuildPrimaryHandler(clientProvider, CaptchaConstants.TurnstileProvider).Should().BeSameAs(clientHandler);
        clientHandler.AllowAutoRedirect.Should().BeFalse();
    }

    private static HttpMessageHandler _BuildPrimaryHandler(ServiceProvider sp, string name)
    {
        var factoryOptions = sp.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(name);
        var builder = sp.GetRequiredService<HttpMessageHandlerBuilder>();
        builder.Name = name;

        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        return builder.PrimaryHandler;
    }

    private static bool _GetAllowAutoRedirect(HttpMessageHandler handler) =>
        handler switch
        {
            SocketsHttpHandler sockets => sockets.AllowAutoRedirect,
            HttpClientHandler client => client.AllowAutoRedirect,
            _ => throw new InvalidOperationException($"Unexpected primary handler type: {handler.GetType().Name}"),
        };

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
