// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Payments.Paymob.CashIn.Internal;

namespace Headless.Payments.Paymob.CashIn;

public sealed class CashInCallbackTransactionData
{
    [JsonPropertyName("bill_reference")]
    public long? BillReference { get; init; }

    [JsonPropertyName("gateway_integration_pk")]
    public long? GatewayIntegrationPk { get; init; }

    [JsonPropertyName("captured_amount")]
    [JsonConverter(typeof(NullableDecimalOrEmptyStringJsonConverter))]
    public decimal? CapturedAmount { get; init; }

    [JsonPropertyName("refunded_amount")]
    [JsonConverter(typeof(NullableDecimalOrEmptyStringJsonConverter))]
    public decimal? RefundedAmount { get; init; }

    [JsonPropertyName("transaction_no")]
    public string? TransactionNo { get; init; }

    [JsonPropertyName("authorize_id")]
    public string? AuthorizeId { get; init; }

    [JsonPropertyName("merchant_txn_ref")]
    public string? MerchantTxnRef { get; init; }

    [JsonPropertyName("authorised_amount")]
    [JsonConverter(typeof(NullableDecimalOrEmptyStringJsonConverter))]
    public decimal? AuthorisedAmount { get; init; }

    [JsonPropertyName("amount")]
    [JsonConverter(typeof(NullableDecimalOrEmptyStringJsonConverter))]
    public decimal? Amount { get; init; }

    [JsonPropertyName("merchant")]
    public string? Merchant { get; init; }

    [JsonPropertyName("card_type")]
    public string? CardType { get; init; }

    [JsonPropertyName("created_at")]
    [JsonConverter(typeof(AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter))]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("avs_result_code")]
    public string? AvsResultCode { get; init; }

    [JsonPropertyName("card_num")]
    public string? CardNum { get; init; }

    [JsonPropertyName("avs_acq_response_code")]
    public string? AvsAcqResponseCode { get; init; }

    [JsonPropertyName("txn_response_code")]
    public string? TxnResponseCode { get; init; }

    [JsonPropertyName("acq_response_code")]
    public string? AcqResponseCode { get; init; }

    [JsonPropertyName("receipt_no")]
    public string? ReceiptNo { get; init; }

    [JsonPropertyName("secure_hash")]
    public string? SecureHash { get; init; }

    [JsonPropertyName("klass")]
    public string? Klass { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("migs_result")]
    public string? MigsResult { get; init; }

    [JsonPropertyName("order_info")]
    public string? OrderInfo { get; init; }

    [JsonPropertyName("migs_transaction")]
    public CashInCallbackTransactionDataMigsTransaction? MigsTransaction { get; init; }

    [JsonPropertyName("migs_order")]
    public CashInCallbackTransactionDataMigsOrder? MigsOrder { get; init; }

    [JsonExtensionData]
    public IDictionary<string, object?>? ExtensionData { get; set; }
}
