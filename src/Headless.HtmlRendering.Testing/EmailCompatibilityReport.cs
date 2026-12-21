// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Checks;

namespace Headless.HtmlRendering.Testing;

/// <summary>
/// The result of running <see cref="EmailCompatibilityValidator.Validate"/> over rendered email HTML.
/// </summary>
[PublicAPI]
public sealed record EmailCompatibilityReport
{
    /// <summary>Gets the UTF-8 byte length of the validated HTML document.</summary>
    public required int HtmlByteCount { get; init; }

    /// <summary>Gets all reported issues (both errors and warnings) in discovery order.</summary>
    public required IReadOnlyList<EmailCompatibilityIssue> Issues { get; init; }

    /// <summary>Gets the subset of <see cref="Issues"/> with <see cref="EmailCompatibilitySeverity.Error"/>.</summary>
    public required IReadOnlyList<EmailCompatibilityIssue> Errors { get; init; }

    /// <summary>Gets the subset of <see cref="Issues"/> with <see cref="EmailCompatibilitySeverity.Warning"/>.</summary>
    public required IReadOnlyList<EmailCompatibilityIssue> Warnings { get; init; }

    /// <summary>Gets whether the HTML produced zero errors.</summary>
    public bool IsCompatible => Errors.Count == 0;

    /// <summary>Gets whether the HTML produced one or more warnings.</summary>
    public bool HasWarnings => Warnings.Count > 0;

    /// <summary>
    /// Throws <see cref="EmailCompatibilityException"/> if <see cref="Errors"/> is non-empty, or if
    /// <paramref name="failOnWarnings"/> is <see langword="true"/> and <see cref="Warnings"/> is non-empty.
    /// </summary>
    /// <param name="failOnWarnings">When <see langword="true"/>, warnings also fail the assertion.</param>
    /// <exception cref="EmailCompatibilityException">One or more failing compatibility issues were found.</exception>
    public void AssertCompatible(bool failOnWarnings = false)
    {
        var failingIssues = failOnWarnings ? Issues : Errors;

        if (failingIssues.Count == 0)
        {
            return;
        }

        var sb = new StringBuilder();
        sb.Append("Email HTML failed compatibility validation with ")
            .Append(Errors.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" error(s) and ")
            .Append(Warnings.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" warning(s) (")
            .Append(HtmlByteCount.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" bytes):");

        foreach (var issue in failingIssues)
        {
            sb.Append("- [").Append(issue.Code).Append("] (").Append(issue.Severity).Append(')');

            if (issue.Line is { } line)
            {
                sb.Append(" line ").Append(line.ToString(CultureInfo.InvariantCulture));
            }

            sb.Append(": ").Append(issue.Message);

            if (!string.IsNullOrWhiteSpace(issue.Snippet))
            {
                sb.Append(" [").Append(issue.Snippet).Append(']');
            }

            sb.AppendLine();
        }

        throw new EmailCompatibilityException(this, sb.ToString().TrimEnd());
    }
}

/// <summary>
/// Exception thrown by <see cref="EmailCompatibilityReport.AssertCompatible"/> or
/// <see cref="EmailCompatibilityValidator.AssertCompatible"/> when rendered email HTML fails compatibility checks.
/// </summary>
[PublicAPI]
public sealed class EmailCompatibilityException : Exception
{
    /// <summary>Creates a new <see cref="EmailCompatibilityException"/> with the failing compatibility report.</summary>
    /// <param name="report">The compatibility report containing the failing issues.</param>
    /// <param name="message">The formatted error message.</param>
    /// <param name="innerException">An optional inner exception.</param>
    public EmailCompatibilityException(
        EmailCompatibilityReport report,
        string? message,
        Exception? innerException = null
    )
        : base(message, innerException)
    {
        Argument.IsNotNull(report);
        Report = report;
    }

    /// <summary>Gets the full compatibility report that caused the failure.</summary>
    public EmailCompatibilityReport Report { get; }
}
