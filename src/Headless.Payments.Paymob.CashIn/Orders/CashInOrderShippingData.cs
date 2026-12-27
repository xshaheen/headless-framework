// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Payments.Paymob.CashIn;

public sealed class CashInOrderShippingData
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("first_name")]
    public required string FirstName { get; init; }

    [JsonPropertyName("last_name")]
    public required string LastName { get; init; }

    [JsonPropertyName("email")]
    public required string Email { get; init; }

    [JsonPropertyName("phone_number")]
    public required string PhoneNumber { get; init; }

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

    [JsonPropertyName("order_id")]
    public long OrderId { get; init; }

    [JsonPropertyName("order")]
    public long Order { get; init; }

    [JsonPropertyName("extra_description")]
    [field: AllowNull, MaybeNull]
    public string ExtraDescription
    {
        get => field ?? "NA";
        init => field = value ?? "NA";
    } = "NA";

    [JsonPropertyName("shipping_method")]
    [field: AllowNull, MaybeNull]
    public string ShippingMethod
    {
        get => field ?? "UNK";
        init => field = value ?? "UNK";
    } = "UNK";

    [JsonExtensionData]
    public IDictionary<string, object?>? ExtensionData { get; set; }
}
