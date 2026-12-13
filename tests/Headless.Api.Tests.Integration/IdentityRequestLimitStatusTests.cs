// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Headless;
using Headless.Api;
using Headless.Api.Identity;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

/// <summary>
/// The identity request-limit descriptors travel in a <see cref="TooManyRequestsException"/>, so the response that
/// carries each code is a 429 with a <c>Retry-After</c> header.
/// </summary>
public sealed class IdentityRequestLimitStatusTests : TestBase
{
    public static TheoryData<string, string> Descriptors =>
        new()
        {
            { "forget_attempts", nameof(IdentityErrors.Codes.Auth.RequestForgetPasswordAttemptsExceeded) },
            { "forget_cooldown", nameof(IdentityErrors.Codes.Auth.RequestForgetPasswordCooldown) },
            { "verify_attempts", nameof(IdentityErrors.Codes.Auth.RequestVerifyEmailAttemptsExceeded) },
            { "verify_cooldown", nameof(IdentityErrors.Codes.Auth.RequestVerifyEmailCooldown) },
        };

    [Theory]
    [MemberData(nameof(Descriptors))]
    public async Task should_answer_the_status_the_code_declares(string kind, string constant)
    {
        // given
        var error = kind switch
        {
            "forget_attempts" => IdentityErrors.Auth.RequestForgetPasswordAttemptsExceeded(TimeSpan.FromHours(1), 5),
            "forget_cooldown" => IdentityErrors.Auth.RequestForgetPasswordCooldown(
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMinutes(1)
            ),
            "verify_attempts" => IdentityErrors.Auth.RequestVerifyEmailAttemptsExceeded(TimeSpan.FromHours(1), 5),
            "verify_cooldown" => IdentityErrors.Auth.RequestVerifyEmailCooldown(
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMinutes(1)
            ),
            _ => throw new InvalidOperationException($"unknown kind {kind}"),
        };
        var field = _ErrorCodeField(constant);

        // when
        await using var app = await _CreateAppAsync(() =>
            throw new TooManyRequestsException(TimeSpan.FromSeconds(30), error)
        );
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.GetAsync("/throw", AbortToken);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(AbortToken))!;

        // then
        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(30));
        ((string?)body["error"]!["code"]).Should().Be((string)field.GetRawConstantValue()!);
    }

    private static FieldInfo _ErrorCodeField(string constant)
    {
        return typeof(IdentityErrors.Codes)
            .GetNestedTypes()
            .Select(type => type.GetField(constant, BindingFlags.Public | BindingFlags.Static))
            .Single(field => field is not null)!;
    }

    private static async Task<WebApplication> _CreateAppAsync(Action endpoint)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddRouting();
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();

        var app = builder.Build();

        app.UseExceptionHandler();
        app.MapGet(
            "/throw",
            () =>
            {
                endpoint();
                return Results.Ok();
            }
        );

        await app.StartAsync(AbortToken);
        return app;
    }
}
