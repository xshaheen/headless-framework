// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Notifications;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class NotificationCallbackProcessorTokenTests : TestBase
{
    [Fact]
    public async Task should_prefer_the_exact_parameter_name_over_one_that_differs_in_case()
    {
        var token = await _GetTokenSeenByVerifierAsync(null, _Query(("REF", "tok-other"), ("ref", "tok-exact")));

        token.Should().Be("tok-exact");
    }

    [Fact]
    public async Task should_fall_back_to_a_parameter_name_that_differs_in_case()
    {
        var token = await _GetTokenSeenByVerifierAsync(null, _Query(("REF", "tok-other")));

        token.Should().Be("tok-other");
    }

    [Fact]
    public async Task should_treat_a_blank_value_as_no_token()
    {
        var token = await _GetTokenSeenByVerifierAsync(null, _Query(("ref", " ")));

        token.Should().BeNull();
    }

    [Fact]
    public async Task should_leave_the_token_unset_when_the_query_does_not_carry_it()
    {
        (await _GetTokenSeenByVerifierAsync(null, queryParameters: null)).Should().BeNull();
        (await _GetTokenSeenByVerifierAsync(null, _Query(("token", "tok-1")))).Should().BeNull();
    }

    [Fact]
    public async Task should_clear_a_blank_token_when_the_query_does_not_carry_one()
    {
        (await _GetTokenSeenByVerifierAsync(" ", queryParameters: null)).Should().BeNull();
    }

    [Theory]
    [InlineData("tok-request", "tok-request")]
    [InlineData(" ", "tok-query")]
    public async Task should_keep_the_token_the_request_already_carries_unless_it_is_blank(
        string requestToken,
        string expected
    )
    {
        var token = await _GetTokenSeenByVerifierAsync(requestToken, _Query(("ref", "tok-query")));

        token.Should().Be(expected);
    }

    private static Dictionary<string, string> _Query(params (string Name, string Value)[] parameters)
    {
        return parameters.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);
    }

    private async Task<string?> _GetTokenSeenByVerifierAsync(
        string? requestToken,
        IReadOnlyDictionary<string, string>? queryParameters
    )
    {
        var verifier = new CapturingVerifier();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<INotificationWebhookVerifier>(verifier);
        services.AddHeadlessNotifications(setup =>
        {
            setup.UseInMemory().UseMessagingDelivery();
            setup.ConfigureOptions(options => options.CallbackTokenQueryParameter = "ref");
        });

        await using var provider = services.BuildServiceProvider();
        await provider
            .GetRequiredService<INotificationCallbackProcessor>()
            .ProcessAsync(
                new NotificationCallbackRequest
                {
                    Provider = verifier.Provider,
                    Channel = verifier.Channel,
                    CallbackToken = requestToken,
                    QueryParameters = queryParameters,
                },
                AbortToken
            );

        return verifier.Request!.CallbackToken;
    }

    private sealed class CapturingVerifier : INotificationWebhookVerifier
    {
        public string Provider => "twilio";

        public string Channel => NotificationChannels.Sms;

        public NotificationCallbackRequest? Request { get; private set; }

        public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
            NotificationCallbackRequest request,
            CancellationToken cancellationToken
        )
        {
            Request = request;

            return ValueTask.FromResult(NotificationWebhookVerificationResult.Verified([]));
        }
    }
}
