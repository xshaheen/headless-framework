// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Data.Common;
using Headless.Analyzers;
using Headless.Api;
using Headless.Caching;
using Headless.DistributedLocks;
using Headless.Emails;
using Headless.Features;
using Headless.Mediator;
using Headless.Messaging;
using Headless.Permissions;
using Headless.Primitives;
using Headless.PushNotifications;
using Headless.Settings;
using Headless.Sms;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Tests;

/// <summary>Runs the analyzers over test sources compiled against the real packages.</summary>
internal static class AnalyzerHarness
{
    private const string _Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Caching;
        using Headless.Checks;
        using Headless.DistributedLocks;
        using Headless.Emails;
        using Headless.Features;
        using Headless.Messaging;
        using Headless.Permissions;
        using Headless.Primitives;
        using Headless.PushNotifications;
        using Headless.Settings;
        using Headless.Sms;
        using NSubstitute;

        """;

    public static ImmutableArray<MetadataReference> References { get; } =
        GeneratorCompilation.LoadedAssemblyReferences(
            typeof(Result).Assembly,
            typeof(Headless.Checks.Argument).Assembly,
            typeof(Headless.Primitives.Generator.IPrimitive<>).Assembly,
            typeof(ICache).Assembly,
            typeof(IDistributedLock).Assembly,
            typeof(DistributedLockExtensions).Assembly,
            typeof(Headless.DistributedLocks.SqlServer.SqlServerDistributedLock).Assembly,
            typeof(Microsoft.Data.SqlClient.SqlTransaction).Assembly,
            typeof(Headless.UnitOfWork.IUnitOfWork).Assembly,
            typeof(IEmailSender).Assembly,
            typeof(ISmsSender).Assembly,
            typeof(IPushNotificationService).Assembly,
            typeof(Headless.PushNotifications.Apns.ApnsSendResult).Assembly,
            typeof(Headless.PushNotifications.Firebase.FcmSendResult).Assembly,
            typeof(Permission).Assembly,
            typeof(Setting).Assembly,
            typeof(Feature).Assembly,
            typeof(SignalTopic).Assembly,
            typeof(NSubstitute.Substitute).Assembly,
            typeof(IUnitOfWork).Assembly,
            typeof(UnitOfWorkFactorySqliteExtensions).Assembly,
            typeof(SqliteConnection).Assembly,
            typeof(DbConnection).Assembly,
            typeof(ApiErrorHttpResult).Assembly,
            typeof(ApiActionResult).Assembly,
            typeof(IResult).Assembly,
            typeof(Ok).Assembly,
            typeof(IActionResult).Assembly,
            typeof(ActionResult).Assembly,
            typeof(ISender).Assembly,
            typeof(IEndpointRouteBuilder).Assembly,
            typeof(IEndpointConventionBuilder).Assembly,
            typeof(EndpointRouteBuilderExtensions).Assembly,
            typeof(RouteData).Assembly,
            typeof(TypedResults).Assembly
        );

    /// <summary>Compiles <paramref name="source"/>, which must have no errors.</summary>
    public static CSharpCompilation Compile(string source, CancellationToken cancellationToken)
    {
        var compilation = GeneratorCompilation.Create("Tests.Sources", [("Source.cs", _Prelude + source)], References);

        compilation
            .GetDiagnostics(cancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should()
            .BeEmpty("test sources must compile before the analyzer runs");

        return compilation;
    }

    /// <summary>
    /// Runs the analyzer over a class that holds <paramref name="members"/> beside one member per shape the rules cover.
    /// </summary>
    public static Task<ImmutableArray<Diagnostic>> AnalyzeMembersAsync(
        string members,
        CancellationToken cancellationToken
    )
    {
        return AnalyzeAsync(
            $$"""
            public sealed class Order;

            public abstract class Sample
            {
                protected abstract Result Cancel();
                protected abstract Task<Result> CancelAsync();
                protected abstract Task<Result<Order>> FindAsync();
                protected abstract ValueTask<Result<Order>> LoadAsync();
                protected abstract Task SaveAsync();
                protected abstract Task<int> CountAsync();

                protected static Task RunAsync(Func<Task> operation) => operation();
                protected static void Run(Action operation) => operation();

                {{members}}
            }
            """,
            cancellationToken
        );
    }

    public static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        CancellationToken cancellationToken,
        DiagnosticAnalyzer? analyzer = null
    )
    {
        var diagnostics = await Compile(source, cancellationToken)
            .WithAnalyzers(
                analyzer is null
                    ?
                    [
                        new IgnoredResultAnalyzer(),
                        new HiddenBlockFailureAnalyzer(),
                        new RawResultEndpointAnalyzer(),
                        new TypedKeyAnalyzer(),
                        new LoneValidationRuleAnalyzer(),
                    ]
                    : [analyzer]
            )
            .GetAnalyzerDiagnosticsAsync(cancellationToken);

        return [.. diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceSpan.Start)];
    }
}
