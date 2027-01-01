// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.VictoryLink;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

public sealed class VictoryLinkSmsSenderTests : TestBase, IClassFixture<SmsWireMockFixture>
{
    private readonly SmsWireMockFixture _fixture;

    public VictoryLinkSmsSenderTests(SmsWireMockFixture fixture)
    {
        _fixture = fixture;
        _fixture.Reset();
    }

    private VictoryLinkSmsSender _CreateSender(
        IHttpClientFactory? httpClientFactory = null,
        ILogger<VictoryLinkSmsSender>? logger = null
    )
    {
        var options = new OptionsMonitorWrapper<VictoryLinkSmsOptions>(
            new VictoryLinkSmsOptions
            {
                Endpoint = $"{_fixture.BaseUrl}/send",
                Sender = "SENDER",
                UserName = "user",
                Password = "pass",
            }
        );

        return new VictoryLinkSmsSender(
            httpClientFactory ?? _fixture.HttpClientFactory,
            SetupVictoryLink.HttpClientName,
            options,
            optionsName: null,
            logger ?? NullLogger<VictoryLinkSmsSender>.Instance
        );
    }

    private void _StubSend(HttpStatusCode statusCode, string body)
    {
        _fixture
            .Server.Given(Request.Create().WithPath("/send").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(statusCode).WithBody(body));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-10")]
    [InlineData("0\r\n")] // trailing whitespace from the transport
    [InlineData("\"0\"")] // JSON-quoted body
    public async Task should_succeed_for_success_codes_with_noisy_bodies(string body)
    {
        _StubSend(HttpStatusCode.OK, body);

        var result = await _CreateSender().SendAsync(SmsRequests.Single(), AbortToken);
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task should_fail_and_map_out_of_credit()
    {
        _StubSend(HttpStatusCode.OK, "-5");

        var result = await _CreateSender().SendAsync(SmsRequests.Single(), AbortToken);
        result.Success.Should().BeFalse();
        result.FailureKind.Should().Be(SmsFailureKind.OutOfCredit);
        result.FailureCode.Should().Be("-5");
    }

    [Fact]
    public async Task should_fail_on_empty_body()
    {
        _StubSend(HttpStatusCode.OK, string.Empty);

        var result = await _CreateSender().SendAsync(SmsRequests.Single(), AbortToken);
        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task should_include_the_country_code_in_the_recipient()
    {
        _StubSend(HttpStatusCode.OK, "0");

        _ = await _CreateSender().SendAsync(SmsRequests.Single(code: 20, number: "1001234567"), AbortToken);
        var body = _fixture.Server.LogEntries.Single().RequestMessage?.Body;
        body.Should().Contain("201001234567");
    }

    [Fact]
    public async Task should_fail_and_map_sender_configuration_error()
    {
        _StubSend(HttpStatusCode.OK, "-13");

        var result = await _CreateSender().SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureKind.Should().Be(SmsFailureKind.Configuration);
    }

    [Fact]
    public async Task should_not_log_raw_unknown_response_body()
    {
        const string phoneNumber = "1001234567";
        _StubSend(HttpStatusCode.BadGateway, $"<html>WAF rejected recipient 20{phoneNumber}</html>");
        using var loggerProvider = new RecordingLoggerProvider();

        var result = await _CreateSender(logger: loggerProvider.CreateLogger<VictoryLinkSmsSender>())
            .SendAsync(SmsRequests.Single(code: 20, number: phoneNumber), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureCode.Should().BeNull("the body is a gateway page that repeats the number");
        var entry = loggerProvider.Entries.Should().ContainSingle().Subject;
        entry.Exception.Should().BeNull();
        entry.Message.Should().Contain("Unknown response code").And.NotContain(phoneNumber);
    }

    [Fact]
    public async Task should_return_unknown_failure_on_http_timeout_when_caller_did_not_cancel()
    {
        var sender = _CreateSender(
            httpClientFactory: new ThrowingHttpClientFactory(
                new TaskCanceledException("Timed out.", new TimeoutException())
            )
        );

        var result = await sender.SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureKind.Should().Be(SmsFailureKind.Unknown);
    }
}
