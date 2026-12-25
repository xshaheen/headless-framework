// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Messaging.Aws;

/// <summary>
/// Configuration options for the Amazon SQS/SNS messaging transport.
/// </summary>
/// <remarks>
/// A region is required, from <see cref="Region"/> or the AWS SDK's own region lookup. When <see cref="Credentials"/>
/// is <see langword="null"/>, the AWS SDK resolves credentials through its standard chain (environment variables,
/// shared credentials file, IAM instance/task roles, etc.).
/// </remarks>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(Credentials), nameof(CustomHeadersBuilder)])]
public sealed class AmazonSqsMessagingOptions
{
    /// <summary>
    /// The canonical configuration section path for Amazon SQS/SNS messaging options (<c>Headless:Messaging:Aws</c>).
    /// </summary>
    public const string SectionPath = "Headless:Messaging:Aws";

    /// <summary>
    /// The system name of the AWS region where SQS queues and SNS topics reside, such as <c>us-east-1</c>.
    /// </summary>
    /// <remarks>
    /// When unset or empty, the AWS SDK's region lookup supplies it: the <c>AWS_REGION</c> environment variable, the
    /// shared config profile, then instance metadata. Startup fails when none of them names a region, or when the
    /// installed AWS SDK does not know the name. Set it to skip the lookup, whose metadata request takes several seconds
    /// to fail outside AWS.
    /// </remarks>
    public string? Region { get; set; }

    /// <summary>Why the AWS SDK's region lookup failed, such as a malformed <c>AWS_REGION</c>, for the validator to report.</summary>
    internal string? RegionLookupError { get; set; }

    /// <summary>
    /// The host isolation prefix (<c>Headless:Prefix</c>) every topic and queue starts with, or empty for none. Set after
    /// every configuration step, never by the application.
    /// </summary>
    internal string HostPrefix { get; set; } = "";

    /// <summary>
    /// Explicit AWS credentials to use instead of the SDK credential chain.
    /// Leave <see langword="null"/> to rely on the standard credential resolution order
    /// (environment variables, credentials file, IAM roles).
    /// </summary>
    public AWSCredentials? Credentials { get; set; }

    /// <summary>
    /// Overrides the SNS service URL derived from <see cref="Region"/>. Useful in local
    /// development environments such as LocalStack (for example <c>http://localhost:4566</c>).
    /// When <see langword="null"/>, the standard AWS regional endpoint is used.
    /// </summary>
    /// <remarks>
    /// Requests are signed for the AWS region the URL's host names, or for <see cref="Region"/> when it names none.
    /// </remarks>
    public string? SnsServiceUrl { get; set; }

    /// <summary>
    /// Overrides the SQS service URL derived from <see cref="Region"/>. Useful in local
    /// development environments such as LocalStack (for example <c>http://localhost:4566</c>).
    /// When <see langword="null"/>, the standard AWS regional endpoint is used.
    /// </summary>
    /// <remarks>
    /// Requests are signed for the AWS region the URL's host names, or for <see cref="Region"/> when it names none.
    /// </remarks>
    public string? SqsServiceUrl { get; set; }

    /// <summary>
    /// How long a received message stays hidden from other consumers. Defaults to 30 seconds.
    /// </summary>
    /// <remarks>
    /// Sent on every receive, so the queue's own default does not apply. Until the messaging core settles a message, the
    /// consumer extends its visibility by this amount every third of it, so a message waiting for a free handler or
    /// held by a slow one is not redelivered. A shorter value redelivers sooner after a process dies; a longer one costs
    /// fewer extension calls. Whole seconds from 1 second to 12 hours.
    /// </remarks>
    public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one receive waits for a message to arrive (SQS long polling). Defaults to 5 seconds.
    /// </summary>
    /// <remarks>
    /// Whole seconds from 0 to 20, the SQS limit. A longer wait costs fewer empty receives; 0 polls without waiting.
    /// </remarks>
    public TimeSpan ReceiveWaitTime { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Optional callback that adds headers to an inbound message from the native SQS message, such as its system
    /// attributes or a foreign producer's own message attributes, to interoperate with producers that do not send the
    /// Headless envelope.
    /// </summary>
    /// <remarks>
    /// Runs after the header bag is read, and each returned header overwrites the wire value of the same name. The
    /// transport address is stamped afterwards, so the callback cannot choose it. A callback that throws does not settle
    /// the message: the failure is logged, no handler runs, and the message is released for SQS to hand out again a few
    /// seconds later, so a builder whose lookup is briefly down costs no message. Give the queue a redrive policy: its
    /// <c>maxReceiveCount</c> moves a message whose builder keeps failing to the dead-letter queue, and without one SQS
    /// hands the message out again until the queue's retention period removes it.
    /// </remarks>
    public Func<
        Amazon.SQS.Model.Message,
        IServiceProvider,
        List<KeyValuePair<string, string>>
    >? CustomHeadersBuilder { get; set; }
}

internal sealed class AmazonSqsMessagingOptionsValidator : AbstractValidator<AmazonSqsMessagingOptions>
{
    public AmazonSqsMessagingOptionsValidator()
    {
        RuleFor(x => x.Region)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithMessage(static options =>
                options.RegionLookupError is null
                    ? "Region is not set, and the AWS SDK found none in AWS_REGION, the shared config profile, or instance metadata."
                    : $"Region is not set, and the AWS SDK's region lookup failed: {options.RegionLookupError}"
            )
            .Must(static region => AwsRegion.IsKnown(region!))
            .WithMessage("Region '{PropertyValue}' is not a region the installed AWS SDK knows.");

        RuleFor(x => x.VisibilityTimeout)
            .InclusiveBetween(TimeSpan.FromSeconds(1), TimeSpan.FromHours(12))
            .Must(_IsWholeSeconds)
            .WithMessage("VisibilityTimeout must be whole seconds.");

        RuleFor(x => x.ReceiveWaitTime)
            .InclusiveBetween(TimeSpan.Zero, TimeSpan.FromSeconds(20))
            .Must(_IsWholeSeconds)
            .WithMessage("ReceiveWaitTime must be whole seconds.");
    }

    // SQS takes both values as whole seconds, so a fraction would be silently truncated.
    private static bool _IsWholeSeconds(TimeSpan value) => value.Ticks % TimeSpan.TicksPerSecond == 0;
}
