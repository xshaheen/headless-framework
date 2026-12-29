// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Payments.Paymob.CashIn;

public sealed class CashInTransactionsPage
{
    [JsonPropertyName("count")]
    public int Count { get; init; }

    [JsonPropertyName("next")]
    public string? Next { get; init; }

    [JsonPropertyName("previous")]
    public string? Previous { get; init; }

    [JsonPropertyName("results")]
    [field: AllowNull, MaybeNull]
    public IReadOnlyCollection<CashInTransaction> Results
    {
        get => field ?? [];
        init;
    }

    [JsonExtensionData]
    public IDictionary<string, object?>? ExtensionData { get; set; }

    public bool HasPrevious()
    {
        return !string.IsNullOrWhiteSpace(Previous);
    }

    public bool HasNext()
    {
        return !string.IsNullOrWhiteSpace(Next);
    }
}
