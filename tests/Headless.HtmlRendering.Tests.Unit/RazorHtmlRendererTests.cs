// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using System.Text.Encodings.Web;
using Headless;
using Headless.HtmlRendering;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Tests.Templates;

namespace Tests;

public sealed class RazorHtmlRendererTests : TestBase
{
    private static ServiceProvider _CreateProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IScopedGreetingService, ScopedGreetingService>();
        services.AddHeadlessHtmlRendering();
        configure?.Invoke(services);

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    [Fact]
    public async Task should_html_encode_untrusted_markup_and_emit_clean_utf8_arabic_by_default()
    {
        await using var provider = _CreateProvider();
        var renderer = provider.GetRequiredService<IHtmlRenderer>();

        var model = new InvoicePrintModel
        {
            Title = "فاتورة ضريبية <script>alert(1)</script>",
            InvoiceNumber = "INV-2026-0042",
            CustomerName = "أحمد محمد",
            PhoneNumber = "+20 100 123 4567",
            Lines = [new("استشارة هندسية", 1234.5m)],
        };

        using var _ = CultureHelper.Use("en-US");
        var html = await renderer.RenderAsync<InvoicePrintTemplate, InvoicePrintModel>(
            model,
            HtmlRenderOptions.ForCulture("ar-EG"),
            AbortToken
        );

        html.Should().Contain("<html lang=\"ar-EG\" dir=\"rtl\">");
        html.Should().Contain("أحمد محمد");
        html.Should().Contain("استشارة هندسية");
        html.Should().Contain("font-family: 'Noto Sans Arabic'");
        html.Should().NotContain("&#x6");
        html.Should().Contain("&lt;script&gt;alert(1)&lt;/script&gt;");
        html.Should().NotContain("<script>");

        // Outer ambient culture must be untouched after render.
        CultureInfo.CurrentCulture.Name.Should().Be("en-US");
        CultureInfo.CurrentUICulture.Name.Should().Be("en-US");
    }

    [Fact]
    public async Task should_not_mutate_host_html_encoder_registration()
    {
        await using var provider = _CreateProvider(services => services.AddSingleton(HtmlEncoder.Default));
        var renderer = provider.GetRequiredService<IHtmlRenderer>();

        var html = await renderer.RenderAsync<InvoicePrintTemplate, InvoicePrintModel>(
            new InvoicePrintModel
            {
                Title = "فاتورة",
                InvoiceNumber = "INV-1",
                CustomerName = "أحمد",
                PhoneNumber = "+2010",
                Lines = [],
            },
            HtmlRenderOptions.ForCulture("ar-EG"),
            AbortToken
        );

        // Host's HtmlEncoder stays HtmlEncoder.Default, while RazorHtmlRenderer uses its own UnicodeRanges.All default.
        provider.GetRequiredService<HtmlEncoder>().Should().BeSameAs(HtmlEncoder.Default);
        html.Should().Contain("أحمد").And.NotContain("&#x6");
    }

    [Fact]
    public async Task should_support_distinct_formatting_and_ui_cultures()
    {
        await using var provider = _CreateProvider();
        var renderer = provider.GetRequiredService<IHtmlRenderer>();

        using var _ = CultureHelper.Use("fr-FR");
        var html = await renderer.RenderAsync<InvoicePrintTemplate, InvoicePrintModel>(
            new InvoicePrintModel
            {
                Title = "فاتورة",
                InvoiceNumber = "INV-9",
                CustomerName = "سارة",
                PhoneNumber = "+2010",
                Lines = [new("اشتراك", 1234.5m)],
            },
            HtmlRenderOptions.ForCulture("en-US", uiCulture: "ar-EG"),
            AbortToken
        );

        html.Should().Contain("<html lang=\"ar-EG\" dir=\"rtl\">");
        html.Should().Contain("<th>البند</th>");
        html.Should().Contain("1,234.50");
        CultureInfo.CurrentCulture.Name.Should().Be("fr-FR");
        CultureInfo.CurrentUICulture.Name.Should().Be("fr-FR");
    }

    [Fact]
    public async Task should_override_only_ui_culture_when_formatting_culture_is_null()
    {
        await using var provider = _CreateProvider();
        var renderer = provider.GetRequiredService<IHtmlRenderer>();

        using var _ = CultureHelper.Use("en-US");
        var html = await renderer.RenderAsync<ParameterlessDocTemplate>(
            new HtmlRenderOptions { UiCulture = CultureInfo.GetCultureInfo("ar-EG") },
            AbortToken
        );

        html.Should().Contain("lang=\"ar-EG\"").And.Contain("dir=\"rtl\"");
        html.Should().Contain("Formatted=1,234.50");
    }

    [Fact]
    public async Task should_restore_ambient_culture_when_component_throws()
    {
        await using var provider = _CreateProvider();
        var renderer = provider.GetRequiredService<IHtmlRenderer>();

        using var _ = CultureHelper.Use("en-US");
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [nameof(MultiParamTemplate.Name)] = "Test",
            [nameof(MultiParamTemplate.YieldAsync)] = true,
            [nameof(MultiParamTemplate.ThrowAfterYield)] = true,
        };

        var act = () =>
            renderer
                .RenderAsync<MultiParamTemplate>(parameters, HtmlRenderOptions.ForCulture("ar-EG"), AbortToken)
                .AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Simulated template failure.");
        CultureInfo.CurrentCulture.Name.Should().Be("en-US");
        CultureInfo.CurrentUICulture.Name.Should().Be("en-US");
    }

    [Fact]
    public async Task should_isolate_cultures_across_concurrent_async_renders()
    {
        await using var provider = _CreateProvider();
        var renderer = provider.GetRequiredService<IHtmlRenderer>();

        var arNumber = 1234.5m.ToString("N2", CultureInfo.GetCultureInfo("ar-EG"));
        var enNumber = 1234.5m.ToString("N2", CultureInfo.GetCultureInfo("en-US"));
        var frNumber = 1234.5m.ToString("N2", CultureInfo.GetCultureInfo("fr-FR"));

        var tasks = Enumerable
            .Range(0, 60)
            .Select(async index =>
            {
                var (culture, expectedDir, expectedNumber) = (index % 3) switch
                {
                    0 => ("ar-EG", "rtl", arNumber),
                    1 => ("en-US", "ltr", enNumber),
                    _ => ("fr-FR", "ltr", frNumber),
                };

                var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [nameof(MultiParamTemplate.Name)] = $"User-{index}",
                    [nameof(MultiParamTemplate.Amount)] = 1234.5m,
                    [nameof(MultiParamTemplate.YieldAsync)] = true,
                };

                var html = await renderer.RenderAsync<MultiParamTemplate>(
                    parameters,
                    HtmlRenderOptions.ForCulture(culture),
                    AbortToken
                );

                html.Should().Contain($"data-lang=\"{culture}\"");
                html.Should().Contain($"data-dir=\"{expectedDir}\"");
                WebUtility.HtmlDecode(html).Should().Contain($"ScopedPrefix:User-{index}:{expectedNumber}");
            });

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task should_honor_pre_canceled_token()
    {
        await using var provider = _CreateProvider();
        var renderer = provider.GetRequiredService<IHtmlRenderer>();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => renderer.RenderAsync<ParameterlessDocTemplate>(cancellationToken: cts.Token).AsTask();

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_dispose_scoped_services_after_render_completes()
    {
        var tracked = new List<ScopedGreetingService>();
        await using var provider = _CreateProvider(services =>
        {
            services.AddScoped<IScopedGreetingService>(_ =>
            {
                var instance = new ScopedGreetingService();
                tracked.Add(instance);
                return instance;
            });
        });

        var renderer = provider.GetRequiredService<IHtmlRenderer>();
        var html = await renderer.RenderAsync<MultiParamTemplate>(
            new Dictionary<string, object?>(StringComparer.Ordinal) { [nameof(MultiParamTemplate.Name)] = "Lina" },
            AbortToken
        );

        html.Should().Contain("ScopedPrefix:Lina:");
        tracked.Should().ContainSingle().Which.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_honor_mid_render_cancellation_restore_culture_and_dispose_scope()
    {
        var tracked = new List<ScopedGreetingService>();
        await using var provider = _CreateProvider(services =>
        {
            services.AddScoped<IScopedGreetingService>(_ =>
            {
                var instance = new ScopedGreetingService();
                tracked.Add(instance);
                return instance;
            });
        });

        var renderer = provider.GetRequiredService<IHtmlRenderer>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var _ = CultureHelper.Use("en-US");

        var renderTask = renderer
            .RenderAsync<CancellableAsyncTemplate>(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [nameof(CancellableAsyncTemplate.Entered)] = entered,
                    [nameof(CancellableAsyncTemplate.Release)] = release,
                },
                HtmlRenderOptions.ForCulture("ar-EG"),
                cts.Token
            )
            .AsTask();

        await entered.Task.Bounded();
        await cts.CancelAsync();

        var act = async () => await renderTask.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();

        CultureInfo.CurrentCulture.Name.Should().Be("en-US");
        CultureInfo.CurrentUICulture.Name.Should().Be("en-US");
        tracked.Should().ContainSingle().Which.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_expose_configured_html_encoder_through_injected_service_provider_and_is_service()
    {
        var customEncoder = HtmlEncoder.Create(System.Text.Unicode.UnicodeRanges.BasicLatin);
        await using var overriddenProvider = _CreateProvider(services =>
        {
            services.AddSingleton(HtmlEncoder.Default);
            services.Configure<HtmlRenderingOptions>(options => options.HtmlEncoder = customEncoder);
        });

        var overriddenHtml = await overriddenProvider
            .GetRequiredService<IHtmlRenderer>()
            .RenderAsync<ServiceProviderProbeComponent>(HtmlRenderOptions.ForCulture("en-US"), AbortToken);

        overriddenHtml.Should().Contain("SameEncoder=True;IsService=True;IsKeyedNull=True;IsKeyedOther=False");

        // Also verify on a host where HtmlEncoder is not registered globally (e.g. a worker host).
        await using var workerProvider = _CreateProvider();
        var workerHtml = await workerProvider
            .GetRequiredService<IHtmlRenderer>()
            .RenderAsync<ServiceProviderProbeComponent>(HtmlRenderOptions.ForCulture("en-US"), AbortToken);

        workerHtml.Should().Contain("SameEncoder=True;IsService=True;IsKeyedNull=True;IsKeyedOther=False");
    }

    private sealed class ServiceProviderProbeComponent : ComponentBase
    {
        [Inject]
        public IServiceProvider ServiceProvider { get; set; } = null!;

        [Inject]
        public HtmlEncoder DirectEncoder { get; set; } = null!;

        [Inject]
        public IServiceProviderIsService IsServiceProvider { get; set; } = null!;

        [Inject]
        public IServiceProviderIsKeyedService IsKeyedServiceProvider { get; set; } = null!;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var resolvedEncoder = ServiceProvider.GetService<HtmlEncoder>();
            var sameEncoder = ReferenceEquals(resolvedEncoder, DirectEncoder);
            var isService = IsServiceProvider.IsService(typeof(HtmlEncoder));
            var isKeyedNull = IsKeyedServiceProvider.IsKeyedService(typeof(HtmlEncoder), serviceKey: null);
            var isKeyedOther = IsKeyedServiceProvider.IsKeyedService(typeof(HtmlEncoder), serviceKey: "other");

            builder.AddContent(
                0,
                $"SameEncoder={sameEncoder};IsService={isService};IsKeyedNull={isKeyedNull};IsKeyedOther={isKeyedOther}"
            );
        }
    }
}
