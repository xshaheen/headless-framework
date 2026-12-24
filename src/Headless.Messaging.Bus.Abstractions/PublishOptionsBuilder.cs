// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging;

/// <summary>Authors options for broadcast messages without changing delivery policy.</summary>
/// <remarks>
/// Supports sequential reuse; concurrent mutation is not supported. Headers are copied when supplied and on every
/// <see cref="Build"/>. Building preserves canonical defaults and does not validate or accept a message for delivery.
/// </remarks>
[PublicAPI]
public sealed class PublishOptionsBuilder
{
    private Dictionary<string, string?>? _headers;
    private string? _correlationId;
    private string? _causationId;
    private string? _messageId;
    private string? _tenantId;
    private string? _culture;
    private string? _uiCulture;
    private TimeSpan? _delay;
    private DateTimeOffset? _scheduledAt;
    private TimeSpan? _deliverWithin;

    /// <summary>Creates an empty builder that preserves the canonical options defaults.</summary>
    public PublishOptionsBuilder() { }

    /// <summary>Sets one ordinal header key; repeated keys replace their value, including null.</summary>
    /// <exception cref="ArgumentNullException">The header name is null.</exception>
    public PublishOptionsBuilder WithHeader(string name, string? value)
    {
        Argument.IsNotNull(name);
        (_headers ??= [with(StringComparer.Ordinal)])[name] = value;
        return this;
    }

    /// <summary>Eagerly copies and merges headers; an empty collection preserves an explicit empty dictionary.</summary>
    /// <remarks>If enumeration fails, entries already merged remain local to this builder.</remarks>
    /// <exception cref="ArgumentNullException">The collection or a header name is null.</exception>
    public PublishOptionsBuilder WithHeaders(IEnumerable<KeyValuePair<string, string?>> headers)
    {
        Argument.IsNotNull(headers);
        _headers ??= [with(StringComparer.Ordinal)];
        foreach (var header in headers)
        {
            WithHeader(header.Key, header.Value);
        }

        return this;
    }

    /// <summary>Sets business correlation; null removes the explicit override.</summary>
    public PublishOptionsBuilder WithCorrelationId(string? correlationId)
    {
        _correlationId = correlationId;
        return this;
    }

    /// <summary>Sets the immediate business cause; null removes the explicit override.</summary>
    public PublishOptionsBuilder WithCausationId(string? causationId)
    {
        _causationId = causationId;
        return this;
    }

    /// <summary>Sets message identity; null removes the explicit override.</summary>
    public PublishOptionsBuilder WithMessageId(string? messageId)
    {
        _messageId = messageId;
        return this;
    }

    /// <summary>Sets the tenant override; null leaves tenant resolution to the publisher.</summary>
    public PublishOptionsBuilder WithTenantId(string? tenantId)
    {
        _tenantId = tenantId;
        return this;
    }

    /// <summary>
    /// Sets explicit culture overrides for this message; passing <see langword="null"/> for both removes the override.
    /// When <paramref name="culture"/> is set and <paramref name="uiCulture"/> is <see langword="null"/>, both
    /// formatting and UI culture use <paramref name="culture"/>.
    /// </summary>
    public PublishOptionsBuilder WithCulture(string? culture, string? uiCulture = null)
    {
        _culture = culture;
        _uiCulture = uiCulture;
        return this;
    }

    /// <summary>Sets a delivery delay; null removes it. The publisher validates that supplied delays are positive.</summary>
    public PublishOptionsBuilder WithDelay(TimeSpan? delay)
    {
        _delay = delay;
        return this;
    }

    /// <summary>
    /// Sets an absolute not-before instant; null removes it. The publisher rejects supplying this together
    /// with a delay, and normalizes the instant to UTC.
    /// </summary>
    public PublishOptionsBuilder WithScheduledAt(DateTimeOffset? scheduledAt)
    {
        _scheduledAt = scheduledAt;
        return this;
    }

    /// <summary>
    /// Sets the period within which the message must be delivered; null removes it. The publisher validates that
    /// supplied periods are positive and rejects a delay or schedule whose due time lands at or after the deadline.
    /// </summary>
    public PublishOptionsBuilder WithDeliverWithin(TimeSpan? deliverWithin)
    {
        _deliverWithin = deliverWithin;
        return this;
    }

    /// <summary>Creates a canonical options snapshot with its own independently mutable headers.</summary>
    public PublishOptions Build() =>
        new()
        {
            Headers = _headers is null ? null : new Dictionary<string, string?>(_headers, StringComparer.Ordinal),
            CorrelationId = _correlationId,
            CausationId = _causationId,
            MessageId = _messageId,
            TenantId = _tenantId,
            Culture = _culture,
            UICulture = _uiCulture,
            Delay = _delay,
            ScheduledAt = _scheduledAt,
            DeliverWithin = _deliverWithin,
        };
}
