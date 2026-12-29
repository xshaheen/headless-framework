// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Payments.Paymob.CashOut;

/// <summary>Parameters for a CashOut disbursement to an Etisalat Cash mobile wallet.</summary>
/// <param name="Amount">The amount to disburse in Egyptian Pounds (EGP). Must be positive.</param>
/// <param name="PhoneNumber">The recipient's Etisalat Cash phone number.</param>
public sealed record EtisalatCashOutRequest(decimal Amount, string PhoneNumber)
{
    // Redact recipient phone number so formatting the request cannot leak PII.
    public override string ToString()
    {
        return $"{nameof(EtisalatCashOutRequest)} {{ Amount = {Amount}, PhoneNumber = [redacted] }}";
    }
}
