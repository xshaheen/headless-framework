// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Headless;
using Headless.Api;
using Headless.Api.Identity.Resources;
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
/// carries each code is a 429, and that is the one status the code's <see cref="ErrorCodeStatusAttribute"/> declares.
/// </summary>
public sealed class IdentityRequestLimitStatusTests : TestBase
{
    public static TheoryData<string, string> Descriptors =>
        new()
        {
            { "forget_attempts", nameof(IdentityErrorCodes.Passwords.RequestForgetPasswordAttemptsExceeded) },
            { "forget_cooldown", nameof(IdentityErrorCodes.Passwords.RequestForgetPasswordCooldown) },
            { "verify_attempts", nameof(IdentityErrorCodes.Emails.RequestVerifyEmailAttemptsExceeded) },
            { "verify_cooldown", nameof(IdentityErrorCodes.Emails.RequestVerifyEmailCooldown) },
        };

    [Theory]
    [MemberData(nameof(Descriptors))]
    public async Task should_answer_the_status_the_code_declares(string kind, string constant)
    {
        // given
        var error = kind switch
        {
            "forget_attempts" => IdentityMessageDescriber.Passwords.RequestForgetAttemptsExceeded(
                TimeSpan.FromHours(1),
                5
            ),
            "forget_cooldown" => IdentityMessageDescriber.Passwords.RequestForgetCooldown(
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMinutes(1)
            ),
            "verify_attempts" => IdentityMessageDescriber.Emails.RequestVerifyAttemptsExceeded(
                TimeSpan.FromHours(1),
                5
            ),
            "verify_cooldown" => IdentityMessageDescriber.Emails.RequestVerifyCooldown(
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
        // The factory must build its descriptor from this constant, so the status the response has is the one it declares.
        ((string?)body["error"]!["code"])
            .Should()
            .Be((string)field.GetRawConstantValue()!);
        field.GetCustomAttribute<ErrorCodeStatusAttribute>()!.Statuses.Should().Equal((int)response.StatusCode);
    }

    private static FieldInfo _ErrorCodeField(string constant)
    {
        return typeof(IdentityErrorCodes)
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
