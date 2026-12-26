// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Dashboard;
using Headless.Jobs;
using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class NotificationsSetupTests : TestBase
{
    public static TheoryData<string> Overloads => ["none", "action", "action-with-provider", "configuration"];

    [Theory]
    [MemberData(nameof(Overloads))]
    public async Task should_serve_the_module_under_its_id_from_every_registration_overload(string overload)
    {
        // given
        Action<HeadlessDashboardSetupBuilder> addModule = overload switch
        {
            "none" => static dashboard => dashboard.AddNotifications(),
            "action" => static dashboard =>
                dashboard.AddNotifications(options => options.ViewPolicy = NotificationsHost.OperatorsPolicy),
            "action-with-provider" => static dashboard =>
                dashboard.AddNotifications((options, _) => options.ViewPolicy = NotificationsHost.OperatorsPolicy),
            _ => static dashboard =>
                dashboard.AddNotifications(
                    new ConfigurationBuilder()
                        .AddInMemoryCollection(
                            new Dictionary<string, string?>(StringComparer.Ordinal)
                            {
                                ["ViewPolicy"] = NotificationsHost.OperatorsPolicy,
                            }
                        )
                        .Build()
                ),
        };

        // when
        await using var host = await NotificationsHost.StartAsync(
            AbortToken,
            useRealInMemory: true,
            addModule: addModule
        );

        // then
        var module = host.App.Services.GetRequiredService<NotificationsModule>();
        module.Id.Should().Be("notifications");
        module.DisplayName.Should().Be("Notifications");

        var (viewerStatus, _) = await host.GetAsync("/counts", AbortToken);

        if (string.Equals(overload, "none", StringComparison.Ordinal))
        {
            viewerStatus.Should().Be(HttpStatusCode.OK);
        }
        else
        {
            viewerStatus.Should().Be(HttpStatusCode.Forbidden);

            var opsCookie = await host.SignInAsync("ops", AbortToken);
            using var opsResponse = await host.SendAsync(
                HttpMethod.Get,
                NotificationsHost.Api + "/counts",
                opsCookie,
                AbortToken
            );
            opsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task should_fail_at_startup_naming_add_headless_notifications_when_no_inspector_is_registered()
    {
        // when
        var start = () => NotificationsHost.StartAsync(AbortToken, addNotifications: false);

        // then
        (await start.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("AddHeadlessNotifications");
    }

    [Theory]
    [InlineData("view")]
    [InlineData("operate")]
    public async Task should_refuse_a_white_space_policy_name(string policy)
    {
        // given
        var start = () =>
            NotificationsHost.StartAsync(AbortToken, addModule: dashboard =>
                dashboard.AddNotifications(options =>
                {
                    if (string.Equals(policy, "view", StringComparison.Ordinal))
                    {
                        options.ViewPolicy = "  ";
                    }
                    else
                    {
                        options.OperatePolicy = "  ";
                    }
                })
            );

        // then
        await start.Should().ThrowAsync<OptionsValidationException>();
    }

    [Fact]
    public async Task should_work_when_dashboard_is_registered_before_notifications()
    {
        // when: AddHeadlessDashboard(... AddNotifications()) runs ahead of AddHeadlessNotifications(...)
        await using var host = await NotificationsHost.StartAsync(
            AbortToken,
            addNotifications: false,
            addModule: static dashboard =>
            {
                dashboard.AddNotifications();
                dashboard.Services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
                dashboard.Services.AddHeadlessNotifications(static setup => setup.UseInMemory().UseMessagingDelivery());
            }
        );

        // then
        var (status, body) = await host.GetAsync("/counts", AbortToken);
        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("total").GetProperty("count").GetInt32().Should().Be(0);
    }
}
