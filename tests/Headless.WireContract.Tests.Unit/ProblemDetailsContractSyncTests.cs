// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.RegularExpressions;
using Headless;
using Headless.Api;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using File = System.IO.File;
using ValidationException = FluentValidation.ValidationException;

namespace Tests;

/// <summary>
/// Keeps <see cref="HeadlessProblemDetailsOptions"/>, <c>HeadlessApiExceptionHandler</c>,
/// <c>ApiResultErrorProblemDetails</c>, and the built-in <see cref="ApiResultError"/> hierarchy in lockstep so adding
/// a framework error or exception mapping in one place cannot silently drift from the others.
/// </summary>
public sealed partial class ProblemDetailsContractSyncTests : TestBase
{
    private static readonly Assembly[] _ExceptionAssemblies =
    [
        typeof(Exception).Assembly,
        typeof(ConflictException).Assembly,
        typeof(PreconditionFailedException).Assembly,
        typeof(MissingTenantContextException).Assembly,
        typeof(ValidationException).Assembly,
        typeof(BadHttpRequestException).Assembly,
        typeof(HeadlessProblemDetailsOptions).Assembly,
    ];

    /// <summary>
    /// Guarded <c>case ... when ...</c> expressions in <c>HeadlessApiExceptionHandler</c>, each audited with why it is
    /// either framework-guarded or intentionally conditional.
    /// </summary>
    private static readonly HashSet<string> _AuditedWhenGuards = new(StringComparer.Ordinal)
    {
        "_IsCancellationException",
        "_IsDbUpdateConcurrencyException",
        "_IsUniqueConstraintViolation",
        "_IsLockAcquisitionTimeout",
        "FormLimitExceeded.Is",
        "MalformedForm.Is",
        "problemMappings.Value.TryGetMapping",
    };

    [Fact]
    public void should_reject_mapping_every_builtin_api_result_error_subtype()
    {
        var builtinErrors = typeof(ApiResultError)
            .Assembly.GetExportedTypes()
            .Where(type => type is { IsAbstract: false, IsClass: true } && type.IsAssignableTo(typeof(ApiResultError)))
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .ToList();

        builtinErrors.Should().NotBeEmpty();

        var options = new HeadlessProblemDetailsOptions();
        var mapError = typeof(HeadlessProblemDetailsOptions).GetMethod(
            nameof(HeadlessProblemDetailsOptions.MapError),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        foreach (var errorType in builtinErrors)
        {
            var invoke = () => mapError.MakeGenericMethod(errorType).Invoke(options, [StatusCodes.Status400BadRequest]);

            invoke
                .Should()
                .Throw<TargetInvocationException>(
                    $"built-in {errorType.Name} must be rejected by HeadlessProblemDetailsOptions.MapError<T>"
                )
                .WithInnerException<InvalidOperationException>();
        }

        // Verify ApiResultErrorProblemDetails handles every built-in error type in both Create and GetStatusCode.
        var mapperPath = Path.Combine(RepositoryFiles.Root, "src", "Headless.Api", "ApiResultErrorProblemDetails.cs");
        var mapperSource = File.ReadAllText(mapperPath);
        var getStatusCodeIndex = mapperSource.IndexOf("public static int? GetStatusCode(", StringComparison.Ordinal);
        getStatusCodeIndex.Should().BePositive();
        var createSection = mapperSource[..getStatusCodeIndex];
        var getStatusCodeSection = mapperSource[getStatusCodeIndex..];

        foreach (var errorType in builtinErrors)
        {
            createSection
                .Should()
                .Contain(
                    $"case {errorType.Name}",
                    $"ApiResultErrorProblemDetails.Create must explicitly handle built-in {errorType.Name}"
                );
            getStatusCodeSection
                .Should()
                .Contain(
                    errorType.Name,
                    $"ApiResultErrorProblemDetails.GetStatusCode must explicitly handle built-in {errorType.Name}"
                );
        }
    }

    [Fact]
    public void should_reject_mapping_every_exception_handled_by_framework_exception_handler()
    {
        var handlerPath = Path.Combine(
            RepositoryFiles.Root,
            "src",
            "Headless.Api",
            "Middlewares",
            "HeadlessApiExceptionHandler.cs"
        );
        var handlerSource = File.ReadAllText(handlerPath);

        var switchMatch = _ExceptionSwitch.Match(handlerSource);
        switchMatch.Success.Should().BeTrue("HeadlessApiExceptionHandler must contain 'switch (exception)'");

        var switchBody = switchMatch.Groups["body"].Value;
        var rawCaseCount = _AnyCaseLine.Count(switchBody);
        var caseMatches = _SwitchCase.Matches(switchBody);
        caseMatches
            .Should()
            .HaveCount(
                rawCaseCount,
                "every 'case' in HeadlessApiExceptionHandler's switch must be recognized by this contract sync test"
            );

        var options = new HeadlessProblemDetailsOptions();
        var mapException = typeof(HeadlessProblemDetailsOptions).GetMethod(
            nameof(HeadlessProblemDetailsOptions.MapException),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        var unconditionalTypes = new List<Type>();

        foreach (Match match in caseMatches)
        {
            var guard = match.Groups["guard"].Value.Trim();

            if (!string.IsNullOrEmpty(guard))
            {
                var guardHead = guard.Split('(')[0].Trim();
                _AuditedWhenGuards
                    .Should()
                    .Contain(
                        guardHead,
                        $"new guarded case '{match.Value.Trim()}' in HeadlessApiExceptionHandler must be audited and reflected in FrameworkMappedExceptions if unconditional"
                    );
                continue;
            }

            var typeName = match.Groups["type"].Value;
            var exceptionType = _ResolveExceptionType(typeName);
            unconditionalTypes.Add(exceptionType);

            var invoke = () =>
                mapException.MakeGenericMethod(exceptionType).Invoke(options, [StatusCodes.Status400BadRequest, null]);

            invoke
                .Should()
                .Throw<TargetInvocationException>(
                    $"framework-handled {exceptionType.Name} must be rejected by HeadlessProblemDetailsOptions.MapException<T>"
                )
                .WithInnerException<InvalidOperationException>();
        }

        unconditionalTypes
            .Should()
            .Contain(
                [
                    typeof(ConflictException),
                    typeof(VersionMismatchException),
                    typeof(PreconditionFailedException),
                    typeof(IfMatchRequiredException),
                    typeof(IfMatchInvalidException),
                    typeof(TooManyRequestsException),
                    typeof(ServiceUnavailableException),
                ],
                "switch parsing must extract the framework exception cases from HeadlessApiExceptionHandler"
            );

        // OperationCanceledException (and TaskCanceledException) are matched via _IsCancellationException.
        var mapOce = () => options.MapException<OperationCanceledException>(StatusCodes.Status400BadRequest);
        var mapTce = () => options.MapException<TaskCanceledException>(StatusCodes.Status400BadRequest);
        mapOce.Should().Throw<InvalidOperationException>();
        mapTce.Should().Throw<InvalidOperationException>();
    }

    private static Type _ResolveExceptionType(string typeName)
    {
        var matches = _ExceptionAssemblies
            .Distinct()
            .SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type =>
                type.IsAssignableTo(typeof(Exception))
                && (
                    string.Equals(type.Name, typeName, StringComparison.Ordinal)
                    || string.Equals(type.FullName, typeName, StringComparison.Ordinal)
                )
            )
            .Distinct()
            .ToList();

        matches
            .Should()
            .ContainSingle(
                $"exception type '{typeName}' from HeadlessApiExceptionHandler must resolve uniquely in the loaded framework assemblies"
            );

        return matches[0];
    }

    [GeneratedRegex(
        @"switch\s*\(\s*exception\s*\)\s*\{(?<body>.*?)\bdefault\s*:",
        RegexOptions.Singleline,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _ExceptionSwitch { get; }

    [GeneratedRegex(@"^\s*case\s+", RegexOptions.Multiline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _AnyCaseLine { get; }

    [GeneratedRegex(
        @"^\s*case\s+(?:not\s+null|(?<type>[A-Za-z_][A-Za-z0-9_.]*)(?:\s+[A-Za-z_][A-Za-z0-9_]*)?)\s*(?:when\s+(?<guard>[^:]+))?\s*:",
        RegexOptions.Multiline,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _SwitchCase { get; }
}
