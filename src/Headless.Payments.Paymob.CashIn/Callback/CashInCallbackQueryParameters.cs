// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Payments.Paymob.CashIn.Internal;

namespace Headless.Payments.Paymob.CashIn;

/// <summary>
/// Represents the flat query-string parameters Paymob appends to the merchant's callback URL
/// for GET-style transaction notifications.
/// </summary>
/// <remarks>
/// Parse the incoming request query string with <see cref="TryParseQuery"/> or
/// <see cref="TryFromQuery"/> (ASP.NET Core query model binding does not read
/// <see cref="JsonPropertyNameAttribute"/> for Paymob's snake_case and dotted keys).
/// Verify authenticity by passing the instance to
/// <c>IPaymobCashInBroker.Validate(CashInCallbackQueryParameters)</c>, which internally calls
/// <c>ToConcatenatedString</c> and checks the HMAC.
/// </remarks>
public sealed class CashInCallbackQueryParameters
{
    [JsonPropertyName("hmac")]
    public required string Hmac { get; init; }

    [JsonPropertyName("id")]
    public required long Id { get; init; }

    [JsonPropertyName("pending")]
    public required bool Pending { get; init; }

    [JsonPropertyName("amount_cents")]
    public required long AmountCents { get; init; }

    [JsonPropertyName("success")]
    public required bool Success { get; init; }

    [JsonPropertyName("is_auth")]
    public required bool IsAuth { get; init; }

    [JsonPropertyName("is_capture")]
    public required bool IsCapture { get; init; }

    [JsonPropertyName("is_standalone_payment")]
    public required bool IsStandalonePayment { get; init; }

    [JsonPropertyName("is_voided")]
    public required bool IsVoided { get; init; }

    [JsonPropertyName("is_refunded")]
    public required bool IsRefunded { get; init; }

    [JsonPropertyName("is_3d_secure")]
    public required bool Is3DSecure { get; init; }

    [JsonPropertyName("integration_id")]
    public required long IntegrationId { get; init; }

    [JsonPropertyName("has_parent_transaction")]
    public required bool HasParentTransaction { get; init; }

    [JsonPropertyName("order")]
    public required long OrderId { get; init; }

    [JsonPropertyName("created_at")]
    public required string CreatedAt { get; init; }

    [JsonPropertyName("currency")]
    public required string Currency { get; init; }

    [JsonPropertyName("error_occured")]
    public required bool ErrorOccurred { get; init; }

    [JsonPropertyName("owner")]
    public required long Owner { get; init; }

    [JsonPropertyName("source_data.type")]
    public required string SourceDataType { get; init; }

    [JsonPropertyName("source_data.pan")]
    public required string SourceDataPan { get; init; }

    [JsonPropertyName("source_data.sub_type")]
    public required string SourceDataSubType { get; init; }

    [JsonPropertyName("profile_id")]
    public long ProfileId { get; init; }

    [JsonPropertyName("merchant_commission")]
    public long MerchantCommission { get; init; }

    [JsonPropertyName("accept_fees")]
    public long AcceptFees { get; init; }

    [JsonPropertyName("is_void")]
    public bool IsVoid { get; init; }

    [JsonPropertyName("is_refund")]
    public bool IsRefund { get; init; }

    [JsonPropertyName("refunded_amount_cents")]
    public long RefundedAmountCents { get; init; }

    [JsonPropertyName("captured_amount")]
    public long CapturedAmount { get; init; }

    [JsonPropertyName("updated_at")]
    [JsonConverter(typeof(AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter))]
    public DateTimeOffset UpdatedAt { get; init; }

    [JsonPropertyName("is_settled")]
    public bool IsSettled { get; init; }

    [JsonPropertyName("bill_balanced")]
    public bool BillBalanced { get; init; }

    [JsonPropertyName("is_bill")]
    public bool IsBill { get; init; }

    [JsonPropertyName("merchant_order_id")]
    public string? MerchantOrderId { get; init; }

    [JsonPropertyName("data.message")]
    public string? DataMessage { get; init; }

    [JsonPropertyName("acq_response_code")]
    public string? AcqResponseCode { get; init; }

    [JsonPropertyName("discount_details")]
    [field: AllowNull, MaybeNull]
    public object[] DiscountDetails
    {
        get => field ?? [];
        init => field = value ?? [];
    } = [];

    [JsonPropertyName("txn_response_code")]
    public string? TxnResponseCode { get; init; }

    /// <summary>
    /// Parses a Paymob GET callback query string (with or without a leading <c>?</c>) into a
    /// <see cref="CashInCallbackQueryParameters"/> instance.
    /// </summary>
    public static bool TryParseQuery(string? queryString, [NotNullWhen(true)] out CashInCallbackQueryParameters? result)
    {
        if (string.IsNullOrWhiteSpace(queryString))
        {
            result = null;
            return false;
        }

        var trimmed = queryString.TrimStart('?');

        if (trimmed.Length == 0)
        {
            result = null;
            return false;
        }

        var pairs = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var segment in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = segment.IndexOf('=', StringComparison.Ordinal);

            if (separatorIndex < 0)
            {
                pairs[WebUtility.UrlDecode(segment)] = string.Empty;
            }
            else
            {
                var key = WebUtility.UrlDecode(segment[..separatorIndex]);
                var value = WebUtility.UrlDecode(segment[(separatorIndex + 1)..]);
                pairs[key] = value;
            }
        }

        return TryFromQuery(pairs, out result);
    }

    /// <summary>
    /// Binds a Paymob GET callback from query key/value pairs using Paymob's exact snake_case and dotted keys.
    /// </summary>
    public static bool TryFromQuery(
        IEnumerable<KeyValuePair<string, string?>>? queryParameters,
        [NotNullWhen(true)] out CashInCallbackQueryParameters? result
    )
    {
        if (queryParameters is null)
        {
            result = null;
            return false;
        }

        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in queryParameters)
        {
            if (key is not null)
            {
                map[key] = value;
            }
        }

        if (
            !_TryGetRequiredString(map, "hmac", allowEmpty: false, out var hmac)
            || !_TryGetRequiredLong(map, "id", out var id)
            || !_TryGetRequiredBool(map, "pending", out var pending)
            || !_TryGetRequiredLong(map, "amount_cents", out var amountCents)
            || !_TryGetRequiredBool(map, "success", out var success)
            || !_TryGetRequiredBool(map, "is_auth", out var isAuth)
            || !_TryGetRequiredBool(map, "is_capture", out var isCapture)
            || !_TryGetRequiredBool(map, "is_standalone_payment", out var isStandalonePayment)
            || !_TryGetRequiredBool(map, "is_voided", out var isVoided)
            || !_TryGetRequiredBool(map, "is_refunded", out var isRefunded)
            || !_TryGetRequiredBool(map, "is_3d_secure", out var is3DSecure)
            || !_TryGetRequiredLong(map, "integration_id", out var integrationId)
            || !_TryGetRequiredBool(map, "has_parent_transaction", out var hasParentTransaction)
            || !_TryGetRequiredLong(map, "order", out var orderId)
            || !_TryGetRequiredString(map, "created_at", allowEmpty: false, out var createdAt)
            || !_TryGetRequiredString(map, "currency", allowEmpty: false, out var currency)
            || !_TryGetRequiredBool(map, "error_occured", out var errorOccurred)
            || !_TryGetRequiredLong(map, "owner", out var owner)
            || !_TryGetRequiredString(map, "source_data.type", allowEmpty: true, out var sourceDataType)
            || !_TryGetRequiredString(map, "source_data.pan", allowEmpty: true, out var sourceDataPan)
            || !_TryGetRequiredString(map, "source_data.sub_type", allowEmpty: true, out var sourceDataSubType)
            || !_TryGetOptionalLong(map, "profile_id", out var profileId)
            || !_TryGetOptionalLong(map, "merchant_commission", out var merchantCommission)
            || !_TryGetOptionalLong(map, "accept_fees", out var acceptFees)
            || !_TryGetOptionalBool(map, "is_void", out var isVoid)
            || !_TryGetOptionalBool(map, "is_refund", out var isRefund)
            || !_TryGetOptionalLong(map, "refunded_amount_cents", out var refundedAmountCents)
            || !_TryGetOptionalLong(map, "captured_amount", out var capturedAmount)
            || !_TryGetOptionalUpdatedAt(map, "updated_at", out var updatedAt)
            || !_TryGetOptionalBool(map, "is_settled", out var isSettled)
            || !_TryGetOptionalBool(map, "bill_balanced", out var billBalanced)
            || !_TryGetOptionalBool(map, "is_bill", out var isBill)
            || !_TryGetOptionalDiscountDetails(map, "discount_details", out var discountDetails)
        )
        {
            result = null;
            return false;
        }

        map.TryGetValue("merchant_order_id", out var merchantOrderId);
        map.TryGetValue("data.message", out var dataMessage);
        map.TryGetValue("acq_response_code", out var acqResponseCode);
        map.TryGetValue("txn_response_code", out var txnResponseCode);

        result = new CashInCallbackQueryParameters
        {
            Hmac = hmac,
            Id = id,
            Pending = pending,
            AmountCents = amountCents,
            Success = success,
            IsAuth = isAuth,
            IsCapture = isCapture,
            IsStandalonePayment = isStandalonePayment,
            IsVoided = isVoided,
            IsRefunded = isRefunded,
            Is3DSecure = is3DSecure,
            IntegrationId = integrationId,
            HasParentTransaction = hasParentTransaction,
            OrderId = orderId,
            CreatedAt = createdAt,
            Currency = currency,
            ErrorOccurred = errorOccurred,
            Owner = owner,
            SourceDataType = sourceDataType,
            SourceDataPan = sourceDataPan,
            SourceDataSubType = sourceDataSubType,
            ProfileId = profileId,
            MerchantCommission = merchantCommission,
            AcceptFees = acceptFees,
            IsVoid = isVoid,
            IsRefund = isRefund,
            RefundedAmountCents = refundedAmountCents,
            CapturedAmount = capturedAmount,
            UpdatedAt = updatedAt,
            IsSettled = isSettled,
            BillBalanced = billBalanced,
            IsBill = isBill,
            MerchantOrderId = merchantOrderId,
            DataMessage = dataMessage,
            AcqResponseCode = acqResponseCode,
            DiscountDetails = discountDetails,
            TxnResponseCode = txnResponseCode,
        };

        return true;
    }

    private static bool _TryGetRequiredString(
        Dictionary<string, string?> map,
        string key,
        bool allowEmpty,
        out string value
    )
    {
        if (map.TryGetValue(key, out var raw) && raw is not null && (allowEmpty || raw.Length > 0))
        {
            value = raw;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool _TryGetRequiredLong(Dictionary<string, string?> map, string key, out long value)
    {
        if (
            map.TryGetValue(key, out var raw)
            && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
        )
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool _TryGetOptionalLong(Dictionary<string, string?> map, string key, out long value)
    {
        if (!map.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            value = 0;
            return true;
        }

        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool _TryGetRequiredBool(Dictionary<string, string?> map, string key, out bool value)
    {
        if (map.TryGetValue(key, out var raw) && bool.TryParse(raw, out value))
        {
            return true;
        }

        value = false;
        return false;
    }

    private static bool _TryGetOptionalBool(Dictionary<string, string?> map, string key, out bool value)
    {
        if (!map.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            value = false;
            return true;
        }

        return bool.TryParse(raw, out value);
    }

    private static bool _TryGetOptionalUpdatedAt(Dictionary<string, string?> map, string key, out DateTimeOffset value)
    {
        if (!map.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            value = default;
            return true;
        }

        return AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter.TryParse(raw, out value);
    }

    private static bool _TryGetOptionalDiscountDetails(Dictionary<string, string?> map, string key, out object[] value)
    {
        if (!map.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            value = [];
            return true;
        }

        try
        {
            value = JsonSerializer.Deserialize<object[]>(raw, CashInJsonOptions.JsonOptions) ?? [];
            return true;
        }
        catch (JsonException)
        {
            value = [];
            return false;
        }
    }

    /// <summary>
    /// Produces the HMAC input string for these query parameters by concatenating the required
    /// fields in Paymob's defined order.
    /// </summary>
    /// <remarks>
    /// This string is passed to the HMAC-SHA512 function along with the configured HMAC secret.
    /// Prefer <c>IPaymobCashInBroker.Validate(CashInCallbackQueryParameters)</c> over calling
    /// this method directly.
    /// </remarks>
    public string ToConcatenatedString()
    {
        static string toString(bool value)
        {
            return value ? "true" : "false";
        }

        return AmountCents.ToString(CultureInfo.InvariantCulture)
            + CreatedAt
            + Currency
            + toString(ErrorOccurred)
            + toString(HasParentTransaction)
            + Id.ToString(CultureInfo.InvariantCulture)
            + IntegrationId.ToString(CultureInfo.InvariantCulture)
            + toString(Is3DSecure)
            + toString(IsAuth)
            + toString(IsCapture)
            + toString(IsRefunded)
            + toString(IsStandalonePayment)
            + toString(IsVoided)
            + OrderId.ToString(CultureInfo.InvariantCulture)
            + Owner.ToString(CultureInfo.InvariantCulture)
            + toString(Pending)
            + SourceDataPan?.ToLowerInvariant()
            + SourceDataSubType
            + SourceDataType?.ToLowerInvariant()
            + toString(Success);
    }

    /// <summary>
    /// Parses <c>CreatedAt</c> into a <see cref="DateTimeOffset"/>, applying the Egypt/Cairo UTC+2
    /// offset when the raw string carries no timezone information.
    /// </summary>
    public DateTimeOffset CreatedAtDateTimeOffset()
    {
        var dateTime = DateTime.Parse(CreatedAt, CultureInfo.InvariantCulture);

        // If not have time zone offset, consider it cairo time.
        return dateTime.Kind is DateTimeKind.Unspecified
            ? new DateTimeOffset(
                dateTime,
                AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter.EgyptTimeZone.GetUtcOffset(dateTime)
            )
            : DateTimeOffset.Parse(CreatedAt, CultureInfo.InvariantCulture);
    }

    /// <summary>Returns <see langword="true"/> when the payment method was a credit or debit card.</summary>
    public bool IsCard()
    {
        return string.Equals(SourceDataType, "card", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns <see langword="true"/> when the payment method was a mobile wallet.</summary>
    public bool IsWallet()
    {
        return string.Equals(SourceDataType, "wallet", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns <see langword="true"/> when the payment method was cash collection by courier.</summary>
    public bool IsCashCollection()
    {
        return string.Equals(SourceDataType, "cash_present", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns <see langword="true"/> when the payment was made at an Aman kiosk.</summary>
    public bool IsAcceptKiosk()
    {
        return string.Equals(SourceDataType, "aggregator", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns <see langword="true"/> when the failure reason is insufficient funds on the customer's card.</summary>
    public bool IsInsufficientFundError()
    {
        return string.Equals(TxnResponseCode, "INSUFFICIENT_FUNDS", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns <see langword="true"/> when the failure reason is a card authentication failure.</summary>
    public bool IsAuthenticationFailedError()
    {
        return string.Equals(TxnResponseCode, "AUTHENTICATION_FAILED", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when the issuing bank declined the transaction (generic decline).
    /// </summary>
    public bool IsDeclinedError()
    {
        // "data.message": may be "Do not honour", or "Invalid card number", ...
        return string.Equals(TxnResponseCode, "DECLINED", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when Paymob's fraud management system rejected the transaction
    /// because it did not pass risk checks.
    /// </summary>
    public bool IsRiskChecksError()
    {
        return TxnResponseCode is "11"
            && DataMessage?.Contains("transaction did not pass risk checks", StringComparison.OrdinalIgnoreCase)
                == true;
    }

    /// <summary>
    /// Returns normalised card information when the payment method was a card, or
    /// <see langword="null"/> for non-card channels.
    /// </summary>
    public CashInCardInfo? Card()
    {
        if (!IsCard())
        {
            return null;
        }

        var type = SourceDataSubType?.ToUpperInvariant() switch
        {
            "MASTERCARD" => "MasterCard",
            "VISA" => "Visa",
            null => null,
            _ => SourceDataSubType.ToSentence(),
        };

        return new(SourceDataPan, type, Bank: null);
    }
}
