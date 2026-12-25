// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

/// <summary>
/// Shared schedule-time validation and execute-time restoration rules for Jobs culture propagation.
/// </summary>
internal static partial class JobCultureValidation
{
    private static readonly AsyncLocal<bool> _PreserveStoredCulture = new();

    internal static bool IsPreservingStoredCulture => _PreserveStoredCulture.Value;

    /// <summary>
    /// Preserves an existing row's exact <see cref="BaseJobEntity.Culture"/> and
    /// <see cref="BaseJobEntity.UICulture"/> pair (including <see langword="null"/> and single-slot values)
    /// across the schedule pipeline without capturing ambient culture or expanding a single slot.
    /// </summary>
    [MustDisposeResource]
    internal static IDisposable PreserveStoredCultureScope()
    {
        var previous = _PreserveStoredCulture.Value;
        _PreserveStoredCulture.Value = true;

        return DisposableFactory.Create(previous, static prior => _PreserveStoredCulture.Value = prior);
    }

    internal static void ValidateFinalTags(BaseJobEntity entity)
    {
        if (entity.Culture is not null)
        {
            entity.Culture = ValidateExplicitTag(entity.Culture, nameof(BaseJobEntity.Culture));
        }

        if (entity.UICulture is not null)
        {
            entity.UICulture = ValidateExplicitTag(entity.UICulture, nameof(BaseJobEntity.UICulture));
        }
    }

    internal static (string? Culture, string? UICulture) ResolveForSchedule(
        string? explicitCulture,
        string? explicitUICulture,
        bool captureAmbient
    )
    {
        if (
            !CultureHelper.TryResolveTags(
                explicitCulture,
                explicitUICulture,
                captureAmbient,
                JobContract.CultureMaxLength,
                out var resolvedCulture,
                out var resolvedUICulture,
                out var invalidTag,
                out var invalidIsUICulture
            )
        )
        {
            var propertyName = invalidIsUICulture ? nameof(BaseJobEntity.UICulture) : nameof(BaseJobEntity.Culture);
            var safeTag = LogSanitizer.Sanitize(invalidTag!, JobContract.CultureMaxLength);
            throw new JobValidationException(
                $"{propertyName} '{safeTag}' is not a valid culture name (must be a recognized BCP-47 culture tag of at most {JobContract.CultureMaxLength} characters)."
            );
        }

        return (resolvedCulture, resolvedUICulture);
    }

    internal static string ValidateExplicitTag(string tag, string propertyName)
    {
        if (tag.Length > JobContract.CultureMaxLength || !CultureHelper.TryGetCultureInfo(tag, out var culture))
        {
            var safeTag = LogSanitizer.Sanitize(tag, JobContract.CultureMaxLength);
            throw new JobValidationException(
                $"{propertyName} '{safeTag}' is not a valid culture name (must be a recognized BCP-47 culture tag of at most {JobContract.CultureMaxLength} characters)."
            );
        }

        return culture.Name;
    }

    [MustDisposeResource]
    internal static IDisposable? EnterCultureScope(string? cultureTag, string? uiCultureTag, ILogger? logger)
    {
        var resolvedCulture = _ParseStoredTag(cultureTag, nameof(JobExecutionState.Culture), logger);
        var resolvedUICulture = _ParseStoredTag(uiCultureTag, nameof(JobExecutionState.UICulture), logger);

        return CultureHelper.UseOverrides(resolvedCulture, resolvedUICulture);
    }

    private static CultureInfo? _ParseStoredTag(string? tag, string propertyName, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        if (tag.Length > JobContract.CultureMaxLength || !CultureHelper.TryGetCultureInfo(tag, out var culture))
        {
            logger?.LogJobCultureTagRejected(propertyName, LogSanitizer.Sanitize(tag, JobContract.CultureMaxLength));
            return null;
        }

        return culture;
    }

    [LoggerMessage(
        EventId = 3410,
        EventName = "JobCultureTagRejected",
        Level = LogLevel.Warning,
        Message = "Stored job {PropertyName} carries an invalid culture tag '{CultureTag}'; leaving host default culture unchanged."
    )]
    internal static partial void LogJobCultureTagRejected(this ILogger logger, string propertyName, string cultureTag);
}
