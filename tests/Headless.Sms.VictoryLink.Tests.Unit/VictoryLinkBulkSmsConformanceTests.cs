// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.VictoryLink;
using Microsoft.Extensions.Logging.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

/// <summary>Runs the <see cref="SmsBulkSenderConformanceTests"/> contract against the VictoryLink bulk sender.</summary>
public sealed class VictoryLinkBulkSmsConformanceTests
    : SmsBulkSenderConformanceTests,
        IClassFixture<SmsWireMockFixture>
{
    private readonly SmsWireMockFixture _fixture;

    public VictoryLinkBulkSmsConformanceTests(SmsWireMockFixture fixture)
    {
        _fixture = fixture;
        _fixture.Reset();
    }

    protected override IBulkSmsSender CreateSuccessfulSender()
    {
        _fixture
            .Server.Given(Request.Create().WithPath("/send").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK).WithBody("0"));

        return _CreateSender($"{_fixture.BaseUrl}/send");
    }

    protected override IBulkSmsSender CreateFaultingSender()
    {
        return _CreateSender("http://localhost:1/send");
    }

    private VictoryLinkSmsSender _CreateSender(string endpoint)
    {
        var options = new OptionsMonitorWrapper<VictoryLinkSmsOptions>(
            new VictoryLinkSmsOptions
            {
                Endpoint = endpoint,
                Sender = "SENDER",
                UserName = "user",
                Password = "pass",
            }
        );

        return new VictoryLinkSmsSender(
            _fixture.HttpClientFactory,
            SetupVictoryLink.HttpClientName,
            options,
            optionsName: null,
            NullLogger<VictoryLinkSmsSender>.Instance
        );
    }
}
