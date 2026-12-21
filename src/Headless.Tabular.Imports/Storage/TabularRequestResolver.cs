// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.MultiTenancy;
using Microsoft.Extensions.Options;

namespace Headless.Tabular.Storage;

/// <summary>Validates portable keys, tenant ids, SHA-256 digests, and options uniformly across all providers.</summary>
internal sealed class TabularRequestResolver(
    ICurrentTenant currentTenant,
    IOptionsMonitor<TabularImportsOptions> options,
    IOptionsMonitor<TabularOptions> formatOptions
)
{
    public TabularImportsOptions CurrentOptions => options.CurrentValue;

    public TabularOptions CurrentFormatOptions => formatOptions.CurrentValue;

    public string ResolveTenantId()
    {
        var tenantId = currentTenant.Id ?? string.Empty;
        ValidatePortableKeyText(
            tenantId,
            TabularImportFieldLimits.TenantIdMaxLength,
            allowEmpty: true,
            nameof(tenantId)
        );
        return tenantId;
    }

    public TabularImportRunKey ResolveKey(string importId)
    {
        ValidatePortableKeyText(
            importId,
            TabularImportFieldLimits.ImportIdMaxLength,
            allowEmpty: false,
            nameof(importId)
        );
        return new TabularImportRunKey(ResolveTenantId(), importId);
    }

    public TimeSpan ResolvePreviewTtl(TimeSpan? requested)
    {
        var current = CurrentOptions;
        if (requested is null)
        {
            return current.DefaultPreviewTtl;
        }

        Argument.IsPositive(requested.Value, paramName: nameof(requested));
        if (requested.Value > current.MaxPreviewTtl)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requested),
                requested.Value,
                $"Preview TTL cannot exceed the configured maximum of {current.MaxPreviewTtl}."
            );
        }

        return requested.Value;
    }

    public static void ValidateImportType(string importType)
    {
        ValidatePortableKeyText(
            importType,
            TabularImportFieldLimits.ImportTypeMaxLength,
            allowEmpty: false,
            nameof(importType)
        );
    }

    public static string NormalizeAndValidateSha256(string sha256, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(sha256, paramName: paramName);
        ValidatePortableKeyText(sha256, TabularImportFieldLimits.ContentSha256Length, allowEmpty: false, paramName);

        if (sha256.Length != TabularImportFieldLimits.ContentSha256Length)
        {
            throw new ArgumentException(
                $"SHA-256 digest must be {TabularImportFieldLimits.ContentSha256Length} hexadecimal characters.",
                paramName
            );
        }

        for (var i = 0; i < sha256.Length; i++)
        {
            if (!Uri.IsHexDigit(sha256[i]))
            {
                throw new ArgumentException("SHA-256 digest must contain only hexadecimal characters.", paramName);
            }
        }

        return sha256.ToLowerInvariant();
    }

    public static void ValidatePortableKeyText(string value, int maxLength, bool allowEmpty, string paramName)
    {
        Argument.IsNotNull(value, paramName: paramName);

        if (!allowEmpty && value.Length == 0)
        {
            throw new ArgumentException($"{paramName} must not be empty.", paramName);
        }

        if (value.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value.Length,
                string.Create(CultureInfo.InvariantCulture, $"{paramName} cannot exceed {maxLength} characters.")
            );
        }

        if (value.Length == 0)
        {
            return;
        }

        // Refuse leading/trailing whitespace so SQL Server trailing-space padding never collapses distinct keys.
        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
        {
            throw new ArgumentException($"{paramName} must not start or end with whitespace.", paramName);
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\0')
            {
                throw new ArgumentException($"{paramName} must not contain NUL characters.", paramName);
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    throw new ArgumentException($"{paramName} must not contain unpaired surrogates.", paramName);
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw new ArgumentException($"{paramName} must not contain unpaired surrogates.", paramName);
            }
        }
    }
}
