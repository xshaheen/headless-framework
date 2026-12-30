// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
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

        _ValidateNoNulOrUnpairedSurrogates(value, paramName);
    }

    /// <summary>
    /// Validates portable non-key text (such as uploaded file names or culture names): enforces maximum UTF-16 length
    /// and refuses NUL characters and unpaired surrogates without forbidding internal or surrounding spaces.
    /// </summary>
    public static void ValidatePortableText(string value, int maxLength, string paramName)
    {
        Argument.IsNotNull(value, paramName: paramName);

        if (value.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value.Length,
                string.Create(CultureInfo.InvariantCulture, $"{paramName} cannot exceed {maxLength} characters.")
            );
        }

        _ValidateNoNulOrUnpairedSurrogates(value, paramName);
    }

    /// <summary>
    /// Validates every <see cref="TabularImportRowResult" /> in <paramref name="checkpoint" /> for relational parity
    /// (1-based row bounds, non-negative issue index, <c>Skip</c>/<c>Invalid</c> outcome, portable column and code
    /// length/characters, consistent per-row outcome, and intra-batch <c>(RowNumber, IssueIndex)</c> uniqueness) and
    /// returns the smallest row number present, or <see langword="null" /> when empty.
    /// </summary>
    public static int? ValidateCheckpointRowResults(TabularImportCheckpoint checkpoint)
    {
        Argument.IsNotNull(checkpoint);
        Argument.IsNotNull(checkpoint.RowResults, paramName: nameof(checkpoint));

        if (checkpoint.RowResults.Count == 0)
        {
            return null;
        }

        var seenKeys = new HashSet<(int RowNumber, int IssueIndex)>(checkpoint.RowResults.Count);
        var outcomeByRow = new Dictionary<int, TabularRowOutcome>();
        var minRowNumber = int.MaxValue;

        foreach (var result in checkpoint.RowResults)
        {
            Argument.IsNotNull(result, paramName: nameof(checkpoint));

            if (result.RowNumber <= 0 || result.RowNumber > checkpoint.LastCommittedRow)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(checkpoint),
                    result.RowNumber,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Row result number {result.RowNumber} must be between 1 and LastCommittedRow ({checkpoint.LastCommittedRow})."
                    )
                );
            }

            if (result.IssueIndex < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(checkpoint),
                    result.IssueIndex,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Row result issue index {result.IssueIndex} for row {result.RowNumber} must be non-negative."
                    )
                );
            }

            if (result.Outcome is not (TabularRowOutcome.Skip or TabularRowOutcome.Invalid))
            {
                throw new ArgumentException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Row result outcome for row {result.RowNumber} must be Skip or Invalid, not {result.Outcome}."
                    ),
                    nameof(checkpoint)
                );
            }

            if (result.Column is not null)
            {
                ValidatePortableText(
                    result.Column,
                    TabularImportFieldLimits.RowResultColumnMaxLength,
                    nameof(checkpoint)
                );
            }

            if (result.Code is not null)
            {
                ValidatePortableText(result.Code, TabularImportFieldLimits.RowResultCodeMaxLength, nameof(checkpoint));
            }

            if (!seenKeys.Add((result.RowNumber, result.IssueIndex)))
            {
                throw new ArgumentException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Checkpoint contains duplicate row result for row {result.RowNumber}, issue {result.IssueIndex}."
                    ),
                    nameof(checkpoint)
                );
            }

            if (
                outcomeByRow.TryGetValue(result.RowNumber, out var existingOutcome)
                && existingOutcome != result.Outcome
            )
            {
                throw new ArgumentException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Checkpoint contains conflicting outcomes ({existingOutcome} and {result.Outcome}) for row {result.RowNumber}."
                    ),
                    nameof(checkpoint)
                );
            }

            outcomeByRow[result.RowNumber] = result.Outcome;

            if (result.RowNumber < minRowNumber)
            {
                minRowNumber = result.RowNumber;
            }
        }

        return minRowNumber;
    }

    public static IReadOnlyDictionary<string, string>? ValidateAndCloneMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string paramName
    )
    {
        if (metadata is null)
        {
            return null;
        }

        if (metadata.Count > TabularImportFieldLimits.MetadataMaxEntries)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                metadata.Count,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{paramName} cannot exceed {TabularImportFieldLimits.MetadataMaxEntries} entries."
                )
            );
        }

        var copy = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            ValidatePortableKeyText(key, TabularImportFieldLimits.MetadataKeyMaxLength, allowEmpty: false, paramName);
            ValidatePortableText(value, TabularImportFieldLimits.MetadataValueMaxLength, paramName);
            if (!copy.TryAdd(key, value))
            {
                throw new ArgumentException($"{paramName} contains duplicate key '{key}'.", paramName);
            }
        }

        return new ReadOnlyDictionary<string, string>(copy);
    }

    public static string? SanitizeOptionalColumn(string? column)
    {
        if (string.IsNullOrWhiteSpace(column))
        {
            return null;
        }

        var sanitized = SanitizeAndTruncateText(column, TabularImportFieldLimits.RowResultColumnMaxLength);
        return string.IsNullOrWhiteSpace(sanitized) ? null : sanitized;
    }

    private static void _ValidateNoNulOrUnpairedSurrogates(string value, string paramName)
    {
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

    /// <summary>
    /// Strips NUL characters and unpaired UTF-16 surrogates, then truncates to at most <paramref name="maxLength" />
    /// UTF-16 code units without splitting a surrogate pair, so PostgreSQL UTF-8 text columns never reject the value.
    /// </summary>
    public static string SanitizeAndTruncateText(string value, int maxLength)
    {
        Argument.IsNotNull(value);
        Argument.IsPositive(maxLength);

        // Fast path: already within limit and clean UTF-16 without NUL.
        if (value.Length <= maxLength && _IsCleanPortableText(value))
        {
            return value;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\0')
            {
                continue;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    if (builder.Length + 2 > maxLength)
                    {
                        break;
                    }

                    builder.Append(c);
                    builder.Append(value[i + 1]);
                    i++;
                }

                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            if (builder.Length + 1 > maxLength)
            {
                break;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static bool _IsCleanPortableText(string value)
    {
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
}
