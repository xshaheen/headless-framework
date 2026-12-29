// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.RegularExpressions;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Tests;

/// <summary>
/// No code between a caller's <c>RunAsync</c> and its block may use a lambda that captures: it costs every call a
/// closure and a delegate. The compiler names a lambda's method after the method that contains it and puts one that
/// captures outside its shared holder, so the check reads those names. Unlike a count of allocated bytes, that does not
/// depend on what the runtime optimizes.
/// </summary>
public sealed partial class RunAsyncClosureTests : TestBase
{
    private const BindingFlags _Declared =
        BindingFlags.Instance
        | BindingFlags.Static
        | BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.DeclaredOnly;

    [Theory]
    // A rehearsal runs only in Development and Test.
    [InlineData(typeof(UnitOfWorkRunner), "_RehearseAsync", "_RunRehearsedAsync")]
    // Each attempt opens a connection, which costs more than the lambdas around the caller's delegates.
    [InlineData(typeof(DbConnectionUnitOfWorkDriver<>), "RunPerAttemptConnectionAsync")]
    // Both run once per host.
    [InlineData(typeof(UnitOfWorkFactory), ".ctor", "Dispose")]
    [InlineData(typeof(UnitOfWorkFactoryEntityFrameworkExtensions))]
    [InlineData(typeof(DbContextReplayGuard))]
    [InlineData(typeof(EfUnitOfWorkExecutionStrategy))]
    [InlineData(typeof(EfConflictReplayExecutionStrategy))]
    [InlineData(typeof(ResiliencePipelineUnitOfWorkExecutionStrategy))]
    public void should_capture_nothing_on_the_way_to_the_block(Type type, params string[] allowed)
    {
        var capturing = _WithNestedTypes(type)
            .Where(static declaring =>
                !declaring.Name.StartsWith("<>c", StringComparison.Ordinal)
                || declaring.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal)
            )
            .SelectMany(static declaring => declaring.GetMethods(_Declared))
            .Select(static method => _LambdaName.Match(method.Name))
            .Where(static match => match.Success)
            .Select(static match => match.Groups["container"].Value)
            .Distinct(StringComparer.Ordinal);

        capturing
            .Should()
            .BeEquivalentTo(allowed, "a new one allocates on every call: pass its values through a struct or a state");
    }

    private static IEnumerable<Type> _WithNestedTypes(Type type) =>
        type.GetNestedTypes(_Declared).SelectMany(_WithNestedTypes).Prepend(type);

    [GeneratedRegex("^<(?<container>[^>]+)>b__", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex _LambdaName { get; }
}
