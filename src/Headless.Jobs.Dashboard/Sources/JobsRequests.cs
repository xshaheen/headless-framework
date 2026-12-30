// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using FluentValidation;
using FluentValidation.Results;
using Headless.Dashboard;
using Microsoft.AspNetCore.Mvc;

namespace Headless.Jobs;

#pragma warning disable MA0048 // A topic file: its types are peers with no main type, so the file is named for the topic.
/// <summary>The body of <c>POST time-jobs</c>: a time job, or a chain when it has children.</summary>
internal sealed record JobsTimeJobBody
{
    public string? Function { get; init; }

    /// <summary>The due time. Without an offset it is a wall-clock time in the step's zone.</summary>
    public DateTime? ScheduledAt { get; init; }

    /// <summary>
    /// The step's zone. A chain step without one takes its parent's, and a root without one takes the scheduler's.
    /// </summary>
    public string? TimeZoneId { get; init; }

    public JsonElement? Request { get; init; }

    public string? Description { get; init; }

    public int Retries { get; init; }

    public double[]? RetryDelaySeconds { get; init; }

    public RunCondition? RunCondition { get; init; }

    /// <summary>The schedule policy the root's due time is judged against.</summary>
    public string? SchedulePolicyName { get; init; }

    /// <summary>What happens when the policy excludes the due time; a refusal when omitted.</summary>
    public SchedulePolicyViolationAction ViolationAction { get; init; }

    public IReadOnlyList<JobsTimeJobBody>? Children { get; init; }

    /// <summary>The fields of the body that name no property. The validator refuses each one.</summary>
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? UnknownFields { get; set; }
}

/// <summary>
/// The checks a time job body passes before any store read: each step names a function, its retries and retry delays are
/// in range, and its request fits. Whether the function is registered and the zone is known are checked against the
/// host after this.
/// </summary>
internal sealed class JobsTimeJobBodyValidator : AbstractValidator<JobsTimeJobBody>
{
    public JobsTimeJobBodyValidator()
    {
        RuleFor(body => body.Function).NotEmpty().WithMessage("Choose a function.");
        RuleFor(body => body.SchedulePolicyName).MaximumLength(200);
        RuleFor(body => body.ViolationAction).IsInEnum();
        RuleFor(body => body.Retries).JobsRetries();
        RuleForEach(body => body.RetryDelaySeconds).JobsRetryDelay();
        RuleFor(body => body.Request).JobsRequest();
        RuleFor(body => body.RunCondition)
            .IsInEnum()
            .WithErrorCode(DashboardValidation.EnumRule)
            .WithMessage("runCondition must be a valid run condition.");
        RuleFor(body => body.UnknownFields).JobsNoUnknownFields();
        // A chain step is a time job of its own, so its fields are named by their path: children[0].function.
        RuleForEach(body => body.Children)
            .NotNull()
            .WithMessage("Each chain step must be a time job.")
            .SetValidator(this);
    }
}

/// <summary>The body of <c>POST cron-jobs</c>.</summary>
internal sealed record JobsCronJobBody
{
    public string? Function { get; init; }

    public string? Expression { get; init; }

    public string? TimeZoneId { get; init; }

    public JsonElement? Request { get; init; }

    public string? Description { get; init; }

    public int Retries { get; init; }

    public double[]? RetryDelaySeconds { get; init; }

    public string? SchedulePolicyName { get; init; }

    /// <summary>The fields of the body that name no property. The validator refuses each one.</summary>
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? UnknownFields { get; set; }
}

/// <summary>
/// The checks a cron job body passes before any store read. Whether the expression parses, the function is registered,
/// and the zone is known are checked against the host after this.
/// </summary>
internal sealed class JobsCronJobBodyValidator : AbstractValidator<JobsCronJobBody>
{
    public JobsCronJobBodyValidator()
    {
        RuleFor(body => body.Function).NotEmpty().WithMessage("Choose a function.");
        RuleFor(body => body.Expression).NotEmpty().WithMessage("Enter a cron expression.");
        RuleFor(body => body.SchedulePolicyName).MaximumLength(200);
        RuleFor(body => body.Retries).JobsRetries();
        RuleForEach(body => body.RetryDelaySeconds).JobsRetryDelay();
        RuleFor(body => body.Request).JobsRequest();
        RuleFor(body => body.UnknownFields).JobsNoUnknownFields();
    }
}

/// <summary>
/// The query of <c>GET runs</c>, as the Runs list sends it. It takes no correlation id: a list filtered by one is read
/// through <see cref="JobsRunSearchBody"/>, so the id never sits in a URL.
/// </summary>
internal sealed record JobsRunListQuery
{
    public string? Kind { get; init; }

    // Without the attribute the generated endpoint reads an array from the body or the query and accepts only JSON, so a
    // GET with no content type falls through to the catch-all 404.
    [FromQuery]
    public string[]? Function { get; init; }

    [FromQuery]
    public string[]? Status { get; init; }

    public Guid? CronJobId { get; init; }

    public string? Fingerprint { get; init; }

    public DateTime? From { get; init; }

    public DateTime? Before { get; init; }

    public bool? Actionable { get; init; }

    public string? Search { get; init; }

    public string? Sort { get; init; }

    public string? Direction { get; init; }

    public int? Limit { get; init; }

    /// <summary>The cursor of the page before; without one the list reads its first page and counts.</summary>
    public string? After { get; init; }

    /// <summary>The run kind asked for, or <see langword="null"/> for every kind. Read after validation.</summary>
    public JobRunKind? ReadKind() => DashboardValidation.ParseEnum<JobRunKind>(Kind);

    /// <summary>The statuses asked for. Read after validation.</summary>
    public IReadOnlyList<JobStatus> ReadStatuses() =>
        [.. (Status ?? []).Select(static value => DashboardValidation.ParseEnum<JobStatus>(value)!.Value)];

    /// <summary>The sort key, the scheduled time unless asked otherwise. Read after validation.</summary>
    public JobRunSortKey ReadSort() => DashboardValidation.ParseEnum<JobRunSortKey>(Sort) ?? JobRunSortKey.ScheduledAt;

    /// <summary>
    /// The direction. The list opens on the latest runs, so the scheduled time reads descending unless asked otherwise;
    /// a text sort key reads A to Z. Read after validation.
    /// </summary>
    public ListSortDirection ReadDirection() =>
        DashboardValidation.ParseEnum<ListSortDirection>(Direction)
        ?? (ReadSort() == JobRunSortKey.ScheduledAt ? ListSortDirection.Descending : ListSortDirection.Ascending);

    /// <summary>The cursor of the page before, or <see langword="null"/> for the first page. Read after validation.</summary>
    public JobRunCursor? ReadCursor() => JobRunCursor.TryParse(After, out var cursor) ? cursor : null;
}

/// <summary>The checks a <c>GET runs</c> query passes before the list is read.</summary>
internal sealed class JobsRunListQueryValidator : AbstractValidator<JobsRunListQuery>
{
    public JobsRunListQueryValidator()
    {
        RuleFor(query => query.Kind)
            .Must(JobsRequestRules.IsEnumOrEmpty<JobRunKind>)
            .WithErrorCode(DashboardValidation.EnumRule)
            .WithMessage("kind must be TimeJob or CronJobOccurrence.");
        // Statuses repeat as status=Failed&status=Lost, with no index, so the refusal names the field and the value.
        RuleFor(query => query.Status)
            .Custom(
                static (statuses, context) =>
                {
                    foreach (var value in statuses ?? [])
                    {
                        if (DashboardValidation.ParseEnum<JobStatus>(value) is null)
                        {
                            context.AddFailure(
                                new ValidationFailure(context.PropertyPath, $"'{value}' is not a run status.")
                                {
                                    ErrorCode = DashboardValidation.EnumRule,
                                }
                            );
                        }
                    }
                }
            );
        RuleFor(query => query.Sort)
            .Must(JobsRequestRules.IsEnumOrEmpty<JobRunSortKey>)
            .WithErrorCode(DashboardValidation.EnumRule)
            .WithMessage("sort must be scheduledAt, function, or status.");
        RuleFor(query => query.Direction)
            .Must(JobsRequestRules.IsEnumOrEmpty<ListSortDirection>)
            .WithErrorCode(DashboardValidation.EnumRule)
            .WithMessage("direction must be ascending or descending.");
        RuleFor(query => query.After)
            .Must(static after => string.IsNullOrEmpty(after) || JobRunCursor.TryParse(after, out _))
            .WithErrorCode(DashboardValidation.FormatRule)
            .WithMessage("after is not a cursor this list returned.");
    }
}

/// <summary>
/// The body of <c>POST runs/search</c>: the runs of one correlation id, with the list's other filters. The id travels
/// only here, never in a URL, because a URL reaches request logs.
/// </summary>
internal sealed record JobsRunSearchBody
{
    public string? CorrelationId { get; init; }

    public string? Kind { get; init; }

    public string[]? Function { get; init; }

    public string[]? Status { get; init; }

    public Guid? CronJobId { get; init; }

    public string? Fingerprint { get; init; }

    public DateTime? From { get; init; }

    public DateTime? Before { get; init; }

    public bool? Actionable { get; init; }

    public string? Search { get; init; }

    public string? Sort { get; init; }

    public string? Direction { get; init; }

    public int? Limit { get; init; }

    public string? After { get; init; }

    /// <summary>The list query the search narrows, without its correlation id.</summary>
    public JobsRunListQuery ToListQuery() =>
        new()
        {
            Kind = Kind,
            Function = Function,
            Status = Status,
            CronJobId = CronJobId,
            Fingerprint = Fingerprint,
            From = From,
            Before = Before,
            Actionable = Actionable,
            Search = Search,
            Sort = Sort,
            Direction = Direction,
            Limit = Limit,
            After = After,
        };
}

/// <summary>Refuses a correlation search with no id, or one longer than any id a run stores.</summary>
internal sealed class JobsRunSearchBodyValidator : AbstractValidator<JobsRunSearchBody>
{
    // The one correlation-id limit every store applies; a longer id is never stored, so it can never match.
    private const int _CorrelationIdMaxLength = 200;

    // The messages name the field, never the id: a validation problem is served and may be logged.
    public JobsRunSearchBodyValidator()
    {
        RuleFor(static body => body.CorrelationId)
            .NotEmpty()
            .WithErrorCode(DashboardValidation.RequiredRule)
            .WithMessage("A search needs a correlationId.")
            .MaximumLength(_CorrelationIdMaxLength)
            .WithErrorCode(DashboardValidation.InvalidRule)
            .WithMessage($"correlationId takes at most {_CorrelationIdMaxLength} characters.");
    }
}

/// <summary>
/// The filter an Operation is scoped by, in the shape the Runs list sends it and a Needs-you group hands it over.
/// </summary>
internal sealed record JobsRunScope
{
    public JobRunKind? Kind { get; init; }

    public IReadOnlyList<string>? Functions { get; init; }

    public IReadOnlyList<JobStatus>? Statuses { get; init; }

    public Guid? CronJobId { get; init; }

    public string? CorrelationId { get; init; }

    public string? Fingerprint { get; init; }

    public DateTime? From { get; init; }

    public DateTime? Before { get; init; }

    /// <summary>Whether only actionable failures are in scope, as a Needs-you group's filter asks.</summary>
    public bool ActionableOnly { get; init; }

    /// <summary>The Runs list's search text, so an Operation covers the rows the operator sees and no more.</summary>
    public string? Search { get; init; }

    /// <summary>The fields of the filter that name no property. An Operation refuses a filter that has any.</summary>
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? UnknownFields { get; set; }

    public JobRunQuery ToQuery() =>
        new()
        {
            Kind = Kind,
            Functions = Functions is { Count: > 0 } functions ? [.. functions] : null,
            Statuses = Statuses is { Count: > 0 } statuses ? [.. statuses] : null,
            CronJobId = CronJobId,
            CorrelationId = string.IsNullOrEmpty(CorrelationId) ? null : CorrelationId,
            FailureFingerprint = string.IsNullOrEmpty(Fingerprint) ? null : Fingerprint,
            ScheduledFrom = From is { } from ? _ToInstant(from) : null,
            ScheduledBefore = Before is { } before ? _ToInstant(before) : null,
            ActionableFailuresOnly = ActionableOnly,
            Text = string.IsNullOrEmpty(Search) ? null : Search,
        };

    // A time without an offset is UTC. The property is a DateTime so that this method sees the missing offset; a
    // DateTimeOffset would have taken the server's own zone while the text was read.
    private static DateTimeOffset _ToInstant(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified
            ? new DateTimeOffset(value, TimeSpan.Zero)
            : new DateTimeOffset(value.ToUniversalTime(), TimeSpan.Zero);
}

/// <summary>
/// The checks the module's requests share. Their rules are <see cref="DashboardValidation"/>'s, the words the shell's
/// command validation uses, so a form reads a refused field the same way from either.
/// </summary>
internal static class JobsRequestRules
{
    /// <summary>
    /// The longest retry delay a request accepts, so a number no <see cref="TimeSpan"/> can hold is refused as a field
    /// error instead of failing the request.
    /// </summary>
    public const int MaxRetryDelaySeconds = int.MaxValue;

    public static bool IsEnumOrEmpty<TEnum>(string? value)
        where TEnum : struct, Enum =>
        string.IsNullOrEmpty(value) || DashboardValidation.ParseEnum<TEnum>(value) is not null;

    public static IRuleBuilderOptions<T, int> JobsRetries<T>(this IRuleBuilder<T, int> rule) =>
        rule.GreaterThanOrEqualTo(0)
            .WithErrorCode(DashboardValidation.MinimumRule)
            .WithMessage("Retries cannot be negative.")
            .LessThanOrEqualTo(JobsCommands.MaxRetries)
            .WithErrorCode(DashboardValidation.MaximumRule)
            .WithMessage($"Retries cannot be more than {JobsCommands.MaxRetries}.");

    public static IRuleBuilderOptions<T, double> JobsRetryDelay<T>(this IRuleBuilder<T, double> rule) =>
        rule.GreaterThanOrEqualTo(0)
            .WithErrorCode(DashboardValidation.MinimumRule)
            .WithMessage("Each retry delay is a number of seconds, zero or more.")
            .LessThanOrEqualTo(MaxRetryDelaySeconds)
            .WithErrorCode(DashboardValidation.MaximumRule)
            .WithMessage($"Each retry delay is at most {MaxRetryDelaySeconds} seconds.");

    /// <summary>Turns the validated seconds of a request body into the delays a job stores.</summary>
    public static TimeSpan[]? ToRetryDelays(double[]? seconds) => seconds?.Select(TimeSpan.FromSeconds).ToArray();

    public static IRuleBuilderOptions<T, JsonElement?> JobsRequest<T>(this IRuleBuilder<T, JsonElement?> rule) =>
        rule.Must(static request =>
                request is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value
                || value.GetRawText().Length <= JobsCommands.MaxRequestLength
            )
            .WithErrorCode(DashboardValidation.MaxLengthRule)
            .WithMessage($"The request must be at most {JobsCommands.MaxRequestLength} characters of JSON.");

    /// <summary>
    /// Refuses each field the body does not take, by its own path (<c>children[0].dueAt</c>). Ignoring one is unsafe: a
    /// misspelled <c>scheduledAt</c> reads as no time, which means the job runs at once.
    /// </summary>
    public static IRuleBuilderOptionsConditions<T, IDictionary<string, JsonElement>?> JobsNoUnknownFields<T>(
        this IRuleBuilder<T, IDictionary<string, JsonElement>?> rule
    ) =>
        rule.Custom(
            static (fields, context) =>
            {
                if (fields is null)
                {
                    return;
                }

                // The property only collects the fields, so its own name, the path's last segment, gives way to theirs.
                var step = context.PropertyPath[
                    ..(context.PropertyPath.LastIndexOf('.', StringComparison.Ordinal) + 1)
                ];

                foreach (var name in fields.Keys)
                {
                    context.AddFailure(
                        new ValidationFailure(step + name, $"'{name}' is not a field of this body.")
                        {
                            ErrorCode = DashboardValidation.InvalidRule,
                        }
                    );
                }
            }
        );
}
