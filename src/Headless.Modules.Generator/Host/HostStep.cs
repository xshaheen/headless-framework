// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.Generator.Host;

/// <summary>
/// Checks what a host and all its references declare together, in the build of the host. It runs in an executable that is
/// no test project and that puts modules together or calls <c>UseHeadless()</c>; a library is one part of a host that this
/// build cannot see.
/// </summary>
/// <remarks>
/// The references are read again on every edit, because any edit gives a new compilation. The read is equal between edits,
/// so everything after it stays cached. No finding has a location, because its cause is in a compiled reference.
/// </remarks>
internal static class HostStep
{
    // The .NET SDK and the test frameworks set the first one, and a project on Microsoft.Testing.Platform the second.
    private static readonly string[] _TestProjectProperties =
    [
        "build_property.IsTestProject",
        "build_property.IsTestingPlatformApplication",
    ];

    /// <summary>The assembly that declares <c>UseHeadless()</c>.</summary>
    private const string _PipelineAssembly = "Headless.Api.ServiceDefaults";

    /// <summary>The checks, in the order they report. A new check is one entry here.</summary>
    internal static ImmutableArray<HostCheck> Checks { get; } =
    [
        new OwnerCheck(),
        new ForgottenModuleCheck(),
        new UnhandledRequestCheck(),
        new FactFormatCheck(),
        new TwoTopicsCheck(),
        new UnconsumedTopicCheck(),
        new MissingTopicCheck(),
    ];

    private static readonly ImmutableHashSet<string> _FactKinds =
    [
        with(StringComparer.Ordinal),
        HostFactKinds.ModuleAdded,
        .. Checks.SelectMany(check => check.FactKinds),
    ];

    /// <summary>Tracking names of the pipeline steps; tests assert these stay cached on unrelated edits.</summary>
    internal static class TrackingNames
    {
        public const string HostReferences = nameof(HostReferences);
        public const string HostAssemblies = nameof(HostAssemblies);
        public const string HostPipeline = nameof(HostPipeline);
        public const string HostExemptions = nameof(HostExemptions);
        public const string HostReport = nameof(HostReport);
        public const string HostDiagnostics = nameof(HostDiagnostics);
    }

    /// <param name="context">The generator's context.</param>
    /// <param name="own">What the project states about itself.</param>
    public static void Register(
        IncrementalGeneratorInitializationContext context,
        IncrementalValueProvider<HostProject> own
    )
    {
        // The property that makes this a test project, or null. A test project adds the modules it tests, and never all of
        // them.
        var testProperty = context.AnalyzerConfigOptionsProvider.Select(
            static (options, _) =>
                Array.Find(_TestProjectProperties, property =>
                    options.GlobalOptions.TryGetValue(property, out var value)
                    && bool.TryParse(value, out var isTrue)
                    && isTrue
                )
        );

        // Null in a project that cannot be a host.
        var references = context
            .CompilationProvider.Join(testProperty)
            .Select(
                static (source, cancellationToken) =>
                    source.Right is null
                    && source.Left.Options.OutputKind
                        is OutputKind.ConsoleApplication
                            or OutputKind.WindowsApplication
                            or OutputKind.WindowsRuntimeApplication
                        ? HostProjectReader.Read(source.Left, _FactKinds, cancellationToken)
                        : null
            )
            .WithTrackingName(TrackingNames.HostReferences);

        // A module may matter only beside a package that states no facts, so the names of all references are kept.
        var assemblies = context
            .CompilationProvider.Join(references)
            .Select(
                static (source, _) =>
                    source.Right is null
                        ? EquatableArray<string>.Empty
                        : source.Left.ReferencedAssemblyNames.Select(assembly => assembly.Name).ToEquatableArray()
            )
            .WithTrackingName(TrackingNames.HostAssemblies);

        // By name, so no edit binds a call for it. The reference that declares the method tells it from an application's
        // own method of that name. Null in a project without the call.
        var pipeline = context
            .SyntaxProvider.CreateSyntaxProvider(
                static (node, _) =>
                    node is InvocationExpressionSyntax call
                    && SyntaxNames.MethodOf(call)?.Identifier.ValueText is "UseHeadless",
                static (_, _) => "UseHeadless"
            )
            .CollectEquatable()
            .Select(static (calls, _) => calls.Count > 0 ? calls[0] : null)
            .WithTrackingName(TrackingNames.HostPipeline);

        var located = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                HostExemption.AttributeMetadataName,
                static (node, _) => node is CompilationUnitSyntax,
                HostExemption.Parse
            )
            .SelectMany(static (exemptions, _) => exemptions)
            .CollectEquatable()
            .WithTrackingName(TrackingNames.HostExemptions);

        // Its own step, so an edit that only moves an exemption checks nothing again.
        var exemptions = located.Select(
            static (exemptions, _) => exemptions.Select(located => located.Exemption).ToEquatableArray()
        );

        var report = own.Join(references)
            .Join(assemblies)
            .Join(pipeline)
            .Join(exemptions)
            .Select(
                static (source, _) =>
                    _Check(
                        source.Left.Left.Left.Left,
                        source.Left.Left.Left.Right,
                        source.Left.Left.Right,
                        source.Left.Right,
                        source.Right
                    )
            )
            .WithTrackingName(TrackingNames.HostReport);

        context.RegisterDiagnosticsOutput(
            report
                .Join(located)
                .Select(
                    static (source, _) =>
                        source.Left.Findings.Concat(_Locate(source.Left.Mistakes, source.Right)).ToEquatableArray()
                )
                .WithTrackingName(TrackingNames.HostDiagnostics)
        );
    }

    private static HostReport _Check(
        HostProject own,
        EquatableArray<HostProject>? references,
        EquatableArray<string> assemblies,
        string? pipeline,
        EquatableArray<HostExemption> exemptions
    )
    {
        var host = references is null
            ? null
            : new HostModel(
                own,
                references,
                assemblies,
                servesRequests: pipeline is not null && assemblies.Contains(_PipelineAssembly, StringComparer.Ordinal)
            );

        if (host is null or { AddsModules: false, ServesRequests: false })
        {
            return exemptions.Count == 0
                ? HostReport.Empty
                : HostReport.Empty with
                {
                    Mistakes = exemptions
                        .Select(exemption => new ExemptionMistake(
                            exemption,
                            "the host checks do not run in this project, which neither adds a module nor calls UseHeadless(), is a library, or is a test project; delete the line"
                        ))
                        .ToEquatableArray(),
                };
        }

        var findings = new List<DiagnosticInfo>();
        var used = new HashSet<HostExemption>();

        // An application that adds no module may do its own wiring, such as a stub in place of ISender, so only the missing
        // modules are certain.
        foreach (var check in host.AddsModules ? Checks : Checks.Where(check => check is ForgottenModuleCheck))
        {
            foreach (var finding in check.Run(host))
            {
                var exempted = exemptions.Where(exemption => exemption.Covers(check.Rule.Id, finding.Subject)).ToList();

                if (exempted.Count == 0)
                {
                    findings.Add(
                        new DiagnosticInfo(
                            check.Rule,
                            Location: null,
                            finding.Arguments.Append(finding.Subject.ExemptionFrom(check.Rule.Id)).ToEquatableArray()
                        )
                    );
                }

                used.UnionWith(exempted);
            }
        }

        return new HostReport(
            findings.ToEquatableArray(),
            exemptions
                .Select(exemption =>
                    _ProblemOf(exemption, used.Contains(exemption), host) is { } problem
                        ? new ExemptionMistake(exemption, problem)
                        : null
                )
                .OfType<ExemptionMistake>()
                .ToEquatableArray()
        );
    }

    private static string? _ProblemOf(HostExemption exemption, bool isUsed, HostModel host)
    {
        if (!Checks.Any(check => string.Equals(check.Rule.Id, exemption.Check, StringComparison.Ordinal)))
        {
            return $"no host check has that ID, only {string.Join(", ", Checks.Select(check => check.Rule.Id))}; correct the ID or delete the line";
        }

        if (!exemption.HasReason)
        {
            return "its reason is empty; say why the finding is deliberate, or delete the line";
        }

        // A check says less when it cannot read every reference, so an unused exemption may be needed in the next build.
        return isUsed || host.UnreadableProjects.Length > 0
            ? null
            : "the check reports nothing of that name; delete the line, or it hides the next mistake there";
    }

    private static IEnumerable<DiagnosticInfo> _Locate(
        EquatableArray<ExemptionMistake> mistakes,
        EquatableArray<LocatedExemption> located
    ) =>
        mistakes
            .Distinct()
            .SelectMany(
                mistake => located.Where(exemption => exemption.Exemption == mistake.Exemption),
                static (mistake, exemption) =>
                    new DiagnosticInfo(
                        HostDiagnosticDescriptors.MistakenExemption,
                        exemption.Location,
                        new EquatableArray<string>([
                            mistake.Exemption.Subject.Name,
                            mistake.Exemption.Check,
                            mistake.Problem,
                        ])
                    )
            );
}
