// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Payments.Paymob;
using Headless.Payments.Paymob.CashOut;
using Headless.Payments.Paymob.CashOut.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class PaymobCashOutServiceTests : TestBase
{
    private const string _BudgetExceeded =
        """{"transaction_id":"tx-budget","issuer":"vodafone","msisdn":"01012345678","amount":150,"disbursement_status":"failed","status_code":"400","status_description":"the amount to be disbursed exceeds you budget limit"}""";

    private const string _FieldError =
        """{"transaction_id":"tx-field","issuer":"vodafone","msisdn":"01012345678","amount":150,"disbursement_status":"failed","status_code":"400","status_description":{"msisdn":["Phonenumbers entered are incorrect"]}}""";

    [Fact]
    public async Task should_report_a_provider_failure_when_paymob_says_the_budget_is_exceeded()
    {
        // given: the description arrives as JSON text, the way the broker deserializes Paymob's response
        await using var services = _CreateServices(_BudgetExceeded);
        var service = services.GetRequiredService<ICashOutService>();

        // when
        var result = await service.DisburseAsync(new VodafoneCashOutRequest(150m, "01012345678"), AbortToken);

        // then: an exhausted payout wallet is the operator's problem, not an invalid request from the caller
        result.IsRejected.Should().BeTrue();
        result.Error!.Code.Should().Be(PaymobErrors.Codes.CashOut.ProviderConnectionFailed);
    }

    [Fact]
    public async Task should_report_a_provider_failure_when_a_hand_built_transaction_says_the_budget_is_exceeded()
    {
        // given
        var transaction = new CashOutTransaction
        {
            Issuer = "vodafone",
            DisbursementStatus = "failed",
            StatusCode = "400",
            StatusDescription = "The amount to be disbursed exceeds you budget limit",
        };
        await using var services = _CreateServices(transaction);
        var service = services.GetRequiredService<ICashOutService>();

        // when
        var result = await service.DisburseAsync(new VodafoneCashOutRequest(150m, "01012345678"), AbortToken);

        // then
        result.Error!.Code.Should().Be(PaymobErrors.Codes.CashOut.ProviderConnectionFailed);
    }

    [Fact]
    public async Task should_report_an_invalid_request_when_paymob_rejects_a_field()
    {
        // given
        await using var services = _CreateServices(_FieldError);
        var service = services.GetRequiredService<ICashOutService>();

        // when
        var result = await service.DisburseAsync(new VodafoneCashOutRequest(150m, "01012345678"), AbortToken);

        // then
        result.IsRejected.Should().BeTrue();
        result.Error!.Code.Should().Be(PaymobErrors.Codes.CashOut.InvalidRequest);
    }

    [Fact]
    public async Task should_report_outcome_unknown_and_keep_the_body_when_the_broker_cannot_tell_if_paymob_paid()
    {
        // given
        await using var services = _CreateServices(
            PaymobCashOutResult.Unknown<CashOutTransaction>(
                new PaymobCashOutResultError("5xx", HttpStatusCode.BadGateway, Body: "upstream")
            )
        );
        var service = services.GetRequiredService<ICashOutService>();

        // when
        var result = await service.DisburseAsync(new VodafoneCashOutRequest(150m, "01012345678"), AbortToken);

        // then - the caller must not see this as a rejection it can retry
        result.Outcome.Should().Be(PaymobCashOutOutcome.Unknown);
        result.IsRejected.Should().BeFalse();
        result.Error!.Code.Should().Be(PaymobErrors.Codes.CashOut.OutcomeUnknown);
        result.Response.Should().Be("upstream");
    }

    [Fact]
    public async Task should_report_a_provider_failure_when_the_broker_rejects_without_a_body()
    {
        // given
        await using var services = _CreateServices(
            PaymobCashOutResult.Rejected<CashOutTransaction>(
                new PaymobCashOutResultError("4xx", HttpStatusCode.Unauthorized)
            )
        );
        var service = services.GetRequiredService<ICashOutService>();

        // when
        var result = await service.DisburseAsync(new VodafoneCashOutRequest(150m, "01012345678"), AbortToken);

        // then
        result.IsRejected.Should().BeTrue();
        result.Error!.Code.Should().Be(PaymobErrors.Codes.CashOut.ProviderConnectionFailed);
    }

    [Fact]
    public async Task should_report_success_with_status_when_paymob_accepts_a_pending_payout()
    {
        // given
        await using var services = _CreateServices(
            """{"transaction_id":"tx-ok","issuer":"vodafone","amount":150,"disbursement_status":"pending","status_code":"8000"}"""
        );
        var service = services.GetRequiredService<ICashOutService>();

        // when
        var result = await service.DisburseAsync(new VodafoneCashOutRequest(150m, "01012345678"), AbortToken);

        // then
        result.IsSucceeded.Should().BeTrue();
        result.Data!.TransactionId.Should().Be("tx-ok");
        result.Data.Status.Should().Be(CashOutResponseStatus.Pending);
        result.Response.Should().Contain("tx-ok");
    }

    [Theory]
    [InlineData(PaymobCashOutOutcome.Rejected)]
    [InlineData(PaymobCashOutOutcome.Unknown)]
    public async Task should_forward_the_outcome_of_a_kiosk_payout(PaymobCashOutOutcome outcome)
    {
        // given
        var error = new PaymobCashOutResultError("failed", HttpStatusCode.BadGateway);
        await using var services = _CreateServices(
            outcome is PaymobCashOutOutcome.Rejected
                ? PaymobCashOutResult.Rejected<CashOutTransaction>(error)
                : PaymobCashOutResult.Unknown<CashOutTransaction>(error)
        );
        var service = services.GetRequiredService<ICashOutService>();

        // when
        var result = await service.DisburseAsync(_KioskRequest(), AbortToken);

        // then
        result.Outcome.Should().Be(outcome);
    }

    [Fact]
    public async Task should_report_outcome_unknown_when_paymob_accepts_a_kiosk_payout_without_a_billing_reference()
    {
        // given - the payout is committed, but the recipient has nothing to collect it with
        await using var services = _CreateServices(
            """{"transaction_id":"tx-aman","issuer":"aman","amount":150,"disbursement_status":"successful","status_code":"200"}"""
        );
        var service = services.GetRequiredService<ICashOutService>();

        // when
        var result = await service.DisburseAsync(_KioskRequest(), AbortToken);

        // then
        result.IsUnknown.Should().BeTrue();
        result.Error!.Code.Should().Be(PaymobErrors.Codes.CashOut.OutcomeUnknown);
    }

    [Fact]
    public void should_have_unique_bank_names_and_codes_in_cash_out_banks()
    {
        CashOutBanks.All.Should().OnlyHaveUniqueItems(b => b.Name);
        CashOutBanks.All.Should().OnlyHaveUniqueItems(b => b.Code);
        CashOutBanks
            .All.Single(b => string.Equals(b.Name, "Central Bank Of Egypt", StringComparison.Ordinal))
            .Code.Should()
            .Be("CBE");
    }

    [Theory]
    [InlineData("""{"issuer":"vodafone","amount":150,"disbursement_status":"successful","status_code":"200"}""")]
    [InlineData(
        """{"transaction_id":null,"issuer":"vodafone","amount":150,"disbursement_status":"pending","status_code":"8000"}"""
    )]
    [InlineData(
        """{"transaction_id":"   ","issuer":"vodafone","amount":150,"disbursement_status":"successful","status_code":"200"}"""
    )]
    public async Task should_report_outcome_unknown_when_accepted_payout_omits_transaction_id(string responseJson)
    {
        // given
        await using var services = _CreateServices(responseJson);
        var service = services.GetRequiredService<ICashOutService>();

        // when
        var walletResult = await service.DisburseAsync(new VodafoneCashOutRequest(150m, "01012345678"), AbortToken);
        var kioskWithBill = JsonSerializer.Deserialize<CashOutTransaction>(
            """{"transaction_id":"","issuer":"aman","amount":150,"disbursement_status":"successful","status_code":"200","aman_cashing_details":{"bill_reference":12345}}""",
            CashOutJsonOptions.JsonOptions
        )!;
        await using var kioskServices = _CreateServices(kioskWithBill);
        var kioskResult = await kioskServices
            .GetRequiredService<ICashOutService>()
            .DisburseAsync(_KioskRequest(), AbortToken);

        // then
        walletResult.IsUnknown.Should().BeTrue();
        walletResult.Error!.Code.Should().Be(PaymobErrors.Codes.CashOut.OutcomeUnknown);
        kioskResult.IsUnknown.Should().BeTrue();
        kioskResult.Error!.Code.Should().Be(PaymobErrors.Codes.CashOut.OutcomeUnknown);
    }

    [Fact]
    public async Task should_not_emit_cash_out_transaction_object_or_pii_in_structured_log_state()
    {
        // given
        var sink = new CapturingLoggerProvider();
        var budgetExceeded = new CashOutTransaction
        {
            TransactionId = "tx-budget",
            Issuer = "vodafone",
            Msisdn = "01099887766",
            FullName = "Sensitive Recipient",
            Amount = 150m,
            DisbursementStatus = "failed",
            StatusCode = "400",
            StatusDescription = "the amount to be disbursed exceeds you budget limit",
        };
        var missingBill = new CashOutTransaction
        {
            TransactionId = "tx-aman",
            Issuer = "aman",
            Msisdn = "01099887766",
            FullName = "Sensitive Recipient",
            Amount = 150m,
            DisbursementStatus = "successful",
            StatusCode = "200",
        };

        await using var budgetServices = _CreateServices(budgetExceeded, sink);
        await using var kioskServices = _CreateServices(missingBill, sink);

        // when
        _ = await budgetServices
            .GetRequiredService<ICashOutService>()
            .DisburseAsync(new VodafoneCashOutRequest(150m, "01099887766"), AbortToken);
        _ = await kioskServices.GetRequiredService<ICashOutService>().DisburseAsync(_KioskRequest(), AbortToken);

        // then
        sink.CapturedValues.Should().NotBeEmpty();
        sink.CapturedValues.Should().NotContain(v => v is CashOutTransaction);
        sink.CapturedValues.Select(v => v?.ToString())
            .Should()
            .NotContain(s =>
                s != null
                && (
                    s.Contains("01099887766", StringComparison.Ordinal)
                    || s.Contains("Sensitive Recipient", StringComparison.Ordinal)
                )
            );
    }

    [Fact]
    public void should_assign_unique_logger_message_event_ids_across_paymob_assembly()
    {
        var eventIds = typeof(SetupPaymobServices)
            .Assembly.GetTypes()
            .SelectMany(t =>
                t.GetMethods(
                    System.Reflection.BindingFlags.Static
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Public
                )
            )
            .Select(m =>
                (Microsoft.Extensions.Logging.LoggerMessageAttribute?)
                    Attribute.GetCustomAttribute(m, typeof(Microsoft.Extensions.Logging.LoggerMessageAttribute))
            )
            .Where(a => a is not null)
            .Select(a => a!.EventId)
            .ToList();

        eventIds.Should().NotBeEmpty();
        eventIds.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task should_throw_argument_null_exception_when_any_disburse_overload_receives_null_request()
    {
        // given
        await using var services = _CreateServices(
            PaymobCashOutResult.Rejected<CashOutTransaction>(new PaymobCashOutResultError("unused"))
        );
        var service = services.GetRequiredService<ICashOutService>();

        // when & then
        await FluentActions
            .Invoking(() => service.DisburseAsync((VodafoneCashOutRequest)null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
        await FluentActions
            .Invoking(() => service.DisburseAsync((EtisalatCashOutRequest)null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
        await FluentActions
            .Invoking(() => service.DisburseAsync((OrangeCashOutRequest)null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
        await FluentActions
            .Invoking(() => service.DisburseAsync((BankWalletCashOutRequest)null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
        await FluentActions
            .Invoking(() => service.DisburseAsync((BankAccountCashOutRequest)null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
        await FluentActions
            .Invoking(() => service.DisburseAsync((KioskCashOutRequest)null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
    }

    private sealed class CapturingLoggerProvider : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public List<object?> CapturedValues { get; } = [];

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) =>
            new CapturingLogger(CapturedValues);

        public void Dispose() { }

        private sealed class CapturingLogger(List<object?> capturedValues) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(
                Microsoft.Extensions.Logging.LogLevel logLevel,
                Microsoft.Extensions.Logging.EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var (_, value) in pairs)
                    {
                        capturedValues.Add(value);
                    }
                }
            }
        }
    }

    private static KioskCashOutRequest _KioskRequest()
    {
        return new KioskCashOutRequest(150m, "01012345678", "First", "Last", "first@example.com");
    }

    private static ServiceProvider _CreateServices(string responseJson)
    {
        return _CreateServices(
            JsonSerializer.Deserialize<CashOutTransaction>(responseJson, CashOutJsonOptions.JsonOptions)!
        );
    }

    private static ServiceProvider _CreateServices(
        CashOutTransaction transaction,
        Microsoft.Extensions.Logging.ILoggerProvider? loggerProvider = null
    )
    {
        var outcome =
            transaction.IsSuccess() || transaction.IsPending()
                ? PaymobCashOutResult.Succeeded(transaction)
                : PaymobCashOutResult.Rejected(
                    new PaymobCashOutResultError("rejected", HttpStatusCode.OK),
                    transaction
                );

        return _CreateServices(outcome, loggerProvider);
    }

    private static ServiceProvider _CreateServices(
        PaymobCashOutResult<CashOutTransaction> outcome,
        Microsoft.Extensions.Logging.ILoggerProvider? loggerProvider = null
    )
    {
        var broker = Substitute.For<IPaymobCashOutBroker>();
        broker.DisburseAsync(Arg.Any<CashOutDisburseRequest>(), Arg.Any<CancellationToken>()).Returns(outcome);

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            if (loggerProvider is not null)
            {
                builder.AddProvider(loggerProvider);
            }
        });
        services.AddSingleton(broker);
        services.AddPaymobServices();

        return services.BuildServiceProvider();
    }
}
