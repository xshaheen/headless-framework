// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Payments.Paymob.CashIn;

public sealed class CashInPaymentKeyRequest
{
    public CashInPaymentKeyRequest(
        long integrationId,
        long orderId,
        CashInBillingData billingData,
        long amountCents,
        string currency = "EGP",
        bool lockOrderWhenPaid = true,
        TimeSpan? expiration = null
    )
    {
        if (expiration is { } lifetime)
        {
            const string message = "The expiration must be a positive whole number of seconds that fits an Int32.";
            Argument.IsPositive(lifetime, message, nameof(expiration));
            Argument.IsZero(lifetime.Ticks % TimeSpan.TicksPerSecond, message, nameof(expiration));
            Argument.IsLessThanOrEqualTo(lifetime.TotalSeconds, int.MaxValue, message, nameof(expiration));
        }

        Argument.IsPositive(integrationId);
        Argument.IsPositive(orderId);
        Argument.IsNotNull(billingData);
        Argument.IsPositive(amountCents);
        Argument.IsNotNullOrEmpty(currency);

        IntegrationId = integrationId;
        OrderId = orderId;
        AmountCents = amountCents;
        Currency = currency;
        Expiration = expiration;
        LockOrderWhenPaid = lockOrderWhenPaid;
        BillingData = billingData;
    }

    public long IntegrationId { get; }

    public long OrderId { get; }

    /// <summary>The amount in the smallest currency unit (integer cents), e.g. <c>10000</c> for 100.00 EGP.</summary>
    public long AmountCents { get; }

    public string Currency { get; }

    /// <summary>
    /// How long the payment key stays valid, in whole seconds because Paymob takes whole seconds. When
    /// <see langword="null"/>, the key uses <see cref="PaymobCashInOptions.PaymentKeyLifetime"/>.
    /// </summary>
    public TimeSpan? Expiration { get; }

    public bool LockOrderWhenPaid { get; }

    public CashInBillingData BillingData { get; }
}
