// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Headless.Payments.Paymob.CashIn;
using Headless.Payments.Paymob.CashIn.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class CashInCallbackNewApiTests : TestBase
{
    [Fact]
    public void should_unwrap_transaction_and_token_envelopes_via_callback_helpers()
    {
        // given - Paymob webhook envelopes with string-encoded numbers
        const string transactionEnvelopeJson = """
            {
              "type": "TRANSACTION",
              "obj": {
                "id": "192",
                "amount_cents": "50000",
                "pending": false,
                "success": true,
                "created_at": "2021-08-02T15:45:26.988117",
                "currency": "EGP",
                "order": { "id": "11112345" }
              }
            }
            """;
        const string tokenEnvelopeJson = """
            {
              "type": "TOKEN",
              "obj": {
                "id": "111999",
                "token": "tok-1",
                "masked_pan": "xxxx-1234",
                "merchant_id": "55",
                "card_subtype": "Visa",
                "created_at": "2021-08-04T22:57:48.155912",
                "email": "user@example.com",
                "order_id": "11111231"
              }
            }
            """;

        var txEnvelope = JsonSerializer.Deserialize<CashInCallback>(
            transactionEnvelopeJson,
            CashInJsonOptions.JsonOptions
        )!;
        var tokEnvelope = JsonSerializer.Deserialize<CashInCallback>(tokenEnvelopeJson, CashInJsonOptions.JsonOptions)!;

        // when
        var gotTx = txEnvelope.TryGetTransaction(out var transaction);
        var gotWrongTok = txEnvelope.TryGetToken(out _);
        var gotTok = tokEnvelope.TryGetToken(out var token);
        var gotWrongTx = tokEnvelope.TryGetTransaction(out _);

        // then
        gotTx.Should().BeTrue();
        transaction!.Id.Should().Be(192);
        transaction.AmountCents.Should().Be(50_000);
        transaction.Order.Id.Should().Be(11112345);
        gotWrongTok.Should().BeFalse();

        gotTok.Should().BeTrue();
        token!.Id.Should().Be(111999);
        token.Token.Should().Be("tok-1");
        gotWrongTx.Should().BeFalse();
    }

    [Fact]
    public void should_parse_paymob_get_callback_query_string_with_snake_case_and_dotted_keys()
    {
        // given
        const string query =
            "?hmac=abc123&id=11113222&pending=false&amount_cents=50000&success=true&is_auth=false&is_capture=false"
            + "&is_standalone_payment=true&is_voided=false&is_refunded=false&is_3d_secure=true&integration_id=1111"
            + "&has_parent_transaction=false&order=11112345&created_at=2021-08-02T15%3A45%3A26.988117&currency=EGP"
            + "&error_occured=false&owner=1188&source_data.type=card&source_data.pan=1234&source_data.sub_type=MasterCard"
            + "&updated_at=2021-08-02T15%3A45%3A26&data.message=Approved&discount_details=%5B%5D";

        // when
        var parsed = CashInCallbackQueryParameters.TryParseQuery(query, out var parameters);

        // then
        parsed.Should().BeTrue();
        parameters!.Hmac.Should().Be("abc123");
        parameters.Id.Should().Be(11113222);
        parameters.AmountCents.Should().Be(50_000);
        parameters.OrderId.Should().Be(11112345);
        parameters.ErrorOccurred.Should().BeFalse();
        parameters.Is3DSecure.Should().BeTrue();
        parameters.SourceDataType.Should().Be("card");
        parameters.SourceDataPan.Should().Be("1234");
        parameters.SourceDataSubType.Should().Be("MasterCard");
        parameters.DataMessage.Should().Be("Approved");
        parameters.DiscountDetails.Should().NotBeNull().And.BeEmpty();
        parameters.UpdatedAt.Offset.Should().Be(TimeSpan.FromHours(2));
    }

    [Fact]
    public void should_apply_egypt_timezone_offset_to_intention_created_and_query_updated_at()
    {
        // given - June is Egypt DST (UTC+3), January is Egypt standard time (UTC+2)
        const string intentionJson = """
            {
              "id": "pi_1",
              "client_secret": "sec",
              "special_reference": "ref",
              "confirmed": true,
              "status": "intended",
              "created": "2026-06-01T15:00:00",
              "card_tokens": [],
              "object": "intention",
              "intention_detail": {
                "amount": 100,
                "currency": "EGP",
                "items": [],
                "billing_data": {
                  "first_name": "A",
                  "last_name": "B",
                  "phone_number": "010",
                  "email": "a@b.com",
                  "country": "EG"
                }
              },
              "payment_methods": [],
              "extras": { "creation_extras": { "merchant_order_id": "m1" }, "confirmation_extras": null }
            }
            """;

        const string queryJson = """
            {
              "hmac": "abc",
              "id": 1,
              "pending": false,
              "amount_cents": 50000,
              "success": true,
              "is_auth": false,
              "is_capture": false,
              "is_standalone_payment": true,
              "is_voided": false,
              "is_refunded": false,
              "is_3d_secure": true,
              "integration_id": 1111,
              "has_parent_transaction": false,
              "order": 11112345,
              "created_at": "2026-01-01T15:00:00",
              "updated_at": "2026-01-01T15:00:00",
              "currency": "EGP",
              "error_occured": false,
              "owner": 1188,
              "source_data.type": "card",
              "source_data.pan": "1234",
              "source_data.sub_type": "MasterCard"
            }
            """;

        // when
        var intention = JsonSerializer.Deserialize<CashInCreateIntentionResponse>(
            intentionJson,
            CashInJsonOptions.JsonOptions
        )!;
        var query = JsonSerializer.Deserialize<CashInCallbackQueryParameters>(
            queryJson,
            CashInJsonOptions.JsonOptions
        )!;

        // then
        intention
            .Created.Offset.Should()
            .Be(
                AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter.EgyptTimeZone.GetUtcOffset(
                    new DateTime(2026, 6, 1, 15, 0, 0)
                )
            );
        query.UpdatedAt.Offset.Should().Be(TimeSpan.FromHours(2));
    }

    [Fact]
    public void should_accept_long_cent_amounts_exceeding_int_max_value_in_page_filters()
    {
        // given
        const long largeFrom = (long)int.MaxValue + 100L;
        const long largeTo = (long)int.MaxValue + 500L;

        // when
        var orders = CashInOrdersPageRequest
            .Create.WithAmountFilter(largeFrom, largeTo)
            .WithPaidAmountFilter(largeFrom, largeTo);
        var tx = CashInTransactionsPageRequest.Create.WithAmountFilter(largeFrom, largeTo);

        // then
        orders.Query["amount_from"].Should().Be(largeFrom.ToString(CultureInfo.InvariantCulture));
        orders.Query["amount_to"].Should().Be(largeTo.ToString(CultureInfo.InvariantCulture));
        orders.Query["paid_amount_from"].Should().Be(largeFrom.ToString(CultureInfo.InvariantCulture));
        orders.Query["paid_amount_to"].Should().Be(largeTo.ToString(CultureInfo.InvariantCulture));
        tx.Query["amount_from"].Should().Be(largeFrom.ToString(CultureInfo.InvariantCulture));
        tx.Query["amount_to"].Should().Be(largeTo.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void should_try_parse_known_and_unknown_delivery_statuses_without_throwing()
    {
        "delivered".TryToDeliveryStatus(out var delivered).Should().BeTrue();
        delivered.Should().Be(DeliveryStatus.Delivered);

        "Return Scheduled".TryToDeliveryStatus(out var ret).Should().BeTrue();
        ret.Should().Be(DeliveryStatus.ReturnScheduled);

        ((string?)null).TryToDeliveryStatus(out _).Should().BeFalse();
        "".TryToDeliveryStatus(out _).Should().BeFalse();
        "Cancelled".TryToDeliveryStatus(out _).Should().BeFalse();
        "FutureStatus".TryToDeliveryStatus(out _).Should().BeFalse();
    }

    [Fact]
    public void should_validate_hmac_round_trip_after_parsing_get_callback_query_with_encoded_plus()
    {
        // given - query string with %2B in created_at and + (space) in data.message
        const string hmacSecret = "test-hmac-key";
        const string baseQuery =
            "?id=11113222&pending=false&amount_cents=50000&success=true&is_auth=false&is_capture=false"
            + "&is_standalone_payment=true&is_voided=false&is_refunded=false&is_3d_secure=true&integration_id=1111"
            + "&has_parent_transaction=false&order=11112345&created_at=2021-08-02T15%3A45%3A26.988117%2B02%3A00"
            + "&currency=EGP&error_occured=false&owner=1188&source_data.type=card&source_data.pan=1234"
            + "&source_data.sub_type=MasterCard&data.message=Payment+Approved";

        CashInCallbackQueryParameters.TryParseQuery($"{baseQuery}&hmac=placeholder", out var seed).Should().BeTrue();
        var computedHmac = Convert.ToHexStringLower(
            HMACSHA512.HashData(
                Encoding.UTF8.GetBytes(hmacSecret),
                Encoding.UTF8.GetBytes(seed!.ToConcatenatedString())
            )
        );

        var optionsMonitor = Substitute.For<IOptionsMonitor<PaymobCashInOptions>>();
        optionsMonitor.CurrentValue.Returns(
            new PaymobCashInOptions
            {
                ApiKey = "api-key",
                Hmac = hmacSecret,
                SecretKey = "secret-key",
            }
        );
        using var httpClient = new HttpClient();
        var broker = new PaymobCashInBroker(httpClient, Substitute.For<IPaymobCashInAuthenticator>(), optionsMonitor);

        // when
        var parsed = CashInCallbackQueryParameters.TryParseQuery(
            $"{baseQuery}&hmac={computedHmac}",
            out var parameters
        );

        // then
        parsed.Should().BeTrue();
        parameters!.CreatedAt.Should().Be("2021-08-02T15:45:26.988117+02:00");
        parameters.DataMessage.Should().Be("Payment Approved");
        broker.Validate(parameters).Should().BeTrue();
    }

    [Fact]
    public void should_handle_empty_optional_fields_and_reject_missing_or_invalid_get_callback_query_fields()
    {
        // given - empty source_data.pan= is valid for non-card channels like wallet/kiosk
        const string emptyPanQuery =
            "?hmac=abc123&id=11113222&pending=false&amount_cents=50000&success=true&is_auth=false&is_capture=false"
            + "&is_standalone_payment=true&is_voided=false&is_refunded=false&is_3d_secure=false&integration_id=1111"
            + "&has_parent_transaction=false&order=11112345&created_at=2021-08-02T15%3A45%3A26&currency=EGP"
            + "&error_occured=false&owner=1188&source_data.type=wallet&source_data.pan=&source_data.sub_type=wallet";
        const string missingRequiredQuery = "?hmac=abc123&id=11113222&pending=false&amount_cents=50000&success=true";
        const string invalidDiscountDetailsQuery = $"{emptyPanQuery}&discount_details=not-json";
        const string invalidUpdatedAtQuery = $"{emptyPanQuery}&updated_at=not-a-date";

        // when & then
        CashInCallbackQueryParameters.TryParseQuery(emptyPanQuery, out var parsed).Should().BeTrue();
        parsed!.SourceDataPan.Should().BeEmpty();

        CashInCallbackQueryParameters.TryParseQuery(missingRequiredQuery, out _).Should().BeFalse();
        CashInCallbackQueryParameters.TryParseQuery(invalidDiscountDetailsQuery, out _).Should().BeFalse();
        CashInCallbackQueryParameters.TryParseQuery(invalidUpdatedAtQuery, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"type":"TRANSACTION","obj":"not-an-object"}""")]
    [InlineData("""{"type":"TRANSACTION","obj":[1,2,3]}""")]
    [InlineData("""{"type":"TRANSACTION","obj":{"id":1}}""")]
    public void should_return_false_from_try_get_transaction_when_payload_is_malformed(string json)
    {
        // given
        var envelope = JsonSerializer.Deserialize<CashInCallback>(json, CashInJsonOptions.JsonOptions)!;

        // when & then
        envelope.TryGetTransaction(out var transaction).Should().BeFalse();
        transaction.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"type":"TOKEN","obj":"not-an-object"}""")]
    [InlineData("""{"type":"TOKEN","obj":[1,2,3]}""")]
    [InlineData("""{"type":"TOKEN","obj":{"id":"not-a-number"}}""")]
    public void should_return_false_from_try_get_token_when_payload_is_malformed(string json)
    {
        // given
        var envelope = JsonSerializer.Deserialize<CashInCallback>(json, CashInJsonOptions.JsonOptions)!;

        // when & then
        envelope.TryGetToken(out var token).Should().BeFalse();
        token.Should().BeNull();
    }

    [Fact]
    public void should_evaluate_retry_after_cap_for_delta_http_date_missing_date_and_lagged_local_clock()
    {
        // given
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        using var shortDelta = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        shortDelta.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));

        using var longDelta = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        longDelta.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(6));

        using var shortHttpDate = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        shortHttpDate.Headers.Date = now;
        shortHttpDate.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(5));

        using var longHttpDate = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        longHttpDate.Headers.Date = now;
        longHttpDate.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(6));

        using var missingDateHeader = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        missingDateHeader.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(2));

        using var laggedLocalClock = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        laggedLocalClock.Headers.Date = now.AddSeconds(30);
        laggedLocalClock.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(32));

        // then
        PaymobCashInResilience.ExceedsMaxRetryAfter(shortDelta, now).Should().BeFalse();
        PaymobCashInResilience.ExceedsMaxRetryAfter(longDelta, now).Should().BeTrue();
        PaymobCashInResilience.ExceedsMaxRetryAfter(shortHttpDate, now).Should().BeFalse();
        PaymobCashInResilience.ExceedsMaxRetryAfter(longHttpDate, now).Should().BeTrue();
        PaymobCashInResilience.ExceedsMaxRetryAfter(missingDateHeader, now).Should().BeTrue();
        PaymobCashInResilience.ExceedsMaxRetryAfter(laggedLocalClock, now).Should().BeTrue();
    }
}
