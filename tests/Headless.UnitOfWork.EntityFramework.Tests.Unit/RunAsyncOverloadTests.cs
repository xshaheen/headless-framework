// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Polly.Retry;

namespace Tests;

/// <summary>
/// Which <c>RunAsync</c> overload a call binds to, for every resource that has the state form. An overload that takes any
/// type as its state is a candidate for every call, so each existing spelling must keep its overload and none may become
/// ambiguous.
/// </summary>
public sealed class RunAsyncOverloadTests : TestBase
{
    private const string _Plain = "operation,cancellationToken";
    private const string _Isolation = "operation,isolation,cancellationToken";
    private const string _Scope = "operation,scopeOption,cancellationToken";
    private const string _ScopeIsolation = "operation,scopeOption,isolation,cancellationToken";
    private const string _Retry = "operation,isolation,retry,cancellationToken";
    private const string _State = "state,operation,cancellationToken";

    private static readonly (string Arguments, string Parameters, int TypeArguments)[] _Forms =
    [
        .. new[]
        {
            ("block", 0),
            ("resultBlock", 1),
            ("BlockGroup", 0),
            ("ResultGroup", 1),
            ("(unit, ct) => Task.CompletedTask", 0),
            ("(unit, ct) => throw new NotSupportedException()", 0),
            ("(IUnitOfWork unit, CancellationToken ct) => Task.CompletedTask", 0),
            ("async (IUnitOfWork unit, CancellationToken ct) => { await Task.Yield(); return 1; }", 1),
        }.SelectMany(static block =>
            new (string, string, int)[]
            {
                (block.Item1, _Plain, block.Item2),
                ($"{block.Item1}, token", _Plain, block.Item2),
                ($"{block.Item1}, default", _Plain, block.Item2),
                ($"{block.Item1}, default, default", _Isolation, block.Item2),
                ($"{block.Item1}, default, token", _Isolation, block.Item2),
                ($"{block.Item1}, IsolationLevel.Serializable", _Isolation, block.Item2),
                ($"{block.Item1}, UnitOfWorkScopeOption.RejectAmbient", _Scope, block.Item2),
                (
                    $"{block.Item1}, UnitOfWorkScopeOption.RejectAmbient, IsolationLevel.Serializable, token",
                    _ScopeIsolation,
                    block.Item2
                ),
            }
        ),
        ("5, static (unit, state, ct) => Task.CompletedTask", _State, 1),
        ("5, static async (unit, state, ct) => await Task.Yield(), token", _State, 1),
        ("5, static (unit, state, ct) => Task.FromResult(state)", _State, 2),
        ("(5, name), static async (unit, state, ct) => { await Task.Yield(); return state.name; }, token", _State, 2),
        ("5, static (unit, state, ct) => throw new NotSupportedException()", _State, 1),
        ("5, stateBlock, default", _State, 1),
        ("5, stateResultBlock, token", _State, 2),
        ("5, StateGroup", _State, 1),
        ("5, StateResultGroup, token", _State, 2),
        ("operation: block, cancellationToken: token", _Plain, 0),
        ("operation: resultBlock, isolation: IsolationLevel.Snapshot", _Isolation, 1),
        ("state: 5, operation: stateBlock", _State, 1),
        // The state is itself a block, a token, or the resource, which the other overloads also take first.
        ("block, static (unit, inner, ct) => inner(unit, ct)", _State, 1),
        ("token, static (unit, outer, ct) => Task.CompletedTask", _State, 1),
        ("resource, static (unit, same, ct) => Task.FromResult(same.ToString())", _State, 2),
    ];

    // Only a context takes a retry policy: a caller's connection never replays.
    private static readonly (string Arguments, string Parameters, int TypeArguments)[] _ContextForms =
    [
        ("block, IsolationLevel.Serializable, null", _Retry, 0),
        ("block, default, retry: null, token", _Retry, 0),
        ("resultBlock, IsolationLevel.Serializable, null, token", _Retry, 1),
        ("async (unit, ct) => { await Task.Yield(); return 1; }, IsolationLevel.Serializable, null", _Retry, 1),
    ];

    [Theory]
    [InlineData(typeof(DbContext))]
    [InlineData(typeof(NpgsqlConnection))]
    [InlineData(typeof(SqlConnection))]
    [InlineData(typeof(SqliteConnection))]
    public void should_bind_every_call_to_one_overload(Type resource)
    {
        var forms = resource == typeof(DbContext) ? [.. _Forms, .. _ContextForms] : _Forms;
        var calls = string.Join(
            Environment.NewLine,
            forms.Select(static form => $"_ = factory.RunAsync(resource, {form.Arguments});")
        );
        var compilation = GeneratorCompilation.Create(
            "Tests.Sources",
            [
                (
                    "Source.cs",
                    $$"""
                    using System;
                    using System.Data;
                    using System.Threading;
                    using System.Threading.Tasks;
                    using Headless.UnitOfWork;

                    public static class Calls
                    {
                        public static void All(
                            IUnitOfWorkFactory factory,
                            {{resource.FullName}} resource,
                            Func<IUnitOfWork, CancellationToken, Task> block,
                            Func<IUnitOfWork, CancellationToken, Task<int>> resultBlock,
                            Func<IUnitOfWork, int, CancellationToken, Task> stateBlock,
                            Func<IUnitOfWork, int, CancellationToken, Task<int>> stateResultBlock,
                            string name,
                            CancellationToken token
                        )
                        {
                            {{calls}}
                        }

                        private static Task BlockGroup(IUnitOfWork unit, CancellationToken ct) => Task.CompletedTask;

                        private static Task<int> ResultGroup(IUnitOfWork unit, CancellationToken ct) => Task.FromResult(1);

                        private static Task StateGroup(IUnitOfWork unit, int state, CancellationToken ct) => Task.CompletedTask;

                        private static Task<int> StateResultGroup(IUnitOfWork unit, int state, CancellationToken ct) => Task.FromResult(state);
                    }
                    """
                ),
            ],
            GeneratorCompilation.LoadedAssemblyReferences(
                typeof(IUnitOfWork).Assembly,
                typeof(UnitOfWorkScopeOption).Assembly,
                typeof(RetryStrategyOptions).Assembly,
                typeof(UnitOfWorkFactoryEntityFrameworkExtensions).Assembly,
                typeof(UnitOfWorkFactoryPostgreSqlExtensions).Assembly,
                typeof(UnitOfWorkFactorySqlServerExtensions).Assembly,
                typeof(UnitOfWorkFactorySqliteExtensions).Assembly,
                resource.Assembly
            )
        );

        compilation
            .GetDiagnostics(AbortToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should()
            .BeEmpty();

        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var bound = tree.GetRoot(AbortToken)
            .DescendantNodes()
            .OfType<AssignmentExpressionSyntax>()
            .Select(assignment => (IMethodSymbol)model.GetSymbolInfo(assignment.Right, AbortToken).Symbol!)
            .Select(static method =>
                (string.Join(',', method.Parameters.Skip(1).Select(static p => p.Name)), method.TypeArguments.Length)
            );

        bound.Should().Equal(forms.Select(static form => (form.Parameters, form.TypeArguments)));
    }
}
