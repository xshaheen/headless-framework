// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Dashboard;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tests.Modules.Fixtures;

namespace Tests.Setup;

public sealed class SetupDashboardTests : TestBase
{
    [Fact]
    public void should_throw_naming_every_auth_mode_when_no_auth_mode_is_chosen()
    {
        var services = new ServiceCollection();

        var act = () => services.AddHeadlessDashboard(dashboard => dashboard.SetBasePath("/ops"));

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("WithHostAuthentication");
        message.Should().Contain("WithBasicAuth");
        message.Should().Contain("WithApiKey");
        message.Should().Contain("WithNoAuth");
    }

    [Theory]
    [InlineData("ops:admin")]
    [InlineData(":ops")]
    [InlineData("ops:")]
    public void should_throw_when_basic_auth_username_contains_a_colon(string username)
    {
        var services = new ServiceCollection();

        var act = () => services.AddHeadlessDashboard(dashboard => dashboard.WithBasicAuth(username, "secret"));

        act.Should().Throw<ArgumentException>().WithParameterName(nameof(username));
    }

    [Theory]
    [InlineData("host", "no-auth", "WithHostAuthentication")]
    [InlineData("basic", "no-auth", "WithBasicAuth")]
    [InlineData("api-key", "host", "WithApiKey")]
    [InlineData("no-auth", "basic", "WithNoAuth")]
    [InlineData("no-auth", "no-auth", "WithNoAuth")]
    [InlineData("basic", "basic", "WithBasicAuth")]
    [InlineData("api-key", "api-key", "WithApiKey")]
    [InlineData("host", "host", "WithHostAuthentication")]
    public void should_throw_naming_the_existing_mode_when_a_second_auth_mode_is_configured(
        string firstMode,
        string secondMode,
        string expectedExisting
    )
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessDashboard(dashboard =>
            {
                _ApplyAuthMode(dashboard, firstMode);
                _ApplyAuthMode(dashboard, secondMode);
            });

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain(expectedExisting);
        message.Should().Contain("only one");
    }

    private static void _ApplyAuthMode(HeadlessDashboardSetupBuilder dashboard, string mode)
    {
        _ = mode switch
        {
            "host" => dashboard.WithHostAuthentication(),
            "basic" => dashboard.WithBasicAuth("ops", "secret"),
            "api-key" => dashboard.WithApiKey("a-secret-api-key"),
            "no-auth" => dashboard.WithNoAuth(),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };
    }

    [Fact]
    public void should_throw_naming_the_id_when_two_modules_share_an_id()
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessDashboard(dashboard =>
                dashboard
                    .WithNoAuth()
                    .AddModule<DiagModule, DiagModuleOptions>("diag")
                    .AddModule<AuditModule, AuditModuleOptions>("diag")
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*'diag'*");
    }

    [Theory]
    [InlineData("api")]
    [InlineData("needs-you")]
    [InlineData("trace")]
    public void should_throw_as_reserved_when_a_module_id_names_a_shell_path(string id)
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessDashboard(dashboard =>
                dashboard.WithNoAuth().AddModule<DiagModule, DiagModuleOptions>(id)
            );

        act.Should().Throw<ArgumentException>().WithMessage($"*'{id}' is reserved*");
    }

    [Fact]
    public void should_throw_when_a_module_id_ends_with_a_line_feed()
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessDashboard(dashboard =>
                dashboard.WithNoAuth().AddModule<DiagModule, DiagModuleOptions>("diag\n")
            );

        act.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public async Task should_fail_start_when_the_dashboard_is_registered_but_not_mapped()
    {
        await using var app = _Build(dashboard => dashboard.WithNoAuth());

        var act = () => app.StartAsync(AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*MapHeadlessDashboard()*");
    }

    [Fact]
    public async Task should_start_when_the_dashboard_is_registered_and_mapped()
    {
        await using var app = _Build(dashboard =>
            dashboard.WithNoAuth().AddModule<DiagModule, DiagModuleOptions>("diag")
        );
        app.MapHeadlessDashboard();

        await app.StartAsync(AbortToken);
        await app.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_throw_when_the_dashboard_is_mapped_twice()
    {
        await using var app = _Build(dashboard => dashboard.WithNoAuth());
        app.MapHeadlessDashboard();

        var act = () => app.MapHeadlessDashboard();

        act.Should().Throw<InvalidOperationException>().WithMessage("*already called*");
    }

    [Fact]
    public async Task should_throw_when_mapping_a_dashboard_that_is_not_registered()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();

        var act = () => app.MapHeadlessDashboard();

        act.Should().Throw<InvalidOperationException>().WithMessage("*AddHeadlessDashboard*");
    }

    [Fact]
    public async Task should_use_the_module_operate_policy_and_inherit_the_shell_policies_when_the_module_sets_none()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<DiagModuleOptions>(options => options.OperatePolicy = "diag.operate");
        services.AddHeadlessDashboard(dashboard =>
            dashboard
                .WithHostAuthentication(host =>
                {
                    host.ViewPolicy = "ops.view";
                    host.OperatePolicy = "ops.operate";
                })
                .AddModule<DiagModule, DiagModuleOptions>("diag")
                .AddModule<AuditModule, AuditModuleOptions>("audit")
        );

        await using var provider = services.BuildServiceProvider();
        var catalog = provider.GetRequiredService<DashboardModuleCatalog>();

        catalog
            .GetPolicy("diag")
            .Should()
            .Be(
                new DashboardModulePolicy
                {
                    ViewPolicy = "ops.view",
                    OperatePolicy = "diag.operate",
                    PayloadPolicy = "ops.view",
                }
            );
        catalog
            .GetPolicy("audit")
            .Should()
            .Be(
                new DashboardModulePolicy
                {
                    ViewPolicy = "ops.view",
                    OperatePolicy = "ops.operate",
                    PayloadPolicy = "ops.view",
                }
            );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("//")]
    public async Task should_refuse_the_options_when_the_base_path_is_the_root(string? basePath)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
        services.Configure<HeadlessDashboardOptions>(options => options.BasePath = basePath!);
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*root path*");
    }

    [Theory]
    [InlineData("///")]
    [InlineData("//ops")]
    [InlineData("ops//")]
    [InlineData("/ops//")]
    [InlineData("/ops//sub")]
    [InlineData("/ops/.")]
    [InlineData("/ops/..")]
    [InlineData("/ops/../admin")]
    [InlineData("/ops/{id}")]
    [InlineData("/ops/{unclosed")]
    [InlineData("/ops/a}")]
    [InlineData("/ops?a=1")]
    [InlineData("/ops#x")]
    [InlineData("/ops%20a")]
    [InlineData("/ops\\admin")]
    [InlineData(" ")]
    [InlineData("/ops ")]
    [InlineData("/ops\n")]
    [InlineData("/ops\u0001")]
    public async Task should_refuse_the_options_when_the_base_path_has_disallowed_segments_or_characters(
        string basePath
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
        services.Configure<HeadlessDashboardOptions>(options => options.BasePath = basePath);
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;

        var message = act.Should().Throw<OptionsValidationException>().Which.Message;
        message.Should().Contain("not a valid URL base path");
        message.Should().Contain("must start with '/'");
    }

    [Theory]
    [InlineData("ops")]
    [InlineData("/ops/")]
    public async Task should_refuse_an_unnormalized_base_path_set_by_a_later_post_configure(string basePath)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
        services.PostConfigure<HeadlessDashboardOptions>(options => options.BasePath = basePath);
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;

        var message = act.Should().Throw<OptionsValidationException>().Which.Message;
        message.Should().Contain($"'{basePath}'");
        message.Should().Contain("not a valid URL base path");
        message.Should().Contain("must start with '/'");
    }

    [Theory]
    [InlineData("ops", "/ops")]
    [InlineData("ops/", "/ops")]
    [InlineData("/ops/", "/ops")]
    [InlineData("/ops/v1.0", "/ops/v1.0")]
    [InlineData("/ops/café", "/ops/café")]
    [InlineData("/لوحة", "/لوحة")]
    public async Task should_normalize_valid_base_path_values_including_non_ascii_letters(
        string configured,
        string expected
    )
    {
        await using var provider = _BuildProvider(dashboard => dashboard.WithNoAuth().SetBasePath(configured));

        var options = provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;

        options.BasePath.Should().Be(expected);
    }

    [Fact]
    public async Task should_keep_options_configured_before_add_headless_dashboard_when_builder_does_not_set_them()
    {
        const string traceTemplate = "https://apm.example/trace/{traceId}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<HeadlessDashboardOptions>(options =>
        {
            options.BasePath = "ops/";
            options.TraceLinkTemplate = traceTemplate;
        });
        services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;

        options.BasePath.Should().Be("/ops");
        options.TraceLinkTemplate.Should().Be(traceTemplate);
    }

    [Fact]
    public async Task should_let_later_builder_or_configure_override_earlier_base_path_and_trace_link_template()
    {
        const string earlyTrace = "https://early.example/trace/{traceId}";
        const string builderTrace = "https://builder.example/trace/{traceId}";
        const string lateTrace = "https://late.example/trace/{traceId}";

        var builderWinsServices = new ServiceCollection();
        builderWinsServices.AddLogging();
        builderWinsServices.Configure<HeadlessDashboardOptions>(options =>
        {
            options.BasePath = "/early";
            options.TraceLinkTemplate = earlyTrace;
        });
        builderWinsServices.AddHeadlessDashboard(dashboard =>
            dashboard.WithNoAuth().SetBasePath("builder/").SetTraceLinkTemplate(builderTrace)
        );

        await using var builderWinsProvider = builderWinsServices.BuildServiceProvider();
        var builderWins = builderWinsProvider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;
        builderWins.BasePath.Should().Be("/builder");
        builderWins.TraceLinkTemplate.Should().Be(builderTrace);

        var lateConfigureServices = new ServiceCollection();
        lateConfigureServices.AddLogging();
        lateConfigureServices.AddHeadlessDashboard(dashboard =>
            dashboard.WithNoAuth().SetBasePath("/builder").SetTraceLinkTemplate(builderTrace)
        );
        lateConfigureServices.Configure<HeadlessDashboardOptions>(options =>
        {
            options.BasePath = "late/";
            options.TraceLinkTemplate = lateTrace;
        });

        await using var lateConfigureProvider = lateConfigureServices.BuildServiceProvider();
        var lateConfigure = lateConfigureProvider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;
        lateConfigure.BasePath.Should().Be("/late");
        lateConfigure.TraceLinkTemplate.Should().Be(lateTrace);
    }

    [Fact]
    public async Task should_refuse_the_options_when_the_trace_link_template_has_no_trace_id()
    {
        await using var provider = _BuildProvider(dashboard =>
            dashboard.WithNoAuth().SetTraceLinkTemplate("https://apm.example/trace/")
        );

        var act = () => provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*{traceId}*");
    }

    [Theory]
    [InlineData("javascript:alert('{traceId}')")]
    [InlineData("data:text/html,{traceId}")]
    [InlineData("ftp://apm.example/trace/{traceId}")]
    [InlineData("apm.example/trace/{traceId}")]
    [InlineData("/trace/{traceId}")]
    [InlineData("//apm.example/trace/{traceId}")]
    [InlineData("https://apm.example/trace/{traceId}\n")]
    public async Task should_refuse_the_options_when_the_trace_link_template_is_not_an_absolute_http_or_https_url(
        string template
    )
    {
        await using var provider = _BuildProvider(dashboard => dashboard.WithNoAuth().SetTraceLinkTemplate(template));

        var act = () => provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;

        var message = act.Should().Throw<OptionsValidationException>().Which.Message;
        message.Should().Contain(template);
        message.Should().Contain("https://apm.example/trace/{traceId}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://apm.example/trace/{traceId}")]
    [InlineData("https://apm.example/trace/{traceId}")]
    [InlineData("https://apm.example/trace/{traceId}?env=prod")]
    public async Task should_accept_empty_or_absolute_http_and_https_trace_link_templates(string? template)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
        services.Configure<HeadlessDashboardOptions>(options => options.TraceLinkTemplate = template);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;

        options.TraceLinkTemplate.Should().Be(template);
    }

    [Fact]
    public async Task should_refuse_aggregation_timeout_and_change_poll_interval_above_the_timer_limit()
    {
        var max = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        var tooLong = max + TimeSpan.FromMilliseconds(1);

        var maxServices = new ServiceCollection();
        maxServices.AddLogging();
        maxServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
        maxServices.Configure<HeadlessDashboardOptions>(options =>
        {
            options.AggregationTimeout = max;
            options.ChangePollInterval = max;
        });
        await using var maxProvider = maxServices.BuildServiceProvider();
        var maxOptions = maxProvider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;
        maxOptions.AggregationTimeout.Should().Be(max);
        maxOptions.ChangePollInterval.Should().Be(max);

        var badAggServices = new ServiceCollection();
        badAggServices.AddLogging();
        badAggServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
        badAggServices.Configure<HeadlessDashboardOptions>(options => options.AggregationTimeout = tooLong);
        await using var badAggProvider = badAggServices.BuildServiceProvider();
        var actAgg = () => badAggProvider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;
        actAgg.Should().Throw<OptionsValidationException>().WithMessage("*49.71 days*");

        var badPollServices = new ServiceCollection();
        badPollServices.AddLogging();
        badPollServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
        badPollServices.Configure<HeadlessDashboardOptions>(options => options.ChangePollInterval = tooLong);
        await using var badPollProvider = badPollServices.BuildServiceProvider();
        var actPoll = () => badPollProvider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;
        actPoll.Should().Throw<OptionsValidationException>().WithMessage("*49.71 days*");

        var infiniteAggServices = new ServiceCollection();
        infiniteAggServices.AddLogging();
        infiniteAggServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
        infiniteAggServices.Configure<HeadlessDashboardOptions>(options =>
            options.AggregationTimeout = Timeout.InfiniteTimeSpan
        );
        await using var infiniteAggProvider = infiniteAggServices.BuildServiceProvider();
        var actInfiniteAgg = () => infiniteAggProvider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;
        actInfiniteAgg.Should().Throw<OptionsValidationException>().WithMessage("*AggregationTimeout*positive*");

        var infinitePollServices = new ServiceCollection();
        infinitePollServices.AddLogging();
        infinitePollServices.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
        infinitePollServices.Configure<HeadlessDashboardOptions>(options =>
            options.ChangePollInterval = Timeout.InfiniteTimeSpan
        );
        await using var infinitePollProvider = infinitePollServices.BuildServiceProvider();
        var actInfinitePoll = () => infinitePollProvider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;
        actInfinitePoll.Should().Throw<OptionsValidationException>().WithMessage("*ChangePollInterval*positive*");
    }

    [Theory]
    [InlineData("/admin", """SetBasePath("/admin/headless")""", """UsePathBase("/admin")""")]
    [InlineData("admin", """SetBasePath("/admin/headless")""", """UsePathBase("/admin")""")]
    [InlineData("~/admin", """SetBasePath("/admin/headless")""", """UsePathBase("/admin")""")]
    [InlineData("/headless", """SetBasePath("/headless/headless")""", """UsePathBase("/headless")""")]
    [InlineData("/{tenant}", """SetBasePath("/admin/headless")""", """UsePathBase("/admin")""")]
    [InlineData("/a/..", """SetBasePath("/admin/headless")""", """UsePathBase("/admin")""")]
    [InlineData("/a b", """SetBasePath("/admin/headless")""", """UsePathBase("/admin")""")]
    [InlineData("/a}}", """SetBasePath("/admin/headless")""", """UsePathBase("/admin")""")]
    public async Task should_fail_start_when_mapped_on_a_prefixed_route_group(
        string groupPrefix,
        string expectedSetBasePath,
        string expectedUsePathBase
    )
    {
        await using var app = _Build(dashboard => dashboard.WithNoAuth());
        app.MapGroup(groupPrefix).MapHeadlessDashboard();

        var act = () => app.StartAsync(AbortToken);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain(expectedSetBasePath);
        message.Should().Contain(expectedUsePathBase);
    }

    [Fact]
    public async Task should_fail_start_when_mapped_on_a_prefixed_route_group_inside_startup_use_endpoints()
    {
        using var host = new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureLogging(logging => logging.ClearProviders());
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
                });
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapGroup("/admin").MapHeadlessDashboard());
                });
            })
            .Build();

        var act = () => host.StartAsync(AbortToken);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("SetBasePath");
        message.Should().Contain("UsePathBase");
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("~/")]
    public async Task should_start_when_mapped_on_empty_and_nested_empty_route_groups(string emptyPrefix)
    {
        await using var single = _Build(dashboard => dashboard.WithNoAuth());
        single.MapGroup(emptyPrefix).MapHeadlessDashboard();
        await single.StartAsync(AbortToken);
        await single.StopAsync(AbortToken);

        await using var nested = _Build(dashboard => dashboard.WithNoAuth());
        nested.MapGroup(emptyPrefix).MapGroup(emptyPrefix).MapHeadlessDashboard();
        await nested.StartAsync(AbortToken);
        await nested.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_start_when_mapped_inside_startup_use_endpoints_without_a_prefix()
    {
        using var host = new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureLogging(logging => logging.ClearProviders());
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());
                });
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapHeadlessDashboard());
                });
            })
            .Build();

        await host.StartAsync(AbortToken);
        using var client = host.GetTestClient();
        using var response = await client.GetAsync("/headless/api/auth/info", AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_start_when_mapped_inside_app_map_branch()
    {
        await using var app = _Build(dashboard => dashboard.WithNoAuth());
        app.Map("/admin", branch =>
        {
            branch.UseRouting();
            branch.UseAuthentication();
            branch.UseAuthorization();
            branch.UseEndpoints(endpoints => endpoints.MapHeadlessDashboard());
        });

        await app.StartAsync(AbortToken);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/admin/headless/api/auth/info", AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await app.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_fail_start_when_mapped_on_a_prefixed_route_group_inside_app_map_branch()
    {
        await using var app = _Build(dashboard => dashboard.WithNoAuth());
        app.Map("/admin", branch =>
        {
            branch.UseRouting();
            branch.UseAuthentication();
            branch.UseAuthorization();
            branch.UseEndpoints(endpoints => endpoints.MapGroup("/bad").MapHeadlessDashboard());
        });

        var act = () => app.StartAsync(AbortToken);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("""SetBasePath("/bad/headless")""");
        message.Should().Contain("""UsePathBase("/bad")""");
    }

    [Fact]
    public async Task should_not_freeze_other_endpoint_conventions_from_earlier_startup_filters_on_an_ordinary_mount()
    {
        var holder = new EndpointBuilderHolder();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IStartupFilter>(new PostNextConventionStartupFilter(holder));
        builder.Services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth());

        await using var app = builder.Build();
        holder.Builder = app.MapGet("/ping", (HttpContext context) =>
            context.GetEndpoint()?.Metadata.GetMetadata<PostNextMarker>() is not null ? "marked" : "plain"
        );
        app.MapHeadlessDashboard();

        await app.StartAsync(AbortToken);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/ping", AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("marked");
        await app.StopAsync(AbortToken);
    }

    private sealed class EndpointBuilderHolder
    {
        public IEndpointConventionBuilder? Builder { get; set; }
    }

    private sealed class PostNextMarker;

    private sealed class PostNextConventionStartupFilter(EndpointBuilderHolder holder) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                next(app);
                holder.Builder!.WithMetadata(new PostNextMarker());
            };
        }
    }

    private static ServiceProvider _BuildProvider(Action<HeadlessDashboardSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDashboard(configure);

        return services.BuildServiceProvider();
    }

    private static WebApplication _Build(Action<HeadlessDashboardSetupBuilder> configure)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddHeadlessDashboard(configure);

        return builder.Build();
    }
}
