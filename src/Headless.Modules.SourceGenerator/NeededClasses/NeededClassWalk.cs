// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.Registrations;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.NeededClasses;

/// <summary>
/// Walks from the classes with a role to every class of the project they need, and decides once per class whether the
/// module registers it, reports it, or leaves it to whoever registered it by hand.
/// </summary>
internal sealed class NeededClassWalk
{
    private readonly Compilation _compilation;
    private readonly Func<INamedTypeSymbol, bool> _hasRole;
    private readonly ILookup<string, HandRegistration> _byHand;
    private readonly HashSet<string> _held;
    private readonly PlainClassRule _rule;
    private readonly CancellationToken _cancellationToken;
    private readonly HashSet<string> _seen = [with(StringComparer.Ordinal)];
    private readonly Queue<(string ClassName, string NeededBy)> _queue = new();
    private readonly List<NeededClass> _found = [];

    private NeededClassWalk(
        Compilation compilation,
        Func<INamedTypeSymbol, bool> hasRole,
        EquatableArray<HandRegistration> handRegistrations,
        EquatableArray<string> held,
        CancellationToken cancellationToken
    )
    {
        _compilation = compilation;
        _hasRole = hasRole;
        _byHand = handRegistrations.ToLookup(registration => registration.ClassName, StringComparer.Ordinal);
        _held = new HashSet<string>(held, StringComparer.Ordinal);
        _rule = new PlainClassRule(compilation, cancellationToken);
        _cancellationToken = cancellationToken;
    }

    /// <param name="compilation">The project.</param>
    /// <param name="roles">The classes with a role and what each takes.</param>
    /// <param name="handRegistrations">The classes that somebody registers by hand.</param>
    /// <param name="held">The classes that another section registers as themselves.</param>
    /// <param name="hasRole">Whether a class has a role.</param>
    /// <param name="cancellationToken">Stops the walk.</param>
    public static EquatableArray<NeededClass> Run(
        Compilation compilation,
        EquatableArray<ClassNeeds> roles,
        EquatableArray<HandRegistration> handRegistrations,
        EquatableArray<string> held,
        Func<INamedTypeSymbol, bool> hasRole,
        CancellationToken cancellationToken
    )
    {
        if (roles.Count == 0)
        {
            return EquatableArray<NeededClass>.Empty;
        }

        var walk = new NeededClassWalk(compilation, hasRole, handRegistrations, held, cancellationToken);
        var ordered = roles.OrderBy(role => role.ClassName, StringComparer.Ordinal).ToList();

        // A scoped class breaks the singleton that takes it, whoever else needs it, so these come first.
        foreach (var role in ordered.Where(walk._IsSingleton))
        {
            foreach (var need in role.Needs)
            {
                walk._ReportForSingleton(need, role.DisplayName);
            }
        }

        walk._ReportForSingletonsByHand(ordered.SelectMany(role => role.Needs));

        foreach (var role in ordered.Where(role => !walk._IsSingleton(role)))
        {
            foreach (var need in role.Needs)
            {
                walk._queue.Enqueue((need, role.DisplayName));
            }
        }

        while (walk._queue.Count > 0)
        {
            var (className, neededBy) = walk._queue.Dequeue();
            walk._Visit(className, neededBy);
        }

        return walk._found.OrderBy(needed => needed.TypeName, StringComparer.Ordinal).ToEquatableArray();
    }

    private bool _IsSingleton(ClassNeeds role) =>
        role.IsSingleton || _byHand[role.ClassName].Any(registration => registration.IsSingleton);

    /// <summary>
    /// Reports what a class takes that somebody registered as a singleton for the container to construct, when a class with
    /// a role reaches it from <paramref name="needs"/>.
    /// </summary>
    private void _ReportForSingletonsByHand(IEnumerable<string> needs)
    {
        if (!_byHand.Any(registrations => registrations.Any(_IsSingletonItself)))
        {
            return;
        }

        var reached = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(needs);

        while (queue.Count > 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            var className = queue.Dequeue();

            if (!reached.Add(className) || _compilation.Assembly.GetTypeByMetadataName(className) is not { } type)
            {
                continue;
            }

            var asItself = _AsItself(className).ToList();

            // Only its author knows what the objects of another registration take.
            if (asItself.Exists(registration => registration.Source is not HandRegistrationSource.Container))
            {
                continue;
            }

            var isSingleton = asItself.Exists(_IsSingletonItself);

            foreach (var need in _NeedsOf(type))
            {
                if (isSingleton)
                {
                    _ReportForSingleton(need, type.ToDisplayString());
                }

                queue.Enqueue(need);
            }
        }
    }

    private static bool _IsSingletonItself(HandRegistration registration) =>
        registration is { ServiceName: null, Source: HandRegistrationSource.Container, IsSingleton: true };

    private void _ReportForSingleton(string className, string neededBy)
    {
        if (_AsItself(className).Any() || _Start(className) is not { } type)
        {
            return;
        }

        // What keeps the container from constructing the class keeps it from doing so for a singleton too.
        var line = _rule.WhyNot(type)?.Registration;

        _found.Add(
            _Report(
                type,
                neededBy,
                new PlainClassRefusal(
                    $"'{neededBy}' is a singleton, which can take no scoped class",
                    line is null || line.Contains("AddSingleton")
                        ? $"'services.AddSingleton<{PlainClassRefusal.NameOf(type)}>()'"
                        : line.Replace("AddScoped", "AddSingleton")
                )
            )
        );
    }

    private void _Visit(string className, string neededBy)
    {
        _cancellationToken.ThrowIfCancellationRequested();

        if (_Start(className) is not { } type)
        {
            return;
        }

        var asItself = _AsItself(className).ToList();

        if (asItself.Exists(registration => registration.Source is not HandRegistrationSource.Unknown))
        {
            // The container constructs it too, so what it needs is needed. Only its author knows what the objects of
            // another registration take.
            if (
                asItself.TrueForAll(registration =>
                    registration is { Source: HandRegistrationSource.Container, IsSingleton: false }
                )
            )
            {
                _Follow(type);
            }

            return;
        }

        var refusal = _rule.WhyNot(type);

        // A registration that serves the class behind another service does not answer a constructor that takes the class.
        // The module leaves a second object of it to whoever wrote that line.
        var isBehind = _byHand[className].Any(registration => registration.ServiceName is not null);

        if (asItself.Count > 0)
        {
            // A call nobody can read may register it. If it does, the module's line gives way when the application starts,
            // and a class that qualifies does the same either way. Any other may well be registered, so there is no report.
            if (refusal is not null || isBehind || _hasRole(type))
            {
                return;
            }
        }
        else if (isBehind || _hasRole(type))
        {
            refusal ??= new PlainClassRefusal(
                isBehind
                    ? "a registration holds it only behind another service"
                    : "the module registers it only for its role",
                $"'services.AddScoped<{PlainClassRefusal.NameOf(type)}>()'"
            );
        }

        if (refusal is not null)
        {
            _found.Add(_Report(type, neededBy, refusal));

            return;
        }

        _found.Add(new NeededClass(RoleTypeNames.Of(type), Report: null));
        _Follow(type);
    }

    private IEnumerable<HandRegistration> _AsItself(string className) =>
        _byHand[className].Where(registration => registration.ServiceName is null);

    private INamedTypeSymbol? _Start(string className) =>
        _seen.Add(className)
        && !_held.Contains(className)
        && _compilation.Assembly.GetTypeByMetadataName(className) is { } type
        && !_IsDbContext(type)
            ? type
            : null;

    // AddDbContext registers it with its options, usually from the project that knows the database, which this build does
    // not see. A plain registration would be wrong advice.
    private static bool _IsDbContext(INamedTypeSymbol type)
    {
        for (var parent = type.BaseType; parent is not null; parent = parent.BaseType)
        {
            if (
                string.Equals(parent.Name, "DbContext", StringComparison.Ordinal)
                && string.Equals(
                    parent.ContainingNamespace.ToDisplayString(),
                    "Microsoft.EntityFrameworkCore",
                    StringComparison.Ordinal
                )
            )
            {
                return true;
            }
        }

        return false;
    }

    private void _Follow(INamedTypeSymbol type)
    {
        foreach (var need in _NeedsOf(type))
        {
            _queue.Enqueue((need, type.ToDisplayString()));
        }
    }

    private IEnumerable<string> _NeedsOf(INamedTypeSymbol type) =>
        ClassNeeds
            .In(type, new ClassConstructors(type, _compilation, _cancellationToken))
            .Select(ClassNames.MetadataNameOf);

    private static NeededClass _Report(INamedTypeSymbol type, string neededBy, PlainClassRefusal refusal) =>
        new(
            RoleTypeNames.Of(type),
            DiagnosticInfo.Create(
                RegistrationDiagnosticDescriptors.UnregisteredNeededClass,
                type.Locations.FirstOrDefault(),
                type.ToDisplayString(),
                neededBy,
                refusal.Reason,
                refusal.Registration
            )
        );
}
