// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Payments.Paymob.CashIn;
using Microsoft.Extensions.Options;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Tests;

public sealed partial class PaymobCashInBrokerTests
{
    public static readonly TheoryData<TimeSpan, TimeSpan?, int> RequestPaymentKeyData = new()
    {
        {
            new PaymobCashInOptions
            {
                ApiKey = "",
                Hmac = "",
                SecretKey = "",
            }.PaymentKeyLifetime,
            null,
            3_600
        },
        { TimeSpan.FromMinutes(45), null, 2_700 },
        { TimeSpan.FromMinutes(45), TimeSpan.FromMinutes(30), 1_800 },
    };

    [Theory]
    [MemberData(nameof(RequestPaymentKeyData))]
    public async Task should_make_call_and_return_response_when_request_payment_key(
        TimeSpan lifetime,
        TimeSpan? requestExpiration,
        int expectedSeconds
    )
    {
        // given
        var request = _GetPaymentKeyRequest(requestExpiration);
        var (authenticator, token) = _SetupGentAuthenticationToken();
        var optionsAccessor = Substitute.For<IOptionsMonitor<PaymobCashInOptions>>();
        optionsAccessor.CurrentValue.Returns(fixture.CashInOptions with { PaymentKeyLifetime = lifetime });
        var internalRequest = new CashInPaymentKeyInternalRequest(request, token, lifetime);
        var internalRequestJson = JsonSerializer.Serialize(internalRequest);
        var response = CashInTestData.PaymentKeyResponse(Faker);
        var responseJson = JsonSerializer.Serialize(response);

        fixture
            .Server.Given(
                Request
                    .Create()
                    .WithPath("/acceptance/payment_keys")
                    .UsingPost()
                    .WithBody(new JsonMatcher(internalRequestJson))
            )
            .RespondWith(Response.Create().WithBody(responseJson));

        // when
        var broker = new PaymobCashInBroker(fixture.HttpClient, authenticator, optionsAccessor);
        var result = await broker.RequestPaymentKeyAsync(request, AbortToken);

        // then
        JsonSerializer.Serialize(result.Value).Should().Be(responseJson);
        internalRequestJson.Should().Contain($"\"expiration\":{expectedSeconds}");
        _ = await authenticator.Received(1).GetAuthenticationTokenAsync(AbortToken);
    }

    public static readonly TheoryData<TimeSpan> InvalidExpirations =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(-1),
        TimeSpan.FromMilliseconds(90_500),
        TimeSpan.FromSeconds(int.MaxValue + 1L),
    ];

    [Theory]
    [MemberData(nameof(InvalidExpirations))]
    public void should_reject_payment_key_expiration_when_paymob_cannot_take_it(TimeSpan expiration)
    {
        var act = () => _GetPaymentKeyRequest(expiration);

        act.Should().Throw<ArgumentException>().WithParameterName(nameof(expiration));
    }

    [Fact]
    public async Task should_return_unknown_when_request_payment_key_answers_5xx()
    {
        // given
        var request = _GetPaymentKeyRequest(TimeSpan.FromSeconds(Faker.Random.Int(1, 100_000)));
        var (authenticator, _) = _SetupGentAuthenticationToken();
        var body = CashInTestData.Text(Faker);

        fixture
            .Server.Given(Request.Create().WithPath("/acceptance/payment_keys").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.InternalServerError).WithBody(body));

        // when
        var broker = new PaymobCashInBroker(fixture.HttpClient, authenticator, fixture.OptionsAccessor);
        var invocation = FluentActions.Awaiting(() => broker.RequestPaymentKeyAsync(request, AbortToken));

        // then
        await _ShouldBeUnknownAsync(invocation, HttpStatusCode.InternalServerError, body);
        _ = await authenticator.Received(1).GetAuthenticationTokenAsync(AbortToken);
    }

    private CashInPaymentKeyRequest _GetPaymentKeyRequest(TimeSpan? expiration)
    {
        return CashInTestData.PaymentKeyRequest(Faker, expiration);
    }
}
