// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Payments.Paymob.CashOut;

/// <summary>
/// Aman kiosk-specific details returned inside a CashOut disbursement response when the
/// issuer is <c>aman</c> (Accept channel).
/// </summary>
public sealed record CashOutDisburseResponseAmanCashingDetails
{
    /// <summary>
    /// The billing reference number the recipient presents at an Aman outlet to collect the cash.
    /// <see langword="null"/> when not yet assigned.
    /// </summary>
    [JsonPropertyName("bill_reference")]
    public long? BillingReference { get; init; }

    /// <summary>
    /// Indicates whether the recipient has already collected the cash at the kiosk.
    /// </summary>
    [JsonPropertyName("is_paid")]
    public bool IsPaid { get; init; }

    // set (not init): [JsonExtensionData] cannot bind through init-only metadata and fails deserialization
    [JsonExtensionData]
    public IDictionary<string, object?>? ExtensionData { get; set; }

    // Redact the cash pickup billing reference and extension payload so formatting cannot expose them.
    public override string ToString()
    {
        return $"{nameof(CashOutDisburseResponseAmanCashingDetails)} {{ BillingReference = [redacted], IsPaid = {IsPaid} }}";
    }
}
