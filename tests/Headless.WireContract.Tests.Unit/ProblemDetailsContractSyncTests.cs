// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.RegularExpressions;
using Headless;
using Headless.Api;
using Headless.DistributedLocks;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using ValidationException = FluentValidation.ValidationException;

namespace Tests;

/// <summary>
/// Keeps <see cref="HeadlessProblemDetailsOptions"/> and <c>HeadlessApiExceptionHandler</c> in lockstep, so an exception
/// the framework starts to handle cannot stay mappable by an application. The error kinds need no such test: the
/// compiler checks that each has a status, because <see cref="Error"/> is closed, and a mapping refuses every type of its
/// assembly.
/// </summary>
public sealed partial class ProblemDetailsContractSyncTests : TestBase
{
    private static readonly Assembly[] _ExceptionAssemblies =
    [
        typeof(Exception).Assembly,
        typeof(ConflictException).Assembly,
        typeof(IfMatchRequiredException).Assembly,
        typeof(MissingTenantContextException).Assembly,
        typeof(LockAcquisitionTimeoutException).Assembly,
        typeof(ValidationException).Assembly,
        typeof(BadHttpRequestException).Assembly,
        typeof(HeadlessProblemDetailsOptions).Assembly,
    ];

    /// <summary>
    /// Guarded <c>case ... when ...</c> expressions in <c>HeadlessApiExceptionHandler</c>, each audited with why it is
    /// either framework-guarded or intentionally conditional.
    /// </summary>
    private static readonly HashSet<string> _AuditedWhenGuards =
    [
        with(StringComparer.Ordinal),
        "httpContext.RequestAborted.IsCancellationRequested && _IsCancellationException",
        // A VersionMismatchException that sent no If-Match tag falls through to the IHasError case.
        "_SentIfMatchTag",
        "_IsDbUpdateConcurrencyException",
        "_IsUniqueConstraintViolation",
        "_IsTransactionConflict",
        // Runs after the application's mappings, so a mapping of the driver's exception, or of one wrapping it, wins.
        "RelationalFaults.IsClientTimeout",
        "FormLimitExceeded.Is",
        "MalformedForm.Is",
        "problemMappings.Value.TryGetMapping",
    ];

    [Fact]
    public void should_reject_mapping_every_exception_handled_by_framework_exception_handler()
    {
        var handlerPath = RepositoryFiles.FullPath("src/Headless.Api/Middlewares/HeadlessApiExceptionHandler.cs");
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

            foreach (var exceptionType in _ResolveExceptionTypes(match.Groups["type"].Value))
            {
                unconditionalTypes.Add(exceptionType);

                var invoke = () =>
                    mapException
                        .MakeGenericMethod(exceptionType)
                        .Invoke(options, [StatusCodes.Status400BadRequest, null]);

                invoke
                    .Should()
                    .Throw<TargetInvocationException>(
                        $"framework-handled {exceptionType.Name} must be rejected by HeadlessProblemDetailsOptions.MapException<T>"
                    )
                    .WithInnerException<InvalidOperationException>();
            }
        }

        unconditionalTypes
            .Should()
            .Contain(
                [
                    typeof(ErrorException),
                    typeof(NotFoundException),
                    typeof(ValidationFailedException),
                    typeof(ForbiddenException),
                    typeof(UnauthenticatedException),
                    typeof(ConflictException),
                    typeof(VersionMismatchException),
                    typeof(MissingTenantContextException),
                    typeof(LockAcquisitionTimeoutException),
                    typeof(PreconditionFailedException),
                    typeof(IfMatchRequiredException),
                    typeof(IfMatchInvalidException),
                    typeof(RateLimitedException),
                    typeof(UnavailableException),
                ],
                "switch parsing must extract the framework exception cases from HeadlessApiExceptionHandler"
            );

        // OperationCanceledException (and TaskCanceledException) are matched via _IsCancellationException.
        var mapOce = () => options.MapException<OperationCanceledException>(StatusCodes.Status400BadRequest);
        var mapTce = () => options.MapException<TaskCanceledException>(StatusCodes.Status400BadRequest);
        mapOce.Should().Throw<InvalidOperationException>();
        mapTce.Should().Throw<InvalidOperationException>();
    }

    private static List<Type> _ResolveExceptionTypes(string typeName)
    {
        var exceptionTypes = _ExceptionAssemblies
            .Distinct()
            .SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type => type.IsAssignableTo(typeof(Exception)));

        // The one case on an interface handles every exception type that carries an error.
        if (string.Equals(typeName, nameof(IHasError), StringComparison.Ordinal))
        {
            return [.. exceptionTypes.Where(type => type.IsAssignableTo(typeof(IHasError)))];
        }

        var matches = exceptionTypes
            .Where(type =>
                string.Equals(type.Name, typeName, StringComparison.Ordinal)
                || string.Equals(type.FullName, typeName, StringComparison.Ordinal)
            )
            .ToList();

        matches
            .Should()
            .ContainSingle(
                $"exception type '{typeName}' from HeadlessApiExceptionHandler must resolve uniquely in the loaded framework assemblies"
            );

        return matches;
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
