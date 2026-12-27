// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Payments.Paymob.CashIn.Internal;

namespace Headless.Payments.Paymob.CashIn;

public sealed class CashInOrderMerchant
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("created_at")]
    [JsonConverter(typeof(AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter))]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("company_name")]
    [field: AllowNull, MaybeNull]
    public string CompanyName
    {
        get => field ?? string.Empty;
        init => field = value ?? string.Empty;
    } = string.Empty;

    [JsonPropertyName("state")]
    [field: AllowNull, MaybeNull]
    public string State
    {
        get => field ?? string.Empty;
        init => field = value ?? string.Empty;
    } = string.Empty;

    [JsonPropertyName("country")]
    [field: AllowNull, MaybeNull]
    public string Country
    {
        get => field ?? string.Empty;
        init => field = value ?? string.Empty;
    } = string.Empty;

    [JsonPropertyName("city")]
    [field: AllowNull, MaybeNull]
    public string City
    {
        get => field ?? string.Empty;
        init => field = value ?? string.Empty;
    } = string.Empty;

    [JsonPropertyName("postal_code")]
    [field: AllowNull, MaybeNull]
    public string PostalCode
    {
        get => field ?? string.Empty;
        init => field = value ?? string.Empty;
    } = string.Empty;

    [JsonPropertyName("street")]
    [field: AllowNull, MaybeNull]
    public string Street
    {
        get => field ?? string.Empty;
        init => field = value ?? string.Empty;
    } = string.Empty;

    [JsonPropertyName("phones")]
    [field: AllowNull, MaybeNull]
    public IReadOnlyList<string> Phones
    {
        get => field ?? [];
        init;
    }

    [JsonPropertyName("company_emails")]
    [field: AllowNull, MaybeNull]
    public IReadOnlyList<string> CompanyEmails
    {
        get => field ?? [];
        init;
    }

    [JsonExtensionData]
    public IDictionary<string, object?>? ExtensionData { get; set; }
}
