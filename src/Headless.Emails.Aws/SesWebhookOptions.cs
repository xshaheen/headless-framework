// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Emails.Aws;

/// <summary>
/// Configures which Amazon SNS topics may deliver Amazon SES events to this application.
/// </summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class SesWebhookOptions
{
    /// <summary>
    /// The canonical configuration section path for SES webhook options (<c>Headless:Emails:AwsSesWebhook</c>).
    /// </summary>
    public const string SectionPath = "Headless:Emails:AwsSesWebhook";

    /// <summary>
    /// Gets or sets the ARNs of the SNS topics whose messages are accepted, such as
    /// <c>arn:aws:sns:us-east-1:123456789012:ses-events</c>. At least one is required. Any AWS account can have SNS
    /// sign a message for its own topic, so a valid signature alone does not make a message yours.
    /// </summary>
    public List<string> TopicArns { get; set; } = [];

    /// <summary>
    /// Gets or sets whether messages with <c>SignatureVersion</c> 1, which are signed with SHA-1, are accepted.
    /// Defaults to <see langword="false"/>. Prefer setting the topic's <c>SignatureVersion</c> attribute to 2.
    /// </summary>
    public bool AllowSignatureVersion1 { get; set; }
}

[UsedImplicitly]
internal sealed partial class SesWebhookOptionsValidator : AbstractValidator<SesWebhookOptions>
{
    public SesWebhookOptionsValidator()
    {
        RuleFor(x => x.TopicArns).NotEmpty().WithMessage("TopicArns must list at least one SNS topic ARN.");
        RuleForEach(x => x.TopicArns)
            .Must(_IsTopicArn)
            .WithMessage(
                "A TopicArns entry must be an SNS topic ARN such as 'arn:aws:sns:us-east-1:123456789012:ses-events', not a subscription ARN or a FIFO topic."
            );
    }

    // The verifier compares ARNs ordinally, so a stray space or an upper-case region would refuse every event. \z, not
    // $, so a trailing newline does not pass. A FIFO topic, whose name has a dot, cannot deliver to an HTTPS endpoint.
    private static bool _IsTopicArn(string? value) => value is not null && _TopicArnRegex.IsMatch(value);

    [GeneratedRegex(
        @"\Aarn:aws[a-z-]*:sns:[a-z0-9-]+:[0-9]{12}:[A-Za-z0-9_-]{1,256}\z",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexPatterns.MatchTimeoutMilliseconds
    )]
    private static partial Regex _TopicArnRegex { get; }
}
