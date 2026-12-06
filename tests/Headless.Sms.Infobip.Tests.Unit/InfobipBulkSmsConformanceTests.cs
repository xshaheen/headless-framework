// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.Infobip;
using Microsoft.Extensions.Logging.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

/// <summary>Runs the <see cref="SmsBulkSenderConformanceTests"/> contract against the Infobip bulk sender.</summary>
public sealed class InfobipBulkSmsConformanceTests : SmsBulkSenderConformanceTests, IClassFixture<SmsWireMockFixture>
{
    // Two messages so the per-recipient mapping matches the two-recipient conformance request.
    private const string _SuccessBody = """
        {
          "bulkId": "bulk-1",
          "messages": [
            { "to": "201001234567", "status": { "groupId": 1, "groupName": "PENDING", "id": 7, "name": "PENDING_ENROUTE", "description": "queued" }, "messageId": "m1" },
            { "to": "201009876543", "status": { "groupId": 1, "groupName": "PENDING", "id": 7, "name": "PENDING_ENROUTE", "description": "queued" }, "messageId": "m2" }
          ]
        }
        """;

    private readonly SmsWireMockFixture _fixture;

    public InfobipBulkSmsConformanceTests(SmsWireMockFixture fixture)
    {
        _fixture = fixture;
        _fixture.Reset();
    }

    protected override IBulkSmsSender CreateSuccessfulSender()
    {
        _fixture
            .Server.Given(Request.Create().UsingPost())
            .RespondWith(
                Response
                    .Create()
                    .WithStatusCode(HttpStatusCode.OK)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody(_SuccessBody)
            );

        return _CreateSender(_fixture.BaseUrl);
    }

    protected override IBulkSmsSender CreateFaultingSender()
    {
        return _CreateSender("http://localhost:1");
    }

    private InfobipSmsSender _CreateSender(string basePath)
    {
        var options = new OptionsMonitorWrapper<InfobipSmsOptions>(
            new InfobipSmsOptions
            {
                Sender = "SENDER",
                ApiKey = "api-key",
                BasePath = basePath,
            }
        );

        return new InfobipSmsSender(
            _fixture.HttpClientFactory,
            SetupInfobip.HttpClientName,
            options,
            optionsName: null,
            NullLogger<InfobipSmsSender>.Instance
        );
    }
}
