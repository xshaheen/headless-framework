// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.Vodafone;
using Microsoft.Extensions.Logging.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

/// <summary>
/// Runs the cross-provider <see cref="SmsSenderConformanceTests"/> contract against the Vodafone sender.
/// Vodafone-specific behavior (XML body, HMAC signature, body-based success detection, surfaced failure
/// body) lives in <see cref="VodafoneSmsSenderTests"/>.
/// </summary>
public sealed class VodafoneSmsConformanceTests : SmsSenderConformanceTests, IClassFixture<SmsWireMockFixture>
{
    private readonly SmsWireMockFixture _fixture;

    public VodafoneSmsConformanceTests(SmsWireMockFixture fixture)
    {
        _fixture = fixture;
        _fixture.Reset();
    }

    protected override ISmsSender CreateSuccessfulSender()
    {
        _fixture
            .Server.Given(Request.Create().WithPath("/submit").UsingPost())
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(HttpStatusCode.OK)
                    .WithBody("<Response><Success>true</Success></Response>")
            );

        return _CreateSender($"{_fixture.BaseUrl}/submit");
    }

    protected override ISmsSender CreateFaultingSender()
    {
        return _CreateSender("http://localhost:1/submit");
    }

    private VodafoneSmsSender _CreateSender(string endpoint)
    {
        var options = new OptionsMonitorWrapper<VodafoneSmsOptions>(
            new VodafoneSmsOptions
            {
                SendSmsEndpoint = endpoint,
                Sender = "SENDER",
                AccountId = "acc",
                Password = "pass",
                SecureHash = "0123456789ABCDEF",
            }
        );

        return new VodafoneSmsSender(
            _fixture.HttpClientFactory,
            SetupVodafone.HttpClientName,
            options,
            optionsName: null,
            NullLogger<VodafoneSmsSender>.Instance
        );
    }
}
