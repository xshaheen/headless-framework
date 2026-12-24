// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Checks;
using Headless.Primitives;

namespace Headless.Sql;

/// <summary>
/// Helpers for binding, querying with fallback, and reading <see cref="LocalizedText"/> JSON columns through
/// <see cref="ISqlDialect"/>.
/// </summary>
[PublicAPI]
public static class HeadlessLocalizedTextSqlExtensions
{
    private const int _CultureKeyMaxLength = 64;

    /// <summary>
    /// Renders a SQL expression that resolves a translation from <paramref name="jsonExpression"/> along the fallback
    /// chain of <paramref name="culture"/> (walking <see cref="CultureInfo.Parent"/>) and optional
    /// <paramref name="defaultCulture"/>, referencing parameters named <c>{parameterPrefix}_0</c>,
    /// <c>{parameterPrefix}_1</c>, and so on. Pair with <see cref="AddLocalizedPickParameters(ISqlDialect, DbCommand, string, string, string?)"/>.
    /// </summary>
    [Pure]
    public static string LocalizedPick(
        this ISqlDialect dialect,
        string jsonExpression,
        string parameterPrefix,
        string culture,
        string? defaultCulture = null
    )
    {
        Argument.IsNotNull(dialect);
        Argument.IsNotNullOrWhiteSpace(jsonExpression);
        Argument.IsNotNullOrWhiteSpace(parameterPrefix);

        var chain = LocalizedText.GetFallbackChain(culture, defaultCulture);

        return _RenderPick(dialect, jsonExpression, parameterPrefix, chain);
    }

    /// <inheritdoc cref="LocalizedPick(ISqlDialect, string, string, string, string?)"/>
    [Pure]
    public static string LocalizedPick(
        this ISqlDialect dialect,
        string jsonExpression,
        string parameterPrefix,
        CultureInfo culture,
        CultureInfo? defaultCulture = null
    )
    {
        Argument.IsNotNull(dialect);
        Argument.IsNotNullOrWhiteSpace(jsonExpression);
        Argument.IsNotNullOrWhiteSpace(parameterPrefix);

        var chain = LocalizedText.GetFallbackChain(culture, defaultCulture);

        return _RenderPick(dialect, jsonExpression, parameterPrefix, chain);
    }

    /// <summary>
    /// Binds the culture parameters read by <see cref="LocalizedPick(ISqlDialect, string, string, string, string?)"/>
    /// onto <paramref name="command"/>.
    /// </summary>
    public static void AddLocalizedPickParameters(
        this ISqlDialect dialect,
        DbCommand command,
        string parameterPrefix,
        string culture,
        string? defaultCulture = null
    )
    {
        Argument.IsNotNull(dialect);
        Argument.IsNotNull(command);
        Argument.IsNotNullOrWhiteSpace(parameterPrefix);

        var chain = LocalizedText.GetFallbackChain(culture, defaultCulture);
        _BindChain(dialect, command, parameterPrefix, chain);
    }

    /// <inheritdoc cref="AddLocalizedPickParameters(ISqlDialect, DbCommand, string, string, string?)"/>
    public static void AddLocalizedPickParameters(
        this ISqlDialect dialect,
        DbCommand command,
        string parameterPrefix,
        CultureInfo culture,
        CultureInfo? defaultCulture = null
    )
    {
        Argument.IsNotNull(dialect);
        Argument.IsNotNull(command);
        Argument.IsNotNullOrWhiteSpace(parameterPrefix);

        var chain = LocalizedText.GetFallbackChain(culture, defaultCulture);
        _BindChain(dialect, command, parameterPrefix, chain);
    }

    /// <summary>
    /// Binds <paramref name="value"/> as a <see cref="SqlColumnType.Json"/> parameter on <paramref name="command"/>.
    /// </summary>
    public static void AddLocalizedTextParameter(
        this ISqlDialect dialect,
        DbCommand command,
        string parameter,
        LocalizedText? value
    )
    {
        Argument.IsNotNull(dialect);
        Argument.IsNotNull(command);
        Argument.IsNotNullOrWhiteSpace(parameter);

        dialect.AddParameter(command, parameter, SqlColumnType.Json, value?.ToJson());
    }

    private static string _RenderPick(
        ISqlDialect dialect,
        string jsonExpression,
        string parameterPrefix,
        IReadOnlyList<string> chain
    )
    {
        if (chain.Count == 1)
        {
            return dialect.JsonText(jsonExpression, $"{parameterPrefix}_0");
        }

        var parts = new string[chain.Count];

        for (var i = 0; i < chain.Count; i++)
        {
            var paramName = string.Create(CultureInfo.InvariantCulture, $"{parameterPrefix}_{i}");
            parts[i] = dialect.JsonText(jsonExpression, paramName);
        }

        return $"COALESCE({string.Join(", ", parts)})";
    }

    private static void _BindChain(
        ISqlDialect dialect,
        DbCommand command,
        string parameterPrefix,
        IReadOnlyList<string> chain
    )
    {
        for (var i = 0; i < chain.Count; i++)
        {
            var paramName = string.Create(CultureInfo.InvariantCulture, $"{parameterPrefix}_{i}");
            dialect.AddParameter(command, paramName, SqlColumnType.Text(_CultureKeyMaxLength), chain[i]);
        }
    }
}
