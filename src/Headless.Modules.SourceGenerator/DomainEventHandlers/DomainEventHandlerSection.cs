// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.DomainEventHandlers;

/// <summary>Registers every domain event handler of the project, with a route from its event to it.</summary>
internal sealed class DomainEventHandlerSection : ModuleSection
{
    private const string _Name = "DomainEventHandlers";
    private const string _FactKind = "domain-event-handler";
    private const string _Runtime = "global::Headless.Domain.SetupDomainEventDispatcher";

    public override string Name => _Name;

    public override ImmutableArray<RoleInterface> Roles =>
        [new("Headless.Domain", "IDomainEventHandler`1", IsConstructed: true, DomainEventHandler.Parse)];

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context) =>
        context
            .RolesOf<DomainEventHandler>()
            .Combine(context.AssemblyName)
            .Select(static (source, _) => _Create(source.Right, source.Left));

    private static SectionOutput _Create(string assemblyName, EquatableArray<DomainEventHandler> all)
    {
        if (all.Count == 0)
        {
            return SectionOutput.Empty;
        }

        // The file order decides nothing. The dispatcher sorts the handlers of an event itself.
        var ordered = all.OrderBy(handler => handler.PayloadTypeName, StringComparer.Ordinal)
            .ThenBy(handler => handler.TypeName, StringComparer.Ordinal)
            .ToList();
        var bases = new HashSet<string>(ordered.SelectMany(handler => handler.Bases), StringComparer.Ordinal);
        var registered = new List<DomainEventHandler>();
        var diagnostics = new List<DiagnosticInfo>();

        foreach (var handler in ordered)
        {
            if (_Validate(handler, bases.Contains(handler.TypeName)) is { } diagnostic)
            {
                diagnostics.Add(diagnostic);
            }
            else if (handler.Kind is DomainEventHandlerKind.OneEvent or DomainEventHandlerKind.EveryEvent)
            {
                registered.Add(handler);
            }
        }

        // A handler that failed a rule still gives the project its module, so the rule is the only error to fix. A warning
        // is about a class that its author registers by hand, and a module for it alone would register nothing.
        var hasModule =
            registered.Count > 0
            || diagnostics.Exists(diagnostic => diagnostic.Descriptor.DefaultSeverity is DiagnosticSeverity.Error);

        return new SectionOutput(
            hasModule ? _Write(assemblyName, registered) : null,
            registered.Select(_FactOf).ToEquatableArray(),
            // A class that handles several events breaks a rule about itself once.
            diagnostics.Distinct().ToEquatableArray()
        );
    }

    private static DiagnosticInfo? _Validate(DomainEventHandler handler, bool isBase)
    {
        return handler.Kind switch
        {
            DomainEventHandlerKind.Generic when !isBase => _Report(
                DiagnosticDescriptors.GenericDomainEventHandler,
                handler,
                "generated code has no type arguments for it"
            ),
            // Registering it would run it beside each class derived from it, which nobody who wrote a base class wants.
            DomainEventHandlerKind.EveryEvent when isBase => _Report(
                DiagnosticDescriptors.GenericDomainEventHandler,
                handler,
                "another handler derives from it, so it can be a base class or a handler of every event"
            ),
            DomainEventHandlerKind.Struct => _Report(
                DiagnosticDescriptors.StructDomainEvent,
                handler,
                _Display(handler.Culprit)
            ),
            DomainEventHandlerKind.Inaccessible => _Report(
                DiagnosticDescriptors.InaccessibleDomainEventHandler,
                handler,
                _Display(handler.Culprit)
            ),
            DomainEventHandlerKind.AbstractEvent => _Report(
                DiagnosticDescriptors.AbstractDomainEvent,
                handler,
                _Display(handler.Culprit)
            ),
            // As the base of other handlers it needs no registration of its own.
            DomainEventHandlerKind.Decorator when !isBase => _Report(
                DiagnosticDescriptors.DecoratorDomainEventHandler,
                handler,
                _Display(handler.Culprit)
            ),
            _ => null,
        };
    }

    private static DiagnosticInfo _Report(DiagnosticDescriptor descriptor, DomainEventHandler handler, string detail) =>
        new(descriptor, handler.Location, new[] { _Display(handler.TypeName), detail }.ToEquatableArray());

    private static string _Display(string typeName) => typeName.Replace("global::", "");

    private static ModuleFact _FactOf(DomainEventHandler handler) =>
        handler.Kind is DomainEventHandlerKind.EveryEvent
            ? new ModuleFact(_FactKind, _OpenNameOf(handler))
            : new ModuleFact(_FactKind, handler.TypeName, RelatedTypeName: handler.PayloadTypeName);

    // H<T> as typeof takes it: H<>. The class has one type parameter, and nothing that contains it has any.
    private static string _OpenNameOf(DomainEventHandler handler) =>
        handler.TypeName.Substring(0, handler.TypeName.LastIndexOf('<')) + "<>";

    private static string _Write(string assemblyName, List<DomainEventHandler> handlers)
    {
        var writer = ModuleSource.OpenSection(assemblyName, _Name);

        foreach (var handler in handlers)
        {
            writer.AppendLine(
                handler.Kind is DomainEventHandlerKind.EveryEvent
                    ? $"{_Runtime}.AddDomainEventHandler(services, typeof({_OpenNameOf(handler)}));"
                    : $"{_Runtime}.AddDomainEventHandler<{handler.PayloadTypeName}, {handler.TypeName}>(services);"
            );
        }

        writer.CloseBracket();
        writer.CloseBracket();
        writer.CloseBracket();

        return writer.ToString();
    }
}
