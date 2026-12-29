// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Encodings.Web;
using System.Text.Json.Serialization.Metadata;

namespace Headless.Payments.Paymob.CashIn.Internal;

internal static class CashInJsonOptions
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = _CreateTypeInfoResolver(),
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
    };

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code",
        Justification = "The reflection fallback is attached only when JsonSerializer.IsReflectionEnabledByDefault is true, so caller-defined values in CashInCreateIntentionRequest.Extras serialize on reflection-enabled hosts while AOT uses PaymobCashInJsonSerializerContext alone."
    )]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.",
        Justification = "The reflection fallback is attached only when JsonSerializer.IsReflectionEnabledByDefault is true, so Native AOT trims this branch and uses PaymobCashInJsonSerializerContext alone."
    )]
    private static IJsonTypeInfoResolver _CreateTypeInfoResolver()
    {
        return JsonSerializer.IsReflectionEnabledByDefault
            ? JsonTypeInfoResolver.Combine(PaymobCashInJsonSerializerContext.Default, new DefaultJsonTypeInfoResolver())
            : PaymobCashInJsonSerializerContext.Default;
    }
}
