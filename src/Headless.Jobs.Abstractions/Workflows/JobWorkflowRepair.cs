// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Optimistically concurrency-checked operator repair input for workflow repair commands
/// (<see cref="IJobScheduler.ResumeCompensationAsync"/>, <see cref="IJobScheduler.SkipCompensationAsync"/>,
/// <see cref="IJobScheduler.ResolveWorkflowAsync"/>, and <see cref="IJobScheduler.RetryWorkflowAsync"/>).
/// </summary>
/// <remarks>
/// <see cref="Actor"/> is trusted host input: the caller (or dashboard authorization layer) fills it from its
/// authenticated principal. This record grows by <see langword="init"/> properties.
/// </remarks>
[PublicAPI]
public sealed record JobWorkflowRepair
{
    /// <summary>Maximum allowed length of <see cref="Actor"/>.</summary>
    public const int ActorMaxLength = 200;

    /// <summary>Maximum allowed length of <see cref="Reason"/>.</summary>
    public const int ReasonMaxLength = 1_000;

    /// <summary>
    /// Workflow revision last observed by the operator via <see cref="IJobScheduler.GetWorkflowAsync"/>. The store
    /// refuses the command if the instance moved to a newer revision.
    /// </summary>
    public required long ExpectedRevision { get; init; }

    /// <summary>Non-blank, bounded operator principal recorded on the durable workflow event and waiver audit.</summary>
    public required string Actor { get; init; }

    /// <summary>Non-blank, bounded operational justification recorded on the durable workflow event and waiver audit.</summary>
    public required string Reason { get; init; }

    /// <summary>Validates <see cref="ExpectedRevision"/>, <see cref="Actor"/>, and <see cref="Reason"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="ExpectedRevision"/> is less than 1.</exception>
    /// <exception cref="ArgumentException"><see cref="Actor"/> or <see cref="Reason"/> is blank, too long, or contains invalid characters.</exception>
    public void Validate()
    {
        if (ExpectedRevision < 1)
        {
            throw new ArgumentOutOfRangeException(
                paramName: null,
                ExpectedRevision,
                "ExpectedRevision must be at least 1."
            );
        }

        _ValidateBoundedText(Actor, nameof(Actor), ActorMaxLength);
        _ValidateBoundedText(Reason, nameof(Reason), ReasonMaxLength);
    }

    private static void _ValidateBoundedText(string value, string paramName, int maxLength)
    {
        Argument.IsNotNullOrWhiteSpace(value, paramName);

        if (value.Length > maxLength)
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"{paramName} must not exceed {maxLength} characters."),
                paramName
            );
        }

        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
        {
            throw new ArgumentException($"{paramName} must not start or end with whitespace.", paramName);
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\0')
            {
                throw new ArgumentException($"{paramName} must not contain NUL characters.", paramName);
            }

            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    throw new ArgumentException($"{paramName} must not contain unpaired surrogates.", paramName);
                }

                i++;
            }
            else if (char.IsLowSurrogate(ch))
            {
                throw new ArgumentException($"{paramName} must not contain unpaired surrogates.", paramName);
            }
        }
    }
}
