// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.RequestHandlers;

/// <summary>Registers every request handler of the project with the mediator.</summary>
internal sealed class RequestHandlerSection : ModuleSection
{
    /// <summary>One fact for each request a class handles. Its related type is the closed handler interface.</summary>
    public const string FactKind = "request-handler";

    private const string _Name = "RequestHandlers";
    private const string _Namespace = "Headless.Mediator";
    private const string _Runtime = "global::Headless.Mediator.SetupMediator";

    public override string Name => _Name;

    public override ImmutableArray<RoleInterface> Roles =>
        [
            new(_Namespace, "IRequestHandler`1", IsConstructed: true, RequestHandler.Parse),
            new(_Namespace, "IRequestHandler`2", IsConstructed: true, RequestHandler.Parse),
        ];

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context) =>
        context
            .RolesOf<RequestHandler>()
            .Combine(context.AssemblyName)
            .Select(static (source, _) => _Create(source.Right, source.Left));

    private static SectionOutput _Create(string assemblyName, EquatableArray<RequestHandler> all)
    {
        if (all.Count == 0)
        {
            return SectionOutput.Empty;
        }

        // The file order decides nothing: handlers register, and are reported, in the ordinal order of their names.
        var ordered = all.OrderBy(handler => handler.RequestTypeName, StringComparer.Ordinal)
            .ThenBy(handler => handler.ResponseTypeName, StringComparer.Ordinal)
            .ThenBy(handler => handler.TypeName, StringComparer.Ordinal)
            .ToList();
        var bases = new HashSet<string>(ordered.SelectMany(handler => handler.Bases), StringComparer.Ordinal);
        var registered = new List<RequestHandler>();
        var diagnostics = new List<DiagnosticInfo>();

        foreach (var handler in ordered)
        {
            // The order puts two handlers of one request beside each other.
            var previous = registered.Count == 0 ? null : registered[registered.Count - 1];

            if (_Validate(handler, previous, bases) is { } diagnostic)
            {
                diagnostics.Add(diagnostic);
            }
            else if (handler.Kind is RequestHandlerKind.Registrable)
            {
                registered.Add(handler);
            }
        }

        // A handler that failed a rule still gives the project its module, so the rule is the only error to fix.
        var declaresHandler = ordered.Exists(handler => handler.Kind is not RequestHandlerKind.Generic);

        return new SectionOutput(
            declaresHandler ? _Write(assemblyName, registered) : null,
            registered
                .Select(handler => new ModuleFact(
                    FactKind,
                    handler.TypeName,
                    RelatedTypeName: $"global::{_Namespace}.IRequestHandler<{handler.RequestTypeName}{(handler.ResponseTypeName is null ? "" : ", " + handler.ResponseTypeName)}>"
                ))
                .ToEquatableArray(),
            // A class that handles several requests breaks a rule about itself once.
            diagnostics.Distinct().ToEquatableArray()
        );
    }

    private static DiagnosticInfo? _Validate(RequestHandler handler, RequestHandler? previous, HashSet<string> bases)
    {
        return handler.Kind switch
        {
            RequestHandlerKind.Generic => bases.Contains(handler.TypeName)
                ? null
                : _Report(DiagnosticDescriptors.GenericRequestHandler, handler),
            RequestHandlerKind.Struct => _Report(
                DiagnosticDescriptors.StructRequest,
                handler,
                TypeNameText.Display(handler.Culprit)
            ),
            RequestHandlerKind.Inaccessible => _Report(
                DiagnosticDescriptors.InaccessibleRequestHandler,
                handler,
                TypeNameText.Display(handler.Culprit)
            ),
            _ => previous is not null && _SameRequest(previous, handler)
                ? _Report(
                    DiagnosticDescriptors.DuplicateRequestHandler,
                    handler,
                    TypeNameText.Display(handler.RequestTypeName),
                    TypeNameText.Display(previous.TypeName)
                )
                : null,
        };
    }

    private static bool _SameRequest(RequestHandler left, RequestHandler right) =>
        string.Equals(left.RequestTypeName, right.RequestTypeName, StringComparison.Ordinal)
        && string.Equals(left.ResponseTypeName, right.ResponseTypeName, StringComparison.Ordinal);

    private static DiagnosticInfo _Report(
        DiagnosticDescriptor descriptor,
        RequestHandler handler,
        params string[] details
    ) => new(descriptor, handler.Location, details.Prepend(TypeNameText.Display(handler.TypeName)).ToEquatableArray());

    private static string _Write(string assemblyName, List<RequestHandler> handlers)
    {
        var writer = ModuleSource.OpenSection(assemblyName, _Name);

        foreach (var handler in handlers)
        {
            var response = handler.ResponseTypeName is null ? "" : handler.ResponseTypeName + ", ";

            writer.AppendLine(
                $"{_Runtime}.AddRequestHandler<{handler.RequestTypeName}, {response}{handler.TypeName}>(services);"
            );
        }

        writer.CloseBracket();
        writer.CloseBracket();
        writer.CloseBracket();

        return writer.ToString();
    }
}
