// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Api;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Tests.Helpers;

namespace Tests;

public sealed class AuthorizationDenialMetricsTests : TestBase
{
    private const string _Instrument = "headless.api.requests.denied";
    private const string _PolicyTag = "headless.api.authorization.policy";

    [Fact]
    public async Task should_count_denials_through_the_authorization_middleware_without_denial_audit()
    {
        // given: the recorder hears every host in the process, so this test's policy name is unique to it.
        var policy = "Orders.Edit." + Guid.NewGuid().ToString("N");
        using var recorder = new TelemetryRecorder(ApiDiagnostics.MeterName, spans: false);
        await using var app = await _CreateAppAsync(policy);
        using var client = HttpTenancyTestHarness.CreateClient(app);

        // when
        using var anonymous = await _SendAsync(client, user: null);
        using var forbidden = await _SendAsync(client, user: "alice");

        // then
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var reasons = recorder
            .Of(_Instrument)
            .Where(measurement => Equals(measurement.Tags.GetValueOrDefault(_PolicyTag), policy))
            .Select(measurement => (measurement.Value, measurement.Tags["headless.api.authorization.reason"]))
            .ToList();
        reasons.Should().Equal((1d, "unauthenticated"), (1d, "forbidden"));
    }

    private static async Task<WebApplication> _CreateAppAsync(string policy)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddTestAuthentication(registerForbidScheme: true);
        builder
            .Services.AddAuthorizationBuilder()
            .AddPolicy(policy, p => p.RequireAuthenticatedUser().RequireClaim("never-issued"));
        builder.Services.AddHeadlessAuthorizationDenialMetrics();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/orders", () => Results.Ok()).RequireAuthorization(policy);

        await app.StartAsync(AbortToken);

        return app;
    }

    private static async Task<HttpResponseMessage> _SendAsync(HttpClient client, string? user)
    {
        using var request = HttpTenancyTestHarness.CreateRequest(HttpMethod.Get, "/orders", user);

        return await client.SendAsync(request, AbortToken);
    }
}
