// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Payments.Paymob.Resources;

/// <summary>
/// Provides structured <c>ErrorDescriptor</c> instances for Paymob CashIn and CashOut failures,
/// mapping provider-specific error conditions to localised, code-tagged descriptors used in
/// service-layer responses and problem-details payloads.
/// </summary>
public static class PaymobMessageDescriptor
{
    public static class General
    {
        public static ErrorDescriptor NoVodafoneCash() => CashInErrors.Cash.NoVodafoneCash();

        public static ErrorDescriptor NoEtisalatCash() => CashInErrors.Cash.NoEtisalatCash();

        public static ErrorDescriptor InvalidVodafoneNumber() => CashInErrors.Cash.InvalidVodafoneNumber();

        public static ErrorDescriptor InvalidEtisalatNumber() => CashInErrors.Cash.InvalidEtisalatNumber();

        public static ErrorDescriptor InvalidOrangeNumber() => CashInErrors.Cash.InvalidOrangeNumber();

        public static ErrorDescriptor NotValidWalletPhoneNumber() => CashInErrors.Cash.InvalidWalletPhoneNumber();
    }

    public static class CashIn
    {
        public static ErrorDescriptor ProviderConnectionFailed() => CashInErrors.CashIn.ProviderConnectionFailed();

        public static ErrorDescriptor Declined() => CashInErrors.CashIn.Declined();

        public static ErrorDescriptor OutcomeUnknown() => CashInErrors.CashIn.OutcomeUnknown();
    }

    public static class CashOut
    {
        public static ErrorDescriptor ProviderConnectionFailed() => CashInErrors.CashOut.ProviderConnectionFailed();

        public static ErrorDescriptor ProviderIsDown() => CashInErrors.CashOut.ProviderDown();

        public static ErrorDescriptor InsufficientFunds() => CashInErrors.CashOut.InsufficientFunds();

        public static ErrorDescriptor InvalidRequest() => CashInErrors.CashOut.InvalidRequest();

        public static ErrorDescriptor OutcomeUnknown() => CashInErrors.CashOut.OutcomeUnknown();
    }
}
