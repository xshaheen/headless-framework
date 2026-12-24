// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.Cequens;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

/// <summary>Runs the <see cref="SmsBulkSenderConformanceTests"/> contract against the Cequens bulk sender.</summary>
public sealed class CequensBulkSmsConformanceTests : SmsBulkSenderConformanceTests, IClassFixture<SmsWireMockFixture>
{
    private readonly SmsWireMockFixture _fixture;

    public CequensBulkSmsConformanceTests(SmsWireMockFixture fixture)
    {
        _fixture = fixture;
        _fixture.Reset();
    }

    protected override IBulkSmsSender CreateSuccessfulSender()
    {
        _fixture
            .Server.Given(Request.Create().WithPath("/auth").UsingPost())
            .RespondWith(
                Response.Create().WithStatusCode(HttpStatusCode.OK).WithBody("{\"data\":{\"access_token\":\"tok\"}}")
            );
        _fixture
            .Server.Given(Request.Create().WithPath("/sms").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK).WithBody("{}"));

        return _CreateSender(_fixture.BaseUrl, staticToken: null);
    }

    protected override IBulkSmsSender CreateFaultingSender()
    {
        return _CreateSender("http://localhost:1", staticToken: "static-token");
    }

    private CequensSmsSender _CreateSender(string baseUrl, string? staticToken)
    {
        var options = new OptionsMonitorWrapper<CequensSmsOptions>(
            new CequensSmsOptions
            {
                SingleSmsEndpoint = $"{baseUrl}/sms",
                TokenEndpoint = $"{baseUrl}/auth",
                ApiKey = "api-key",
                UserName = "user",
                SenderName = "SENDER",
                Token = staticToken,
            }
        );

        return new CequensSmsSender(
            _fixture.HttpClientFactory,
            SetupCequens.HttpClientName,
            new FakeTimeProvider(),
            options,
            optionsName: null,
            NullLogger<CequensSmsSender>.Instance
        );
    }
}
