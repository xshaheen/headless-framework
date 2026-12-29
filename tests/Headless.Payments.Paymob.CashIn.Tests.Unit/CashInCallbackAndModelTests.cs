// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Payments.Paymob.CashIn;
using Headless.Payments.Paymob.CashIn.Internal;
using Headless.Testing.Tests;

namespace Tests;

public sealed class CashInCallbackAndModelTests : TestBase
{
    [Fact]
    public void should_preserve_default_discount_details_when_omitted_under_source_generated_json()
    {
        // given
        const string json = """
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
              "created_at": "2021-08-02T15:45:26.988117",
              "currency": "EGP",
              "error_occured": false,
              "owner": 1188,
              "source_data.type": "card",
              "source_data.pan": "1234",
              "source_data.sub_type": "MasterCard",
              "discount_details": null
            }
            """;

        // when
        var parameters = JsonSerializer.Deserialize<CashInCallbackQueryParameters>(json, CashInJsonOptions.JsonOptions);

        // then
        parameters.Should().NotBeNull();
        parameters.DiscountDetails.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void should_read_card_info_safely_when_extension_data_holds_clr_strings_or_non_string_json_elements()
    {
        // given
        var clrExtensionTransaction = new CashInCallbackTransaction
        {
            Pending = false,
            Success = true,
            CreatedAt = "2026-01-01T12:00:00",
            Currency = "EGP",
            Order = new CashInCallbackTransactionOrder { Id = 1 },
            SourceData = new CashInCallbackTransactionSourceData { Type = "card", Pan = "1234" },
            ExtensionData = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["card_holder_bank"] = "CIB",
                ["card_type"] = "VISA",
            },
        };

        var nonStringJson = """
            {
              "id": 1,
              "amount_cents": 1000,
              "pending": false,
              "success": true,
              "created_at": "2026-01-01T12:00:00",
              "currency": "EGP",
              "order": { "id": 1 },
              "source_data": { "type": "card", "pan": "1234" },
              "card_holder_bank": 123,
              "card_type": false
            }
            """;
        var jsonExtensionTransaction = JsonSerializer.Deserialize<CashInCallbackTransaction>(
            nonStringJson,
            CashInJsonOptions.JsonOptions
        )!;

        // when
        var clrCard = clrExtensionTransaction.Card();
        var jsonCard = jsonExtensionTransaction.Card();

        // then
        clrCard.Should().NotBeNull();
        clrCard.Bank.Should().Be("CIB");
        clrCard.Type.Should().Be("Visa");

        jsonCard.Should().NotBeNull();
        jsonCard.Bank.Should().BeNull();
        jsonCard.Type.Should().BeNull();
    }

    [Fact]
    public void should_deserialize_callback_transaction_data_when_refunded_amount_is_empty_string_and_amounts_are_null()
    {
        // given
        const string json = """
            {
              "id": 192,
              "amount_cents": 1000,
              "pending": false,
              "success": true,
              "created_at": "2026-01-01T12:00:00",
              "currency": "EGP",
              "order": { "id": 7 },
              "data": {
                "refunded_amount": "",
                "amount": null,
                "authorised_amount": null,
                "captured_amount": ""
              }
            }
            """;

        // when
        var transaction = JsonSerializer.Deserialize<CashInCallbackTransaction>(json, CashInJsonOptions.JsonOptions);

        // then
        transaction.Should().NotBeNull();
        transaction.Data.Should().NotBeNull();
        transaction.Data.RefundedAmount.Should().BeNull();
        ((object?)transaction.Data.Amount).Should().BeNull();
        ((object?)transaction.Data.AuthorisedAmount).Should().BeNull();
        transaction.Data.CapturedAmount.Should().BeNull();
    }

    [Fact]
    public void should_preserve_non_nullable_string_init_defaults_under_source_generated_json()
    {
        // given & when - explicit null in JSON replaces plain { get; init; } = default unless guarded in accessor
        var merchant = JsonSerializer.Deserialize<CashInOrderMerchant>(
            """{"id":1,"company_name":null,"state":null,"country":null,"city":null,"postal_code":null,"street":null}""",
            CashInJsonOptions.JsonOptions
        )!;
        var transaction = JsonSerializer.Deserialize<CashInTransaction>(
            """{"id":1,"currency":"EGP","api_source":"IFRAME","fees":null,"vat":null}""",
            CashInJsonOptions.JsonOptions
        )!;
        var shipping = JsonSerializer.Deserialize<CashInOrderShippingData>(
            """{"first_name":"A","last_name":"B","email":"a@b.com","phone_number":"010","street":null,"shipping_method":null}""",
            CashInJsonOptions.JsonOptions
        )!;
        var billing = JsonSerializer.Deserialize<CashInTransactionBillingData>(
            """{"first_name":"A","last_name":"B","email":null,"phone_number":null,"ip_address":null}""",
            CashInJsonOptions.JsonOptions
        )!;
        var claimsBilling = JsonSerializer.Deserialize<CashInPayPaymentKeyClaimsBillingData>(
            """{"first_name":"A","last_name":"B","email":"a@b.com","phone_number":"010","country":null,"extra_description":null}""",
            CashInJsonOptions.JsonOptions
        )!;
        var intention = JsonSerializer.Deserialize<CashInCreateIntentionResponse>(
            """
            {
              "id": "pi_1",
              "client_secret": "sec",
              "special_reference": "ref",
              "confirmed": true,
              "status": "intended",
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
              "payment_keys": null,
              "payment_methods": [],
              "extras": { "creation_extras": { "merchant_order_id": "m1" }, "confirmation_extras": null }
            }
            """,
            CashInJsonOptions.JsonOptions
        )!;

        // then
        merchant.CompanyName.Should().Be(string.Empty);
        merchant.State.Should().Be(string.Empty);
        merchant.Country.Should().Be(string.Empty);
        merchant.City.Should().Be(string.Empty);
        merchant.PostalCode.Should().Be(string.Empty);
        merchant.Street.Should().Be(string.Empty);

        transaction.Fees.Should().Be("0.0");
        transaction.Vat.Should().Be("0.0");

        shipping.Street.Should().Be("NA");
        shipping.Building.Should().Be("NA");
        shipping.Floor.Should().Be("NA");
        shipping.Apartment.Should().Be("NA");
        shipping.City.Should().Be("NA");
        shipping.State.Should().Be("NA");
        shipping.Country.Should().Be("NA");
        shipping.PostalCode.Should().Be("NA");
        shipping.ExtraDescription.Should().Be("NA");
        shipping.ShippingMethod.Should().Be("UNK");

        billing.Email.Should().Be("NA");
        billing.PhoneNumber.Should().Be("NA");
        billing.Street.Should().Be("NA");
        billing.Building.Should().Be("NA");
        billing.Floor.Should().Be("NA");
        billing.Apartment.Should().Be("NA");
        billing.City.Should().Be("NA");
        billing.State.Should().Be("NA");
        billing.Country.Should().Be("NA");
        billing.PostalCode.Should().Be("NA");
        billing.IpAddress.Should().Be("NA");

        claimsBilling.Country.Should().Be("NA");
        claimsBilling.State.Should().Be("NA");
        claimsBilling.City.Should().Be("NA");
        claimsBilling.Street.Should().Be("NA");
        claimsBilling.Building.Should().Be("NA");
        claimsBilling.Floor.Should().Be("NA");
        claimsBilling.Apartment.Should().Be("NA");
        claimsBilling.PostalCode.Should().Be("NA");
        claimsBilling.ExtraDescription.Should().Be("NA");

        intention.PaymentKeys.Should().NotBeNull().And.BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_report_no_next_or_previous_page_when_cursor_is_null_or_whitespace(string? cursor)
    {
        // given
        var ordersPage = new CashInOrdersPage { Next = cursor, Previous = cursor };
        var transactionsPage = new CashInTransactionsPage { Next = cursor, Previous = cursor };

        // then
        ordersPage.HasNext().Should().BeFalse();
        ordersPage.HasPrevious().Should().BeFalse();
        transactionsPage.HasNext().Should().BeFalse();
        transactionsPage.HasPrevious().Should().BeFalse();
    }

    [Fact]
    public void should_redact_response_body_from_cash_in_result_error_to_string()
    {
        // given
        const string sensitiveBody = """{"email":"alice@example.com","phone":"+201001234567"}""";
        var error = new PaymobCashInResultError(
            "Paymob rejected the request with status code (400).",
            System.Net.HttpStatusCode.BadRequest,
            sensitiveBody
        );

        // when
        var text = error.ToString();

        // then
        text.Should().NotContain("alice@example.com");
        text.Should().NotContain("+201001234567");
        text.Should().Contain("Paymob rejected the request with status code (400).");
    }

    [Fact]
    public void should_redact_payment_key_and_iframe_src_from_card_cash_in_response_to_string()
    {
        // given
        var response = new PaymobCardCashInResponse(
            IframeSrc: "https://accept.paymob.com/api/acceptance/iframes/123?payment_token=secret-payment-key",
            PaymentKey: "secret-payment-key",
            OrderId: "order-42",
            Expiration: TimeSpan.FromMinutes(10)
        );

        // when
        var text = response.ToString();

        // then
        text.Should().NotContain("secret-payment-key");
        text.Should().Contain("order-42");
    }

    [Fact]
    public void should_match_transaction_channel_error_and_saved_token_flags_case_insensitively()
    {
        // given
        var cardTx = new CashInTransaction
        {
            Currency = "EGP",
            ApiSource = "iframe",
            SourceData = new CashInTransactionSourceData
            {
                Type = "Card",
                SubType = "VISA",
                Pan = "1234",
            },
            Data = new CashInTransactionData { TxnResponseCode = "declined" },
        };
        var walletTx = new CashInTransaction
        {
            Currency = "EGP",
            ApiSource = "invoice",
            SourceData = new CashInTransactionSourceData { Type = "Wallet", SubType = "NA" },
            Data = new CashInTransactionData { TxnResponseCode = "insufficient_funds" },
        };
        var authFailedTx = new CashInTransaction
        {
            Currency = "EGP",
            ApiSource = "IFRAME",
            SourceData = new CashInTransactionSourceData { Type = "Cash_Present", SubType = "NA" },
            Data = new CashInTransactionData { TxnResponseCode = "authentication_failed" },
        };
        var kioskTx = new CashInTransaction
        {
            Currency = "EGP",
            ApiSource = "IFRAME",
            SourceData = new CashInTransactionSourceData { Type = "Aggregator", SubType = "NA" },
        };
        var savedTokenSucceeded = new CashInSavedTokenPayResponse
        {
            Success = "True",
            Pending = "False",
            IsAuth = "false",
            IsCapture = "false",
            IsStandalonePayment = "true",
            IsVoided = "false",
            IsRefunded = "false",
            Is3DSecure = "false",
            HasParentTransaction = "false",
            Currency = "EGP",
            IsVoid = "false",
            IsRefund = "false",
            ErrorOccured = "False",
            Hmac = "h",
        };
        var savedTokenCreated = new CashInSavedTokenPayResponse
        {
            Success = "False",
            Pending = "True",
            IsAuth = "false",
            IsCapture = "false",
            IsStandalonePayment = "true",
            IsVoided = "false",
            IsRefunded = "false",
            Is3DSecure = "true",
            HasParentTransaction = "false",
            Currency = "EGP",
            IsVoid = "false",
            IsRefund = "false",
            ErrorOccured = "False",
            Hmac = "h",
        };

        // then
        cardTx.IsCard().Should().BeTrue();
        cardTx.IsFromIFrame().Should().BeTrue();
        cardTx.IsDeclinedError().Should().BeTrue();
        walletTx.IsWallet().Should().BeTrue();
        walletTx.IsInvoice().Should().BeTrue();
        walletTx.IsInsufficientFundError().Should().BeTrue();
        authFailedTx.IsCashCollection().Should().BeTrue();
        authFailedTx.IsAuthenticationFailedError().Should().BeTrue();
        kioskTx.IsAcceptKiosk().Should().BeTrue();
        savedTokenSucceeded.IsSuccess().Should().BeTrue();
        savedTokenCreated.IsCreatedSuccessfully().Should().BeTrue();
    }

    [Fact]
    public void should_apply_egypt_timezone_converter_to_delivery_status_updated_at()
    {
        // given
        var property = typeof(CashInCashDeliveryStatusObj).GetProperty(nameof(CashInCashDeliveryStatusObj.UpdatedAt))!;
        var converterAttribute = (JsonConverterAttribute?)
            Attribute.GetCustomAttribute(property, typeof(JsonConverterAttribute));

        const string json = """
            {
              "type": "DELIVERY_STATUS",
              "obj": {
                "order_id": 100,
                "order_delivery_status": "Delivered",
                "merchant_id": 5,
                "updated_at": "2026-06-01T15:00:00"
              }
            }
            """;

        // when
        var status = JsonSerializer.Deserialize<CashInCashDeliveryStatus>(json)!;

        // then
        converterAttribute.Should().NotBeNull();
        converterAttribute!.ConverterType.Should().Be<AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter>();
        status
            .Obj!.UpdatedAt.Offset.Should()
            .Be(
                AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter.EgyptTimeZone.GetUtcOffset(
                    new DateTime(2026, 6, 1, 15, 0, 0)
                )
            );
    }

    [Fact]
    public void should_throw_argument_null_exception_when_get_error_called_with_null_transaction()
    {
        var act = () => ((CashInCallbackTransaction)null!).GetError();

        act.Should().Throw<ArgumentNullException>();
    }
}
