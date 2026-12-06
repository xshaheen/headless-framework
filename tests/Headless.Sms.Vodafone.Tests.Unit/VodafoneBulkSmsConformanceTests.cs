// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.Vodafone;
using Microsoft.Extensions.Logging.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

/// <summary>Runs the <see cref="SmsBulkSenderConformanceTests"/> contract against the Vodafone bulk sender.</summary>
public sealed class VodafoneBulkSmsConformanceTests : SmsBulkSenderConformanceTests, IClassFixture<SmsWireMockFixture>
{
    private readonly SmsWireMockFixture _fixture;

    public VodafoneBulkSmsConformanceTests(SmsWireMockFixture fixture)
    {
        _fixture = fixture;
        _fixture.Reset();
    }

    protected override IBulkSmsSender CreateSuccessfulSender()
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

    protected override IBulkSmsSender CreateFaultingSender()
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
