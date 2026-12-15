// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Captcha;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>Registration overloads and validation of <see cref="CaptchaAspNetCoreOptions"/>.</summary>
public sealed class CaptchaAspNetCoreSetupTests : TestBase
{
    [Fact]
    public void parameterless_overload_registers_defaults()
    {
        var options = _Resolve(s => s.AddHeadlessCaptchaAspNetCore());

        options.HeaderName.Should().Be(CaptchaAspNetCoreOptions.DefaultHeaderName);
        options.FormFieldNames.Should().BeEmpty();
        options.AllowFormToken.Should().BeTrue();
        options.AllowMultipartFormToken.Should().BeFalse();
        options.MaxFormBodyBytes.Should().Be(64 * 1024);
        options.MaxTokenLength.Should().Be(4096);
        options.DefaultProviderName.Should().BeNull();
    }

    [Fact]
    public void configuration_overload_binds_and_replaces_form_field_names()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["HeaderName"] = "X-Turnstile",
                    ["FormFieldNames:0"] = "captcha",
                    ["AllowMultipartFormToken"] = "true",
                    ["DefaultProviderName"] = "secondary",
                }
            )
            .Build();

        var options = _Resolve(s => s.AddHeadlessCaptchaAspNetCore(configuration));

        options.HeaderName.Should().Be("X-Turnstile");
        options.FormFieldNames.Should().Equal("captcha");
        options.AllowMultipartFormToken.Should().BeTrue();
        options.DefaultProviderName.Should().Be("secondary");
    }

    [Fact]
    public void action_overloads_configure_the_options()
    {
        _Resolve(s => s.AddHeadlessCaptchaAspNetCore(o => o.MaxTokenLength = 10)).MaxTokenLength.Should().Be(10);

        _Resolve(s => s.AddHeadlessCaptchaAspNetCore((o, sp) => o.MaxFormBodyBytes = sp is null ? 0 : 20))
            .MaxFormBodyBytes.Should()
            .Be(20);
    }

    [Theory]
    [InlineData("header")]
    [InlineData("field")]
    [InlineData("body")]
    [InlineData("token")]
    [InlineData("provider")]
    public void invalid_options_fail_validation(string invalid)
    {
        var act = () =>
            _Resolve(s =>
                s.AddHeadlessCaptchaAspNetCore(o =>
                {
                    switch (invalid)
                    {
                        case "header":
                            o.HeaderName = "";
                            break;
                        case "field":
                            o.FormFieldNames.Add(" ");
                            break;
                        case "body":
                            o.MaxFormBodyBytes = 0;
                            break;
                        case "token":
                            o.MaxTokenLength = 0;
                            break;
                        case "provider":
                            o.DefaultProviderName = " ";
                            break;
                    }
                })
            );

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void overloads_reject_null_arguments()
    {
        var services = new ServiceCollection();

        FluentActions
            .Invoking(() => services.AddHeadlessCaptchaAspNetCore((IConfiguration)null!))
            .Should()
            .Throw<ArgumentNullException>();
        FluentActions
            .Invoking(() => services.AddHeadlessCaptchaAspNetCore((Action<CaptchaAspNetCoreOptions>)null!))
            .Should()
            .Throw<ArgumentNullException>();
        FluentActions
            .Invoking(() =>
                services.AddHeadlessCaptchaAspNetCore((Action<CaptchaAspNetCoreOptions, IServiceProvider>)null!)
            )
            .Should()
            .Throw<ArgumentNullException>();
    }

    private static CaptchaAspNetCoreOptions _Resolve(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        register(services);

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<CaptchaAspNetCoreOptions>>().Value;
    }
}
