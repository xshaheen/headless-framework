// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Payments.Paymob.CashIn.Internal;

namespace Headless.Payments.Paymob.CashIn;

public sealed class CashInTransaction
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("pending")]
    public bool Pending { get; init; }

    [JsonPropertyName("error_occured")]
    public bool ErrorOccured { get; init; }

    [JsonPropertyName("amount_cents")]
    public long AmountCents { get; init; }

    /// <summary>"N/A" or decimal number</summary>
    [JsonPropertyName("fees")]
    [JsonConverter(typeof(AddNullableAmountConverter))]
    [field: AllowNull, MaybeNull]
    public string Fees
    {
        get => field ?? "0.0";
        init => field = value ?? "0.0";
    } = "0.0";

    /// <summary>"N/A" or decimal number</summary>
    [JsonPropertyName("vat")]
    [JsonConverter(typeof(AddNullableAmountConverter))]
    [field: AllowNull, MaybeNull]
    public string Vat
    {
        get => field ?? "0.0";
        init => field = value ?? "0.0";
    } = "0.0";

    [JsonPropertyName("created_at")]
    [JsonConverter(typeof(AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter))]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("paid_at")]
    [JsonConverter(typeof(AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter))]
    public DateTimeOffset? PaidAt { get; init; }

    [JsonPropertyName("is_auth")]
    public bool IsAuth { get; init; }

    [JsonPropertyName("is_capture")]
    public bool IsCapture { get; init; }

    [JsonPropertyName("refunded_amount_cents")]
    public long RefundedAmountCents { get; init; }

    [JsonPropertyName("source_id")]
    public long SourceId { get; init; }

    [JsonPropertyName("is_captured")]
    public bool IsCaptured { get; init; }

    [JsonPropertyName("captured_amount")]
    public long CapturedAmount { get; init; }

    [JsonPropertyName("owner")]
    public long Owner { get; init; }

    [JsonPropertyName("is_standalone_payment")]
    public bool IsStandalonePayment { get; init; }

    [JsonPropertyName("is_voided")]
    public bool IsVoided { get; init; }

    [JsonPropertyName("is_refunded")]
    public bool IsRefunded { get; init; }

    [JsonPropertyName("is_3d_secure")]
    public bool Is3DSecure { get; init; }

    [JsonPropertyName("is_void")]
    public bool IsVoid { get; init; }

    [JsonPropertyName("is_refund")]
    public bool IsRefund { get; init; }

    [JsonPropertyName("is_hidden")]
    public bool IsHidden { get; init; }

    [JsonPropertyName("is_live")]
    public bool IsLive { get; init; }

    [JsonPropertyName("integration_id")]
    public long IntegrationId { get; init; }

    [JsonPropertyName("profile_id")]
    public long ProfileId { get; init; }

    [JsonPropertyName("currency")]
    public required string Currency { get; init; }

    [JsonPropertyName("api_source")]
    public required string ApiSource { get; init; }

    [JsonPropertyName("has_parent_transaction")]
    public bool HasParentTransaction { get; init; }

    [JsonPropertyName("terminal_id")]
    public string? TerminalId { get; init; }

    [JsonPropertyName("is_cashout")]
    public bool IsCashOut { get; init; }

    [JsonPropertyName("is_upg")]
    public bool IsUpg { get; init; }

    [JsonPropertyName("integration_type")]
    public string? IntegrationType { get; init; }

    [JsonPropertyName("card_type")]
    public string? CardType { get; init; }

    [JsonPropertyName("routing_bank")]
    public string? RoutingBank { get; init; }

    [JsonPropertyName("card_holder_bank")]
    public string? CardHolderBank { get; init; }

    [JsonPropertyName("converted_gross_amount")]
    public object? ConvertedGrossAmount { get; init; }

    [JsonPropertyName("trx_settlement_curr")]
    public object? TrxSettlementCurr { get; init; }

    [JsonPropertyName("parent_transaction")]
    public object? ParentTransaction { get; init; }

    /// <summary>Opaque Paymob passthrough value; shape is provider-defined and usually <see langword="null"/>.</summary>
    [JsonPropertyName("wallet_transaction_type")]
    public object? WalletTransactionType { get; init; }

    /// <summary>Opaque Paymob passthrough value; shape is provider-defined and usually <see langword="null"/>.</summary>
    [JsonPropertyName("installment")]
    public object? Installment { get; init; }

    /// <summary>Opaque Paymob passthrough value; shape is provider-defined and usually <see langword="null"/>.</summary>
    [JsonPropertyName("merchant_staff_tag")]
    public object? MerchantStaffTag { get; init; }

    /// <summary>Opaque Paymob passthrough value; shape is provider-defined and usually <see langword="null"/>.</summary>
    [JsonPropertyName("other_endpoint_reference")]
    public object? OtherEndpointReference { get; init; }

    [JsonPropertyName("source_data")]
    public CashInTransactionSourceData? SourceData { get; init; }

    [JsonPropertyName("data")]
    public CashInTransactionData? Data { get; init; }

    [JsonPropertyName("order")]
    public CashInOrder? Order { get; init; }

    [JsonPropertyName("billing_data")]
    public CashInTransactionBillingData? BillingData { get; init; }

    [JsonExtensionData]
    public IDictionary<string, object?>? ExtensionData { get; set; }

    public bool IsCard()
    {
        return string.Equals(SourceData?.Type, "card", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsWallet()
    {
        return string.Equals(SourceData?.Type, "wallet", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsCashCollection()
    {
        return string.Equals(SourceData?.Type, "cash_present", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsAcceptKiosk()
    {
        return string.Equals(SourceData?.Type, "aggregator", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsFromIFrame()
    {
        return string.Equals(ApiSource, "IFRAME", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsInvoice()
    {
        return string.Equals(ApiSource, "INVOICE", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsInsufficientFundError()
    {
        return string.Equals(Data?.TxnResponseCode, "INSUFFICIENT_FUNDS", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsAuthenticationFailedError()
    {
        return string.Equals(Data?.TxnResponseCode, "AUTHENTICATION_FAILED", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsDeclinedError()
    {
        // "data.message": may be "Do not honour", or "Invalid card number", ...
        return string.Equals(Data?.TxnResponseCode, "DECLINED", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsRiskChecksError()
    {
        return Data is { TxnResponseCode: "11", Message: not null }
            && Data.Message.Contains("transaction did not pass risk checks", StringComparison.OrdinalIgnoreCase);
    }

    public (string CardNumber, string? Type, string? Bank)? Card()
    {
        if (!IsCard())
        {
            return null;
        }

        var last4 = Data?.CardNum ?? SourceData?.Pan ?? "xxxx";
        var bank = CardHolderBank ?? "Other";
        var type = CardType ?? Data?.CardType ?? SourceData?.SubType;

        type = type?.ToUpperInvariant() switch
        {
            "MASTERCARD" => "MasterCard",
            "VISA" => "Visa",
            _ => type,
        };

        return (last4, type, string.Equals(bank, "-", StringComparison.Ordinal) ? null : bank);
    }
}
