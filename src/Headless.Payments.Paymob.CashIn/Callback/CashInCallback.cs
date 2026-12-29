// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Payments.Paymob.CashIn.Internal;

namespace Headless.Payments.Paymob.CashIn;

/// <summary>
/// Represents the top-level envelope of a Paymob Accept webhook callback body.
/// </summary>
/// <remarks>
/// Paymob posts two callback shapes to the same endpoint, distinguished by <c>Type</c>.
/// Use <see cref="TryGetTransaction"/> when <c>Type</c> is <c>CashInCallbackTypes.Transaction</c>,
/// or <see cref="TryGetToken"/> when it is <c>CashInCallbackTypes.Token</c>, then verify authenticity
/// with <c>IPaymobCashInBroker.Validate</c> before processing.
/// </remarks>
public sealed class CashInCallback
{
    /// <summary>
    /// The callback type discriminator. See <c>CashInCallbackTypes</c> for known values
    /// (<c>TRANSACTION</c> or <c>TOKEN</c>).
    /// </summary>
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    /// <summary>
    /// The callback payload. Use <see cref="TryGetTransaction"/> or <see cref="TryGetToken"/>
    /// to unwrap it with the package's serializer options.
    /// </summary>
    [JsonPropertyName("obj")]
    public object? Obj { get; init; }

    [JsonExtensionData]
    public IDictionary<string, object?>? ExtensionData { get; set; }

    /// <summary>
    /// Unwraps <see cref="Obj"/> as a <see cref="CashInCallbackTransaction"/> when <see cref="Type"/>
    /// is <see cref="CashInCallbackTypes.Transaction"/>.
    /// </summary>
    public bool TryGetTransaction([NotNullWhen(true)] out CashInCallbackTransaction? transaction)
    {
        if (!string.Equals(Type, CashInCallbackTypes.Transaction, StringComparison.OrdinalIgnoreCase))
        {
            transaction = null;
            return false;
        }

        if (Obj is CashInCallbackTransaction typed)
        {
            transaction = typed;
            return true;
        }

        if (Obj is JsonElement { ValueKind: JsonValueKind.Object } element)
        {
            try
            {
                transaction = element.Deserialize<CashInCallbackTransaction>(CashInJsonOptions.JsonOptions);
                return transaction is not null;
            }
            catch (JsonException)
            {
                transaction = null;
                return false;
            }
        }

        transaction = null;
        return false;
    }

    /// <summary>
    /// Unwraps <see cref="Obj"/> as a <see cref="CashInCallbackToken"/> when <see cref="Type"/>
    /// is <see cref="CashInCallbackTypes.Token"/>.
    /// </summary>
    public bool TryGetToken([NotNullWhen(true)] out CashInCallbackToken? token)
    {
        if (!string.Equals(Type, CashInCallbackTypes.Token, StringComparison.OrdinalIgnoreCase))
        {
            token = null;
            return false;
        }

        if (Obj is CashInCallbackToken typed)
        {
            token = typed;
            return true;
        }

        if (Obj is JsonElement { ValueKind: JsonValueKind.Object } element)
        {
            try
            {
                token = element.Deserialize<CashInCallbackToken>(CashInJsonOptions.JsonOptions);
                return token is not null;
            }
            catch (JsonException)
            {
                token = null;
                return false;
            }
        }

        token = null;
        return false;
    }
}
