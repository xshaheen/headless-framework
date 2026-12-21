// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Encodings.Web;
using Headless;
using Headless.HtmlRendering;
using Headless.HtmlRendering.Razor;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Tests.Templates;

namespace Tests;

public sealed class SetupHtmlRenderingTests : TestBase
{
    [Fact]
    public void should_throw_when_no_provider_is_selected()
    {
        var services = new ServiceCollection();

        var act = () => services.AddHeadlessHtmlRendering(_ => { });

        act.Should().Throw<InvalidOperationException>().WithMessage("*UseRazor*");
        services.Should().BeEmpty();
    }

    [Fact]
    public void should_throw_when_multiple_providers_are_selected()
    {
        var services = new ServiceCollection();

        var act = () => services.AddHeadlessHtmlRendering(setup => setup.UseRazor().UseRazor());

        act.Should().Throw<InvalidOperationException>().WithMessage("*only one provider*");
        services.Should().BeEmpty();
    }

    [Fact]
    public void should_throw_when_add_headless_html_rendering_is_called_twice()
    {
        var services = new ServiceCollection();
        services.AddHeadlessHtmlRendering(setup => setup.UseRazor());

        var act = () => services.AddHeadlessHtmlRendering(setup => setup.UseRazor());

        act.Should().Throw<InvalidOperationException>().WithMessage("*already called*");
    }

    [Fact]
    public async Task should_bind_options_from_configuration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["DefaultCulture"] = "ar-EG" }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessHtmlRendering(setup => setup.UseRazor(config));

        await using var provider = services.BuildServiceProvider();
        var renderer = provider.GetRequiredService<IHtmlRenderer>();

        using var _ = CultureHelper.Use("en-US");
        var html = await renderer.RenderAsync<ParameterlessDocTemplate>(cancellationToken: AbortToken);

        html.Should().Contain("lang=\"ar-EG\"").And.Contain("dir=\"rtl\"");
    }

    [Fact]
    public async Task should_configure_options_with_service_provider_overload()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(HtmlEncoder.Default);
        services.AddHeadlessHtmlRendering(setup =>
            setup.UseRazor((options, sp) => options.HtmlEncoder = sp.GetRequiredService<HtmlEncoder>())
        );

        await using var provider = services.BuildServiceProvider();
        var renderer = provider.GetRequiredService<IHtmlRenderer>();

        var model = new InvoicePrintModel
        {
            Title = "فاتورة",
            InvoiceNumber = "INV-1",
            CustomerName = "أحمد",
            PhoneNumber = "+201001234567",
            Lines = [new("خدمة", 10m)],
        };

        var html = await renderer.RenderAsync<InvoicePrintTemplate, InvoicePrintModel>(
            model,
            HtmlRenderOptions.ForCulture("ar-EG"),
            AbortToken
        );

        // HtmlEncoder.Default encodes Arabic text to numeric entities (proving the custom encoder took effect).
        html.Should().Contain("&#x");
    }

    [Fact]
    public async Task should_fail_host_startup_when_default_culture_is_invalid()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["HtmlRendering:DefaultCulture"] = "xx-INVALID" }
        );
        builder.Services.AddHeadlessHtmlRendering(setup =>
            setup.UseRazor(builder.Configuration.GetSection("HtmlRendering"))
        );

        using var host = builder.Build();
        var act = () => host.StartAsync(AbortToken);

        await act.Should()
            .ThrowAsync<OptionsValidationException>()
            .WithMessage("*DefaultCulture*not a valid culture code*");
    }

    [Fact]
    public async Task should_activate_razor_renderer_without_explicit_add_logging()
    {
        var services = new ServiceCollection();
        services.AddHeadlessHtmlRendering(setup => setup.UseRazor());

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var renderer = provider.GetRequiredService<IHtmlRenderer>();

        var html = await renderer.RenderAsync<ParameterlessDocTemplate>(
            HtmlRenderOptions.ForCulture("en-US"),
            AbortToken
        );

        html.Should().Contain("lang=\"en-US\"");
    }
}
