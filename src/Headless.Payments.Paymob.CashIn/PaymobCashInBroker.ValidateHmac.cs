// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;

namespace Headless.Payments.Paymob.CashIn;

internal partial class PaymobCashInBroker
{
    public bool Validate(CashInCallbackQueryParameters queryParameters)
    {
        return queryParameters is not null && Validate(queryParameters.ToConcatenatedString(), queryParameters.Hmac);
    }

    public bool Validate(CashInCallbackTransaction transaction, string hmac)
    {
        return transaction?.Order is not null && Validate(transaction.ToConcatenatedString(), hmac);
    }

    public bool Validate(CashInCallbackToken token, string hmac)
    {
        return token is not null && Validate(token.ToConcatenatedString(), hmac);
    }

    public bool Validate(string concatenatedString, string hmac)
    {
        if (string.IsNullOrEmpty(concatenatedString) || string.IsNullOrEmpty(hmac))
        {
            return false;
        }

        var keyBytes = Encoding.UTF8.GetBytes(Options.Hmac);
        var textBytes = Encoding.UTF8.GetBytes(concatenatedString);
        var hashBytes = HMACSHA512.HashData(keyBytes, textBytes);
        var computedHmac = Convert.ToHexStringLower(hashBytes);

        var computedBytes = Encoding.UTF8.GetBytes(computedHmac);
        var providedBytes = Encoding.UTF8.GetBytes(hmac);

        return CryptographicOperations.FixedTimeEquals(computedBytes, providedBytes);
    }
}
