// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Payments.Paymob.CashIn;

/// <summary>
/// Default <see cref="IPaymobCashInFeesCalculator"/> implementation using Paymob Accept's fee structure.
/// Construct directly with custom parameters when the merchant's negotiated rates differ from the defaults
/// (6 EGP fixed fee, 2.5% percentage fee, 14% VAT on the fee).
/// </summary>
public sealed class PaymobCashInFeesCalculator : IPaymobCashInFeesCalculator
{
    private const MidpointRounding _Mode = MidpointRounding.ToPositiveInfinity;
    private readonly decimal _fixedFeesPerTransaction;
    private readonly decimal _percentageFeesPerTransaction;
    private readonly decimal _vatPercentOnFees;

    /// <summary>Creates a fees calculator with the merchant's Paymob rates.</summary>
    /// <param name="fixedFeesPerTransaction">Fixed fee per transaction in EGP. Must be non-negative.</param>
    /// <param name="percentageFeesPerTransaction">Percentage fee as a fraction (e.g. <c>0.025</c> for 2.5%). Must be non-negative and keep effective fee rate below 100%.</param>
    /// <param name="vatPercentOnFees">VAT rate on fees as a fraction (e.g. <c>0.14</c> for 14%). Must be non-negative.</param>
    /// <exception cref="ArgumentOutOfRangeException">Any rate is negative or <c>percentageFeesPerTransaction * (1 + vatPercentOnFees) &gt;= 1</c>.</exception>
    public PaymobCashInFeesCalculator(
        decimal fixedFeesPerTransaction = 6,
        decimal percentageFeesPerTransaction = 0.025m,
        decimal vatPercentOnFees = 0.14m
    )
    {
        Argument.IsPositiveOrZero(fixedFeesPerTransaction);
        Argument.IsPositiveOrZero(percentageFeesPerTransaction);
        Argument.IsPositiveOrZero(vatPercentOnFees);

        if (vatPercentOnFees >= decimal.MaxValue - 1m)
        {
            throw new ArgumentOutOfRangeException(
                nameof(vatPercentOnFees),
                vatPercentOnFees,
                "VAT rate on fees must be less than decimal.MaxValue - 1."
            );
        }

        if (
            percentageFeesPerTransaction >= 1m
            || (percentageFeesPerTransaction > 0m && percentageFeesPerTransaction * (1m + vatPercentOnFees) >= 1m)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(percentageFeesPerTransaction),
                percentageFeesPerTransaction,
                "Effective percentage fee including VAT (percentageFeesPerTransaction * (1 + vatPercentOnFees)) must be less than 1."
            );
        }

        _fixedFeesPerTransaction = fixedFeesPerTransaction;
        _percentageFeesPerTransaction = percentageFeesPerTransaction;
        _vatPercentOnFees = vatPercentOnFees;
    }

    public decimal CalculateDeductFees(decimal amount)
    {
        var (fees, tax) = CalculateDeductFeesAndTax(amount);

        return fees + tax;
    }

    public (decimal Fees, decimal Tax) CalculateDeductFeesAndTax(decimal amount)
    {
        Argument.IsPositive(amount);

        var fees = decimal.Round((amount * _percentageFeesPerTransaction) + _fixedFeesPerTransaction, 2, _Mode);

        var tax = decimal.Round(fees * _vatPercentOnFees, 2, _Mode);

        return (fees, tax);
    }

    public decimal AddFeesForNet(decimal net)
    {
        Argument.IsPositive(net);

        var vatScaler = 1m + _vatPercentOnFees;
        var vatFixedFees = _fixedFeesPerTransaction * vatScaler;
        var vatPercentageFees = _percentageFeesPerTransaction * vatScaler;

        var amount = decimal.Round((net + vatFixedFees) / (1 - vatPercentageFees), 2, _Mode);

        return Math.Ceiling(amount + 0.01m);
    }

    public decimal CalcFeesForNet(decimal net)
    {
        return AddFeesForNet(net) - net;
    }
}

/// <summary>
/// Calculates Paymob Accept payment-gateway fees for a given transaction amount.
/// </summary>
/// <remarks>
/// All calculations apply ceiling rounding at two decimal places. The default fee structure
/// used by <c>PaymobCashInFeesCalculator</c> is: fixed fee of 6 EGP, 2.5% percentage fee,
/// and 14% VAT on the total fee. Instantiate <c>PaymobCashInFeesCalculator</c> directly
/// with custom parameters when the merchant's negotiated rates differ.
/// </remarks>
public interface IPaymobCashInFeesCalculator
{
    /// <summary>Calculate the fess that the payment gateway will deduct from the <paramref name="amount"/>.</summary>
    /// <returns>Fees and tax on that fees.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> cannot be zero or negative.</exception>
    decimal CalculateDeductFees(decimal amount);

    /// <summary>Calculate the fess that the payment gateway will deduct from the <paramref name="amount"/>.</summary>
    /// <returns>Fees and tax on that fees.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> cannot be zero or negative.</exception>
    (decimal Fees, decimal Tax) CalculateDeductFeesAndTax(decimal amount);

    /// <summary>Add the payment getaway fees to the <paramref name="net"/>. The value may have an extra + 1.</summary>
    /// <returns>Amount + Fees</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="net"/> cannot be zero or negative.</exception>
    /// <remarks>
    /// This is based on inverse of the Net function.
    /// net(amount) = amount - totalFees
    ///             = amount - (ceilingRound(amount * percentageFees, 2) * vatScaler) - ceilingRound((fixedFees * vatScaler), 2)
    ///             = amount - (ceilingRound(amount * percentageFees, 2) * vatScaler) - (fixedFees * vatScaler)
    ///             ~ amount * (1 - (vatScaler * percentageFees)) - (fixedFees * vatScaler)
    /// amount(net) ~ (Net + (fixedFees * vatScaler)) / (1 - (vatScaler * percentageFees))
    /// </remarks>
    decimal AddFeesForNet(decimal net);

    /// <summary>Calculate the payment getaway fees to get net <paramref name="net"/>.</summary>
    /// <returns>Payment fees to add to the <paramref name="net"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="net"/> cannot be zero or negative.</exception>
    decimal CalcFeesForNet(decimal net);
}
