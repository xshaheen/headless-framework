// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Search.PostgreSql;

/// <summary>
/// Describes a PostgreSQL text-normalization function to verify during a search readiness check: calling
/// <see cref="FunctionName" /> with <see cref="SampleInput" /> must return <see cref="ExpectedOutput" />.
/// </summary>
[PublicAPI]
public sealed record PostgreSqlSearchFunctionProbe
{
    /// <summary>
    /// Creates a probe verifying that <paramref name="functionName" /> returns <paramref name="expectedOutput" /> when
    /// invoked with <paramref name="sampleInput" />.
    /// </summary>
    /// <param name="functionName">The unqualified PostgreSQL function name (for example <c>ar_norm_v1</c>).</param>
    /// <param name="sampleInput">The sample input text passed to the function.</param>
    /// <param name="expectedOutput">The expected text returned by the function.</param>
    /// <param name="schema">
    /// Optional schema override. When <see langword="null" />, uses <see cref="PostgreSqlSearchReadinessOptions.Schema" />
    /// or the readiness check's default schema.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="functionName" /> is blank, or <paramref name="schema" /> is provided and blank.
    /// </exception>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="sampleInput" /> or <paramref name="expectedOutput" /> is <see langword="null" />.
    /// </exception>
    public PostgreSqlSearchFunctionProbe(
        string functionName,
        string sampleInput,
        string expectedOutput,
        string? schema = null
    )
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        Argument.IsNotNull(sampleInput);
        Argument.IsNotNull(expectedOutput);

        if (schema is not null)
        {
            Argument.IsNotNullOrWhiteSpace(schema);
        }

        FunctionName = functionName;
        SampleInput = sampleInput;
        ExpectedOutput = expectedOutput;
        Schema = schema;
    }

    /// <summary>The unqualified PostgreSQL function name.</summary>
    public string FunctionName { get; }

    /// <summary>The sample input text passed to the function.</summary>
    public string SampleInput { get; }

    /// <summary>The expected text returned by the function.</summary>
    public string ExpectedOutput { get; }

    /// <summary>
    /// Optional schema override. When <see langword="null" />, uses the readiness check's default schema.
    /// </summary>
    public string? Schema { get; }

    /// <summary>
    /// When <see langword="true" />, casts the bound <see cref="SampleInput" /> parameter to <c>jsonb</c>
    /// (<c>@p::jsonb</c>) when invoking the function. Defaults to <see langword="false" /> (<c>text</c>).
    /// </summary>
    public bool IsJsonbInput { get; init; }
}
