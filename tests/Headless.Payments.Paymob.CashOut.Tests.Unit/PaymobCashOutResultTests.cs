// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Payments.Paymob.CashOut;
using Headless.Testing.Tests;

namespace Tests;

public sealed class PaymobCashOutResultTests : TestBase
{
    private static readonly PaymobCashOutResultError _Error = new("boom", HttpStatusCode.BadGateway);

    [Fact]
    public void should_invoke_the_branch_of_each_outcome_when_matching()
    {
        // when
        var succeeded = PaymobCashOutResult.Succeeded(5).Match(v => $"ok {v}", _ => "rejected", _ => "unknown");
        var rejected = PaymobCashOutResult
            .Rejected<int>(_Error)
            .Match(_ => "ok", e => $"rejected {e.Message}", _ => "unknown");
        var unknown = PaymobCashOutResult
            .Unknown<int>(_Error)
            .Match(_ => "ok", _ => "rejected", e => $"unknown {e.Message}");

        // then
        succeeded.Should().Be("ok 5");
        rejected.Should().Be("rejected boom");
        unknown.Should().Be("unknown boom");
    }

    [Fact]
    public void should_project_only_a_succeeded_value_when_mapping()
    {
        // when
        var succeeded = PaymobCashOutResult.Succeeded(5).Map(v => v * 2);
        var unknown = PaymobCashOutResult.Unknown(_Error, value: 5).Map(v => v * 2);

        // then
        succeeded.Value.Should().Be(10);
        unknown.IsUnknown.Should().BeTrue();
        unknown.Error.Should().BeSameAs(_Error);
        unknown.Value.Should().Be(0);
    }

    [Fact]
    public void should_keep_the_parsed_answer_on_a_rejected_result()
    {
        // when
        var result = PaymobCashOutResult.Rejected(_Error, value: "declined");

        // then
        result.Outcome.Should().Be(PaymobCashOutOutcome.Rejected);
        result.IsSucceeded.Should().BeFalse();
        result.Value.Should().Be("declined");
    }

    [Fact]
    public void should_read_an_unset_outcome_as_unknown()
    {
        // then - a default outcome must never look safe to act on as a success
        default(PaymobCashOutOutcome).Should().Be(PaymobCashOutOutcome.Unknown);
    }

    [Fact]
    public void should_redact_sensitive_fields_in_cash_out_record_to_string_outputs()
    {
        // given
        var error = new PaymobCashOutResultError(
            "Paymob rejected the request.",
            HttpStatusCode.BadRequest,
            Body: """{"msisdn":"01012345678","full_name":"Ahmed Ali"}"""
        );
        var auth = new CashOutAuthenticationResponse
        {
            AccessToken = "secret-access-token-value",
            RefreshToken = "secret-refresh-token-value",
            Scope = "read write",
            TokenType = "Bearer",
            ExpiresIn = 3600,
        };
        var bankRequest = CashOutDisburseRequest.BankCard(
            100m,
            "1234567890123456",
            "CIB",
            BankTransactionTypes.CashTransfer,
            "Ahmed Ali"
        );
        var kioskRequest = CashOutDisburseRequest.Accept(100m, "01012345678", "Ahmed", "Ali", "ahmed@example.com");

        // when
        var errorText = error.ToString();
        var authText = auth.ToString();
        var bankText = bankRequest.ToString();
        var kioskText = kioskRequest.ToString();

        // then
        errorText.Should().NotContain("01012345678").And.NotContain("Ahmed Ali");
        authText.Should().NotContain("secret-access-token-value").And.NotContain("secret-refresh-token-value");
        bankText.Should().NotContain("1234567890123456").And.NotContain("Ahmed Ali");
        kioskText
            .Should()
            .NotContain("01012345678")
            .And.NotContain("Ahmed")
            .And.NotContain("Ali")
            .And.NotContain("ahmed@example.com");

        // service-level request records and Aman cashing details also redact PII and pickup references
        var bankAccountReq = new BankAccountCashOutRequest(
            100m,
            "1234567890123456",
            "CIB",
            BankTransactionType.CashTransfer,
            "Ahmed Ali"
        );
        var bankWalletReq = new BankWalletCashOutRequest(100m, "01012345678", "Ahmed Ali");
        var orangeReq = new OrangeCashOutRequest(100m, "01212345678", "Ahmed Ali");
        var vodafoneReq = new VodafoneCashOutRequest(100m, "01012345678");
        var etisalatReq = new EtisalatCashOutRequest(100m, "01112345678");
        var kioskReq = new KioskCashOutRequest(100m, "01012345678", "Ahmed", "Ali", "ahmed@example.com");
        var amanDetails = new CashOutDisburseResponseAmanCashingDetails
        {
            BillingReference = 987654321,
            IsPaid = false,
            ExtensionData = new Dictionary<string, object?>(StringComparer.Ordinal) { ["secret"] = "extra-pii" },
        };

        bankAccountReq.ToString().Should().NotContain("1234567890123456").And.NotContain("Ahmed Ali");
        bankWalletReq.ToString().Should().NotContain("01012345678").And.NotContain("Ahmed Ali");
        orangeReq.ToString().Should().NotContain("01212345678").And.NotContain("Ahmed Ali");
        vodafoneReq.ToString().Should().NotContain("01012345678");
        etisalatReq.ToString().Should().NotContain("01112345678");
        kioskReq
            .ToString()
            .Should()
            .NotContain("01012345678")
            .And.NotContain("Ahmed")
            .And.NotContain("Ali")
            .And.NotContain("ahmed@example.com");
        amanDetails.ToString().Should().NotContain("987654321").And.NotContain("extra-pii");
    }
}
