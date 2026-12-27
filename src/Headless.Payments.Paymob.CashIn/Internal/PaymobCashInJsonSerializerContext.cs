// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;

namespace Headless.Payments.Paymob.CashIn.Internal;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
// No context-wide converters: CashInJsonOptions builds its own options over this resolver, so they
// would apply only to this context's Default.Options, which the broker never uses. The amount and
// Egypt-time converters are attached to the properties that need them.
// Auth
[JsonSerializable(typeof(CashInAuthenticationTokenRequest))]
[JsonSerializable(typeof(CashInAuthenticationTokenResponse))]
// Callback
[JsonSerializable(typeof(CashInCallback))]
[JsonSerializable(typeof(CashInCallbackQueryParameters))]
[JsonSerializable(typeof(CashInCallbackToken))]
[JsonSerializable(typeof(CashInCallbackTransaction))]
[JsonSerializable(typeof(CashInCallbackTransactionData))]
[JsonSerializable(typeof(CashInCallbackTransactionDataAcquirer))]
[JsonSerializable(typeof(CashInCallbackTransactionDataMigsOrder))]
[JsonSerializable(typeof(CashInCallbackTransactionDataMigsTransaction))]
[JsonSerializable(typeof(CashInCallbackTransactionOrder))]
[JsonSerializable(typeof(CashInCallbackTransactionOrderCollector))]
[JsonSerializable(typeof(CashInCallbackTransactionOrderShippingDetails))]
[JsonSerializable(typeof(CashInCallbackTransactionSourceData))]
[JsonSerializable(typeof(CashInCardInfo))]
[JsonSerializable(typeof(TransactionProcessedCallbackResponse))]
[JsonSerializable(typeof(TransactionProcessedCallbackResponseObj))]
// Intentions
[JsonSerializable(typeof(CashInCreateIntentionRequest))]
[JsonSerializable(typeof(CashInCreateIntentionRequestBillingData))]
[JsonSerializable(typeof(CashInCreateIntentionRequestItem))]
[JsonSerializable(typeof(CashInCreateIntentionResponse))]
[JsonSerializable(typeof(CashInCreateIntentionResponseBillingData))]
[JsonSerializable(typeof(CashInCreateIntentionResponseCreationExtras))]
[JsonSerializable(typeof(CashInCreateIntentionResponseExtras))]
[JsonSerializable(typeof(CashInCreateIntentionResponseIntentionDetail))]
[JsonSerializable(typeof(CashInCreateIntentionResponseItem))]
[JsonSerializable(typeof(CashInCreateIntentionResponsePaymentKey))]
[JsonSerializable(typeof(CashInCreateIntentionResponsePaymentMethod))]
// Merchant
[JsonSerializable(typeof(CashInProfile))]
[JsonSerializable(typeof(CashInProfileUser))]
// Orders
[JsonSerializable(typeof(CashInCreateOrderInternalRequest))]
[JsonSerializable(typeof(CashInCreateOrderRequest))]
[JsonSerializable(typeof(CashInCreateOrderRequestOrderItem))]
[JsonSerializable(typeof(CashInCreateOrderRequestShippingData))]
[JsonSerializable(typeof(CashInCreateOrderRequestShippingDetails))]
[JsonSerializable(typeof(CashInCreateOrderResponse))]
[JsonSerializable(typeof(CashInOrder))]
[JsonSerializable(typeof(CashInOrderItem))]
[JsonSerializable(typeof(CashInOrderMerchant))]
[JsonSerializable(typeof(CashInOrderShippingData))]
[JsonSerializable(typeof(CashInOrderShippingDetails))]
[JsonSerializable(typeof(CashInOrdersPage))]
[JsonSerializable(typeof(CashInOrdersPageRequest))]
// Payment
[JsonSerializable(typeof(CashInBillingData))]
[JsonSerializable(typeof(CashInCashCollectionPayResponse))]
[JsonSerializable(typeof(CashInKioskPayData))]
[JsonSerializable(typeof(CashInKioskPayResponse))]
[JsonSerializable(typeof(CashInKioskPaySourceData))]
[JsonSerializable(typeof(CashInPaymentKeyInternalRequest))]
[JsonSerializable(typeof(CashInPaymentKeyRequest))]
[JsonSerializable(typeof(CashInPaymentKeyResponse))]
[JsonSerializable(typeof(CashInPayPaymentKeyClaims))]
[JsonSerializable(typeof(CashInPayPaymentKeyClaimsBillingData))]
[JsonSerializable(typeof(CashInPayRequest))]
[JsonSerializable(typeof(CashInSavedTokenPayResponse))]
[JsonSerializable(typeof(CashInSource))]
[JsonSerializable(typeof(CashInWalletData))]
[JsonSerializable(typeof(CashInWalletPayResponse))]
[JsonSerializable(typeof(CashInWalletPaySourceData))]
// Refunds
[JsonSerializable(typeof(CashInRefundRequest))]
[JsonSerializable(typeof(CashInVoidRefundRequest))]
// Transactions
[JsonSerializable(typeof(CashInTransaction))]
[JsonSerializable(typeof(CashInTransactionBillingData))]
[JsonSerializable(typeof(CashInTransactionData))]
[JsonSerializable(typeof(CashInTransactionSourceData))]
[JsonSerializable(typeof(CashInTransactionsPage))]
[JsonSerializable(typeof(CashInTransactionsPageRequest))]
// object/JsonElement metadata is required for [JsonExtensionData] values; common scalar, collection,
// and JsonNode types are registered so CashInCreateIntentionRequest.Extras and query discount_details
// serialize/deserialize cleanly even under Native AOT.
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonValue))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(TimeOnly))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(long[]))]
[JsonSerializable(typeof(decimal[]))]
[JsonSerializable(typeof(double[]))]
[JsonSerializable(typeof(bool[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<int>))]
[JsonSerializable(typeof(List<long>))]
[JsonSerializable(typeof(List<object?>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, string?>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
internal sealed partial class PaymobCashInJsonSerializerContext : JsonSerializerContext;
