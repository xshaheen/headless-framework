// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Payments.Paymob.CashIn.Internal;

namespace Headless.Payments.Paymob.CashIn;

public sealed class CashInTransactionBillingData
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("first_name")]
    public required string FirstName { get; init; }

    [JsonPropertyName("last_name")]
    public required string LastName { get; init; }

    [JsonPropertyName("email")]
    [field: AllowNull, MaybeNull]
    public string Email
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("phone_number")]
    [field: AllowNull, MaybeNull]
    public string PhoneNumber
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("street")]
    [field: AllowNull, MaybeNull]
    public string Street
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("building")]
    [field: AllowNull, MaybeNull]
    public string Building
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("floor")]
    [field: AllowNull, MaybeNull]
    public string Floor
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("apartment")]
    [field: AllowNull, MaybeNull]
    public string Apartment
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("city")]
    [field: AllowNull, MaybeNull]
    public string City
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("state")]
    [field: AllowNull, MaybeNull]
    public string State
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("country")]
    [field: AllowNull, MaybeNull]
    public string Country
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("postal_code")]
    [field: AllowNull, MaybeNull]
    public string PostalCode
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("ip_address")]
    [field: AllowNull, MaybeNull]
    public string IpAddress
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("transaction_id")]
    public long TransactionId { get; init; }

    [JsonPropertyName("created_at")]
    [JsonConverter(typeof(AddEgyptZoneOffsetToUnspecifiedDateTimeJsonConverter))]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("extra_description")]
    public string? ExtraDescription { get; init; } = "NA";

    [JsonExtensionData]
    public IDictionary<string, object?>? ExtensionData { get; set; }
}
