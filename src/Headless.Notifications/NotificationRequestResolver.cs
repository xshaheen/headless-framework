// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Checks;
using Headless.Fencing;
using Headless.MultiTenancy;
using Headless.Sql;
using Microsoft.Extensions.Options;

namespace Headless.Notifications;

/// <summary>
/// Validates notification dispatch inputs, normalizes tenant scope, generates callback tokens and URLs, and bounds
/// stored field widths identically across every storage provider.
/// </summary>
internal sealed class NotificationRequestResolver(
    ICurrentTenant currentTenant,
    IOptionsMonitor<NotificationsOptions> optionsMonitor
)
{
    public NotificationsOptions CurrentOptions => optionsMonitor.CurrentValue;

    public string ResolveTenantId(string? explicitTenantId, string paramName = "tenantId")
    {
        var effective = explicitTenantId ?? currentTenant.Id;

        if (effective is null)
        {
            return string.Empty;
        }

        Argument.IsTrue(
            !string.IsNullOrWhiteSpace(effective),
            "Tenant id is empty or whitespace-only; pass a real tenant id or null for host scope.",
            paramName
        );
        ValidateKey(effective, NotificationFieldLimits.TenantIdMaxLength, paramName);

        return effective;
    }

    public static void ValidateRequest(NotificationRequest request)
    {
        Argument.IsNotNull(request);
        ValidateKey(request.EventId, NotificationFieldLimits.EventIdMaxLength, nameof(request.EventId));
        ValidateKey(
            request.NotificationType,
            NotificationFieldLimits.NotificationTypeMaxLength,
            nameof(request.NotificationType)
        );
        ValidateKey(request.TemplateCode, NotificationFieldLimits.TemplateCodeMaxLength, nameof(request.TemplateCode));
        ValidateOptionalReference(request.Reference, nameof(request.Reference));
        Argument.IsNotNullOrEmpty(request.Recipients, paramName: nameof(request.Recipients));

        if (request.SendAt is { } sendAt && request.ExpiresAt is { } expiresAt)
        {
            Argument.IsTrue(sendAt < expiresAt, "SendAt must be earlier than ExpiresAt.", nameof(request.SendAt));
        }

        if (request.Locale is not null)
        {
            ValidateLocale(request.Locale, nameof(request.Locale));
        }

        foreach (var recipient in request.Recipients)
        {
            Argument.IsNotNull(recipient, paramName: nameof(request.Recipients));
            ValidateKey(recipient.Kind, NotificationFieldLimits.RecipientKindMaxLength, nameof(recipient.Kind));
            ValidateKey(recipient.Id, NotificationFieldLimits.RecipientIdMaxLength, nameof(recipient.Id));

            if (recipient.Locale is not null)
            {
                ValidateLocale(recipient.Locale, nameof(recipient.Locale));
            }
        }

        if (request.Channels is not null)
        {
            foreach (var channel in request.Channels)
            {
                ValidateKey(channel, NotificationFieldLimits.ChannelMaxLength, nameof(request.Channels));
            }
        }
    }

    public static void ValidateKey(string value, int maxLength, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(value, paramName: paramName);
        Argument.HasMaxLength(value, maxLength, paramName: paramName);
        Argument.IsPortableKey(value, paramName: paramName);
    }

    public static void ValidateOptionalKey(string? value, int maxLength, string paramName)
    {
        if (value is null)
        {
            return;
        }

        ValidateKey(value, maxLength, paramName);
    }

    public static void ValidateOptionalReference(NotificationReference? reference, string paramName)
    {
        if (reference is null)
        {
            return;
        }

        ValidateKey(reference.Kind, NotificationFieldLimits.ReferenceKindMaxLength, paramName);
        ValidateKey(reference.Id, NotificationFieldLimits.ReferenceIdMaxLength, paramName);
    }

    /// <summary>
    /// Returns <paramref name="code"/> when it has the shape of an error code, else <see langword="null"/>. A wrong
    /// shape is dropped and not refused, because the failure or bounce it came with still has to be recorded.
    /// </summary>
    public static string? NormalizeFailureCode(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > NotificationFieldLimits.FailureCodeMaxLength)
        {
            return null;
        }

        foreach (var c in code)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or ':' or '-'))
            {
                return null;
            }
        }

        return code;
    }

    public static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (value.Length <= maxLength)
        {
            return value;
        }

        // Avoid splitting a UTF-16 surrogate pair at the truncation boundary.
        var cut = char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength;

        return cut <= 0 ? null : value[..cut];
    }

    public static bool IsValidPortableKey(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
        {
            return false;
        }

        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if (c == '\0')
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }

        return true;
    }

    public string? CreateCallbackToken()
    {
        if (!CurrentOptions.GenerateCallbackTokens)
        {
            return null;
        }

        // 24 cryptographically random bytes encoded as 32 URL-safe base64url chars (192 bits of entropy).
        Span<byte> bytes = stackalloc byte[24];
        RandomNumberGenerator.Fill(bytes);

        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public string? BuildCallbackUrl(string? callbackToken)
    {
        var options = CurrentOptions;

        if (string.IsNullOrWhiteSpace(options.CallbackBaseUrl) || string.IsNullOrWhiteSpace(callbackToken))
        {
            return null;
        }

        var separator = options.CallbackBaseUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';

        return $"{options.CallbackBaseUrl}{separator}{Uri.EscapeDataString(options.CallbackTokenQueryParameter)}={Uri.EscapeDataString(callbackToken)}";
    }

    /// <summary>
    /// Finds the callback token under the parameter name <see cref="BuildCallbackUrl"/> writes. The exact name wins
    /// over one that differs only in case, and a blank value counts as no token.
    /// </summary>
    public string? FindCallbackToken(IReadOnlyDictionary<string, string>? queryParameters)
    {
        if (queryParameters is null)
        {
            return null;
        }

        var name = CurrentOptions.CallbackTokenQueryParameter;

        if (queryParameters.TryGetValue(name, out var token) && !string.IsNullOrWhiteSpace(token))
        {
            return token;
        }

        foreach (var (key, value) in queryParameters)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    public string ResolveLeaseHolder()
    {
        var configured = CurrentOptions.LeaseHolder;

        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var fallback = string.Create(CultureInfo.InvariantCulture, $"{Environment.MachineName}/{Environment.ProcessId}")
            .Trim();

        if (fallback.Length > FencingFieldLimits.HolderMaxLength)
        {
            fallback = Truncate(fallback, FencingFieldLimits.HolderMaxLength)?.Trim() ?? string.Empty;
        }

        return string.IsNullOrEmpty(fallback) ? "notifications-worker" : fallback;
    }

    public string ResolveAttemptLeaseHolder(IGuidGenerator guidGenerator)
    {
        Argument.IsNotNull(guidGenerator);

        var baseHolder = ResolveLeaseHolder();
        var attemptTag = guidGenerator.Create().ToString("N")[..16];
        var maxBaseLength = FencingFieldLimits.HolderMaxLength - attemptTag.Length - 1;

        if (baseHolder.Length > maxBaseLength)
        {
            baseHolder = Truncate(baseHolder, maxBaseLength)?.Trim() ?? "notifications";
        }

        return $"{baseHolder}#{attemptTag}";
    }

    public TimeSpan ResolveLeaseDuration() => SqlPortable.Truncate(CurrentOptions.SendLeaseDuration);

    public TimeSpan ResolveAbandonmentTimeout() => SqlPortable.Truncate(CurrentOptions.AbandonmentTimeout);

    public static string ValidateLocale(string locale, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(locale, paramName: paramName);
        Argument.HasMaxLength(locale, NotificationFieldLimits.LocaleMaxLength, paramName: paramName);
        Argument.IsPortableKey(locale, paramName: paramName);

        if (!CultureHelper.IsValidCultureCode(locale))
        {
            throw new ArgumentException($"'{locale}' is not a valid BCP-47 culture code.", paramName);
        }

        return CultureInfo.GetCultureInfo(locale).Name;
    }

    public static void ValidateLedgerQuery(NotificationLedgerQuery query, int pageSize)
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(pageSize);
        Argument.IsLessThanOrEqualTo(pageSize, NotificationLedgerPage.MaxPageSize);
        ValidateQueryFields(query);
    }

    public static void ValidateQueryFields(NotificationLedgerQuery query)
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(query.Tenant, paramName: nameof(query));

        if (!query.Tenant.IncludeAll && !string.IsNullOrEmpty(query.Tenant.TenantId))
        {
            ValidateKey(query.Tenant.TenantId, NotificationFieldLimits.TenantIdMaxLength, nameof(query));
        }

        ValidateOptionalKey(query.EventId, NotificationFieldLimits.EventIdMaxLength, nameof(query));
        ValidateOptionalKey(query.NotificationType, NotificationFieldLimits.NotificationTypeMaxLength, nameof(query));
        ValidateOptionalKey(query.Channel, NotificationFieldLimits.ChannelMaxLength, nameof(query));
        ValidateOptionalKey(query.RecipientKind, NotificationFieldLimits.RecipientKindMaxLength, nameof(query));
        ValidateOptionalKey(query.RecipientId, NotificationFieldLimits.RecipientIdMaxLength, nameof(query));
        ValidateOptionalKey(query.Locale, NotificationFieldLimits.LocaleMaxLength, nameof(query));
        ValidateOptionalReference(query.Reference, nameof(query));

        if (query.CreatedFrom is { } createdFrom && query.CreatedBefore is { } createdBefore)
        {
            Argument.IsTrue(
                createdFrom < createdBefore,
                "CreatedFrom must be earlier than CreatedBefore.",
                nameof(query)
            );
        }

        if (query.SendStatus is { } sendStatus && !Enum.IsDefined(sendStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(query), sendStatus, "Undefined NotificationSendStatus.");
        }

        if (query.DeliveryStatus is { } deliveryStatus && !Enum.IsDefined(deliveryStatus))
        {
            throw new ArgumentOutOfRangeException(
                nameof(query),
                deliveryStatus,
                "Undefined NotificationDeliveryStatus."
            );
        }
    }
}
