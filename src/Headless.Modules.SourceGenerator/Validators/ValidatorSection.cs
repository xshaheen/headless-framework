// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Modules.SourceGenerator.Registrations;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Validators;

/// <summary>Registers every validator of the project, for the type it validates and as itself.</summary>
internal sealed class ValidatorSection : ModuleSection
{
    private const string _Name = "Validators";
    private const string _FactKind = "validator";

    public override string Name => _Name;

    public override ImmutableArray<RoleInterface> Roles =>
        [new("FluentValidation", "IValidator`1", IsConstructed: true, Validator.Parse)];

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context) =>
        context
            .RolesOf<Validator>()
            .Combine(context.HandRegistrations)
            .Combine(context.AssemblyName)
            .Select(static (source, _) => _Create(source.Right, source.Left.Left, source.Left.Right));

    /// <summary>
    /// Whether the module registers <paramref name="validator"/>. It leaves out one that the project makes itself, with
    /// arguments that the module does not know.
    /// </summary>
    public static bool IsRegistered(Validator validator, ILookup<string, HandRegistration> byHand) =>
        validator.Problem is null && !byHand[validator.ClassName].Any(hand => hand.Makes(Validator.Contract));

    private static SectionOutput _Create(
        string assemblyName,
        EquatableArray<Validator> all,
        EquatableArray<HandRegistration> handRegistrations
    )
    {
        if (all.Count == 0)
        {
            return SectionOutput.Empty;
        }

        var byHand = handRegistrations.ToLookup(registration => registration.ClassName, StringComparer.Ordinal);
        var bases = new HashSet<string>(all.SelectMany(validator => validator.Bases), StringComparer.Ordinal);
        var registered = new List<Validator>();
        // One constructor is one mistake, however many requests the class validates.
        var reported = new HashSet<(string, string)>();
        var diagnostics = new List<DiagnosticInfo>();

        // The validators of one type run in the order they are registered, so the names decide it and not the files.
        foreach (
            var validator in all.OrderBy(validator => validator.ValidatedTypeName, StringComparer.Ordinal)
                .ThenBy(validator => validator.TypeName, StringComparer.Ordinal)
        )
        {
            if (IsRegistered(validator, byHand))
            {
                registered.Add(validator);
            }
            else if (
                validator.Problem is not null
                && !bases.Contains(validator.TypeName)
                && !byHand[validator.ClassName].Any(hand => hand.Covers(Validator.Contract))
                && reported.Add((validator.ClassName, validator.Problem))
            )
            {
                diagnostics.Add(_Report(validator));
            }
        }

        return new SectionOutput(
            registered.Count + diagnostics.Count > 0 ? _Write(assemblyName, registered) : null,
            registered
                .Select(validator => new ModuleFact(
                    _FactKind,
                    validator.TypeName,
                    RelatedTypeName: validator.ValidatedTypeName
                ))
                .ToEquatableArray(),
            diagnostics.ToEquatableArray()
        );
    }

    private static DiagnosticInfo _Report(Validator validator)
    {
        var type = _Display(validator.TypeName);
        var validated = _Display(validator.ValidatedTypeName);

        return new DiagnosticInfo(
            RegistrationDiagnosticDescriptors.UnregisteredRoleClass,
            validator.Location,
            new[]
            {
                type,
                $"a send of '{validated}' does not run it",
                validator.Problem!,
                $"services.AddScoped<IValidator<{_ShortNameOf(validated)}>>(provider => new {_ShortNameOf(type)}(...))",
            }.ToEquatableArray()
        );
    }

    private static string _Display(string typeName) => typeName.Replace("global::", "");

    // The last dot of a generic type sits inside its type arguments, so that one keeps its full name.
    private static string _ShortNameOf(string typeName) =>
        typeName.IndexOf('<') < 0 ? typeName.Substring(typeName.LastIndexOf('.') + 1) : typeName;

    private static string _Write(string assemblyName, List<Validator> validators)
    {
        var writer = ModuleSource.OpenSection(assemblyName, _Name);

        foreach (var validator in validators)
        {
            var lifetime = validator.IsSingleton ? "Singleton" : "Scoped";

            writer.AppendLine(
                $"global::Headless.Hosting.ModuleServices.AddRole<global::FluentValidation.IValidator<{validator.ValidatedTypeName}>, {validator.TypeName}>(services, global::Microsoft.Extensions.DependencyInjection.ServiceLifetime.{lifetime});"
            );
        }

        writer.CloseBracket();
        writer.CloseBracket();
        writer.CloseBracket();

        return writer.ToString();
    }
}
