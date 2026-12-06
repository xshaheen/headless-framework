// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.Twilio;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;
using Twilio.Clients;
using Twilio.Http;

namespace Tests;

/// <summary>
/// Runs the cross-provider <see cref="SmsSenderConformanceTests"/> contract against the Twilio sender.
/// Twilio-specific behavior (message SID, multi-destination rejection) lives in
/// <see cref="TwilioSmsSenderTests"/>.
/// </summary>
public sealed class TwilioSmsConformanceTests : SmsSenderConformanceTests
{
    protected override ISmsSender CreateSuccessfulSender()
    {
        var client = Substitute.For<ITwilioRestClient>();
        client
            .RequestAsync(Arg.Any<Request>())
            .Returns(new Response(HttpStatusCode.Created, """{"sid":"SM123","status":"queued"}"""));

        return _CreateSender(client);
    }

    protected override ISmsSender CreateFaultingSender()
    {
        var client = Substitute.For<ITwilioRestClient>();
        client
            .RequestAsync(Arg.Any<Request>())
            .ThrowsAsync(new HttpRequestException(HttpRequestError.ConnectionError, "network down"));

        return _CreateSender(client);
    }

    private static TwilioSmsSender _CreateSender(ITwilioRestClient client)
    {
        var options = new OptionsMonitorWrapper<TwilioSmsOptions>(
            new TwilioSmsOptions
            {
                Sid = "AC0000000000000000000000000000000",
                AuthToken = "token",
                From = "+15551234567",
            }
        );

        return new TwilioSmsSender(
            client,
            new TwilioResponseStatusCapture(),
            options,
            optionsName: null,
            NullLogger<TwilioSmsSender>.Instance
        );
    }
}
