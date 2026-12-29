// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Captcha;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>Builder/DI behavior for reCAPTCHA: default resolution and the IConfiguration overload binding.</summary>
public sealed class ReCaptchaSetupTests : TestBase
{
    [Theory]
    [InlineData("action")]
    [InlineData("config")]
    [InlineData("factory")]
    public void v3_default_overloads_configure_options_and_resolve(string mode)
    {
        using var sp = _BuildProvider(builder =>
        {
            _ = mode switch
            {
                "action" => builder.UseReCaptchaV3(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                }),
                "config" => builder.UseReCaptchaV3(_Section("ReCaptchaV3", "k", "s", "https://example.test/")),
                "factory" => builder.UseReCaptchaV3(
                    (o, _) =>
                    {
                        o.SiteKey = "k";
                        o.SiteSecret = "s";
                    }
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };
        });

        sp.GetRequiredService<ICaptchaVerifier>().Should().BeAssignableTo<IReCaptchaV3Verifier>();
        sp.GetRequiredService<IReCaptchaV3Verifier>().Should().NotBeNull();

        var options = _Options(sp, CaptchaConstants.ReCaptchaV3Provider);
        options.SiteKey.Should().Be("k");
        options.SiteSecret.Should().Be("s");
        options.MinimumScore.Should().Be(0f);
        options.ExpectedAction.Should().BeNull();
        options.ExpectedHostName.Should().BeNull();

        if (string.Equals(mode, "config", StringComparison.Ordinal))
        {
            options.VerifyBaseUrl.Should().Be("https://example.test/");
        }
    }

    [Theory]
    [InlineData("action")]
    [InlineData("config")]
    [InlineData("factory")]
    public void v2_default_overloads_configure_options_and_resolve(string mode)
    {
        using var sp = _BuildProvider(builder =>
        {
            _ = mode switch
            {
                "action" => builder.UseReCaptchaV2(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                }),
                "config" => builder.UseReCaptchaV2(_Section("ReCaptchaV2", "k", "s")),
                "factory" => builder.UseReCaptchaV2(
                    (o, _) =>
                    {
                        o.SiteKey = "k";
                        o.SiteSecret = "s";
                    }
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };
        });

        sp.GetRequiredService<ICaptchaVerifier>().Should().NotBeNull();
        sp.GetService<IReCaptchaV3Verifier>().Should().BeNull();

        var options = _Options(sp, CaptchaConstants.ReCaptchaV2Provider);
        options.SiteKey.Should().Be("k");
        options.SiteSecret.Should().Be("s");
    }

    [Theory]
    [InlineData(true, "action")]
    [InlineData(true, "config")]
    [InlineData(true, "factory")]
    [InlineData(false, "action")]
    [InlineData(false, "config")]
    [InlineData(false, "factory")]
    public void named_overloads_resolve_by_name(bool isV3, string mode)
    {
        using var sp = _BuildProvider(builder => builder.AddNamed("named", instance =>
            {
                _ = (isV3, mode) switch
                {
                    (true, "action") => instance.UseReCaptchaV3(static _ => { }),
                    (true, "config") => instance.UseReCaptchaV3(_Section("ReCaptchaV3", "ck", "cs")),
                    (true, "factory") => instance.UseReCaptchaV3(static (_, _) => { }),
                    (false, "action") => instance.UseReCaptchaV2(static _ => { }),
                    (false, "config") => instance.UseReCaptchaV2(_Section("ReCaptchaV2", "ck", "cs")),
                    (false, "factory") => instance.UseReCaptchaV2(static (_, _) => { }),
                    _ => throw new ArgumentOutOfRangeException(nameof(mode)),
                };
            }));

        var verifier = sp.GetRequiredService<ICaptchaProvider>().GetVerifier("named");
        if (isV3)
        {
            verifier.Should().BeAssignableTo<IReCaptchaV3Verifier>();
        }
        else
        {
            verifier.Should().NotBeNull();
            verifier.Should().NotBeAssignableTo<IReCaptchaV3Verifier>();
        }
    }

    [Theory]
    [InlineData("", "s", null)]
    [InlineData("k", "", null)]
    [InlineData("k", "s", "not-a-url")]
    [InlineData("k", "s", "http://captcha.example.com/")]
    [InlineData("k", "s", "http://10.0.0.10/")]
    [InlineData("k", "s", "https://user:password@captcha.example.com/")]
    public void invalid_credentials_or_base_url_fail_options_validation(
        string key,
        string secret,
        string? verifyBaseUrl
    )
    {
        using var sp = _BuildProvider(builder =>
            builder.UseReCaptchaV3(_Section("ReCaptchaV3", key, secret, verifyBaseUrl))
        );

        var act = () => _Options(sp, CaptchaConstants.ReCaptchaV3Provider);

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData(-0.1f, null, null)]
    [InlineData(1.1f, null, null)]
    [InlineData(0.5f, "", null)]
    [InlineData(0.5f, null, " ")]
    public void invalid_verdict_policy_fails_options_validation(
        float minimumScore,
        string? expectedAction,
        string? expectedHostName
    )
    {
        using var sp = _BuildProvider(builder =>
            builder.UseReCaptchaV3(options =>
            {
                options.SiteKey = "k";
                options.SiteSecret = "s";
                options.MinimumScore = minimumScore;
                options.ExpectedAction = expectedAction;
                options.ExpectedHostName = expectedHostName;
            })
        );

        var act = () => _Options(sp, CaptchaConstants.ReCaptchaV3Provider);

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("http://localhost:5000/")]
    [InlineData("http://127.0.0.1:5000/")]
    [InlineData("http://[::1]:5000/")]
    public void loopback_http_verify_base_url_passes_options_validation(string verifyBaseUrl)
    {
        using var sp = _BuildProvider(builder =>
            builder.UseReCaptchaV3(_Section("ReCaptchaV3", "k", "s", verifyBaseUrl))
        );

        _Options(sp, CaptchaConstants.ReCaptchaV3Provider).VerifyBaseUrl.Should().Be(verifyBaseUrl);
    }

    [Fact]
    public void null_verify_base_url_fails_options_validation()
    {
        using var sp = _BuildProvider(builder =>
            builder.UseReCaptchaV3(options =>
            {
                options.SiteKey = "k";
                options.SiteSecret = "s";
                options.VerifyBaseUrl = null!;
            })
        );

        var act = () => _Options(sp, CaptchaConstants.ReCaptchaV3Provider);

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task verify_base_url_without_trailing_slash_preserves_path_prefix(bool isV3)
    {
        using var stub = new StubSiteVerifyHandler();
        stub.EnqueueJson(HttpStatusCode.OK, isV3 ? """{"success":true,"score":0.9}""" : """{"success":true}""");

        var providerName = isV3 ? CaptchaConstants.ReCaptchaV3Provider : CaptchaConstants.ReCaptchaV2Provider;
        var services = new ServiceCollection();
        services.AddHeadlessCaptcha(builder =>
        {
            if (isV3)
            {
                builder.UseReCaptchaV3(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                    o.VerifyBaseUrl = "https://proxy.example.com/captcha";
                });
            }
            else
            {
                builder.UseReCaptchaV2(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                    o.VerifyBaseUrl = "https://proxy.example.com/captcha";
                });
            }
        });
        services.AddHttpClient(providerName).ConfigurePrimaryHttpMessageHandler(() => stub);

        await using var sp = services.BuildServiceProvider();
        var verifier = sp.GetRequiredService<ICaptchaVerifier>();

        var result = await verifier.VerifyAsync(new CaptchaVerifyRequest { Response = "token" }, AbortToken);

        result.Success.Should().BeTrue();
        stub.LastRequest!.RequestUri!.AbsoluteUri.Should()
            .Be("https://proxy.example.com/captcha/recaptcha/api/siteverify");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void primary_handler_disables_auto_redirect_including_host_handlers(bool isV3)
    {
        var providerName = isV3 ? CaptchaConstants.ReCaptchaV3Provider : CaptchaConstants.ReCaptchaV2Provider;

        using var defaultProvider = _BuildProvider(builder =>
        {
            if (isV3)
            {
                builder.UseReCaptchaV3(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                });
            }
            else
            {
                builder.UseReCaptchaV2(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                });
            }
        });

        using var defaultHandler = _BuildPrimaryHandler(defaultProvider, providerName);
        _GetAllowAutoRedirect(defaultHandler).Should().BeFalse();

        using var socketsHandler = new SocketsHttpHandler { AllowAutoRedirect = true };
        var socketsServices = new ServiceCollection();
        socketsServices.AddHeadlessCaptcha(builder =>
        {
            if (isV3)
            {
                builder.UseReCaptchaV3(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                });
            }
            else
            {
                builder.UseReCaptchaV2(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                });
            }
        });
        socketsServices.AddHttpClient(providerName).ConfigurePrimaryHttpMessageHandler(() => socketsHandler);

        using var socketsProvider = socketsServices.BuildServiceProvider();
        _BuildPrimaryHandler(socketsProvider, providerName).Should().BeSameAs(socketsHandler);
        socketsHandler.AllowAutoRedirect.Should().BeFalse();

        using var clientHandler = new HttpClientHandler { AllowAutoRedirect = true };
        var clientServices = new ServiceCollection();
        clientServices.AddHeadlessCaptcha(builder =>
        {
            if (isV3)
            {
                builder.UseReCaptchaV3(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                });
            }
            else
            {
                builder.UseReCaptchaV2(o =>
                {
                    o.SiteKey = "k";
                    o.SiteSecret = "s";
                });
            }
        });
        clientServices.AddHttpClient(providerName).ConfigurePrimaryHttpMessageHandler(() => clientHandler);

        using var clientProvider = clientServices.BuildServiceProvider();
        _BuildPrimaryHandler(clientProvider, providerName).Should().BeSameAs(clientHandler);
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

    private static ServiceProvider _BuildProvider(Action<HeadlessCaptchaSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessCaptcha(configure);

        return services.BuildServiceProvider();
    }

    private static ReCaptchaOptions _Options(ServiceProvider sp, string provider)
    {
        return sp.GetRequiredService<IOptionsMonitor<ReCaptchaOptions>>().Get(provider);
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
