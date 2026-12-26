// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.RequestHandlers;
using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>Turns what a project adds, sends, and handles by hand into the facts it states.</summary>
internal static class ProjectUses
{
    /// <param name="uses">What the scan found.</param>
    /// <param name="module">The fully qualified name of the project's own module, or <see langword="null"/>.</param>
    /// <param name="registered">What the sections state.</param>
    /// <param name="unregistered">
    /// The handlers of a project that turned its module off. Somebody has to register each one, and this build cannot
    /// always see where, so the request counts as handled.
    /// </param>
    public static EquatableArray<ModuleFact> ToFacts(
        EquatableArray<ProjectUse> uses,
        string? module,
        EquatableArray<ModuleFact> registered,
        EquatableArray<RequestHandler> unregistered
    )
    {
        var facts = uses.Select(use =>
                ((use.IsOwnModule ? module : null) ?? use.TypeName) is { } name ? new ModuleFact(use.Kind, name) : null
            )
            .OfType<ModuleFact>()
            .Concat(
                unregistered
                    .Where(handler => handler.IsRequestAccessible)
                    .Select(handler => new ModuleFact(HostFactKinds.RequestHandled, handler.RequestTypeName))
            )
            .Distinct()
            .ToList();

        if (facts.Count == 0)
        {
            return EquatableArray<ModuleFact>.Empty;
        }

        // A send counts only where the project's own module does, so a request the project handles needs no fact.
        var handled = new HashSet<string?>(
            registered
                .Where(fact => fact.Kind is RequestHandlerSection.FactKind)
                .Select(fact => TypeNameText.FirstArgumentOf(fact.RelatedTypeName))
                .Concat(
                    facts.Where(fact => fact.Kind is HostFactKinds.RequestHandled).Select(fact => fact.SubjectTypeName)
                ),
            StringComparer.Ordinal
        );

        return facts
            .Where(fact => fact.Kind is not HostFactKinds.RequestSent || !handled.Contains(fact.SubjectTypeName))
            .OrderBy(fact => fact.Kind, StringComparer.Ordinal)
            .ThenBy(fact => fact.SubjectTypeName, StringComparer.Ordinal)
            .ToEquatableArray();
    }
}
