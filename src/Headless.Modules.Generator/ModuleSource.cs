// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;

namespace Headless.Modules.Generator;

/// <summary>Writes the generated module.</summary>
/// <remarks>
/// Every type is written fully qualified, so a generated file never depends on a <see langword="using"/> and cannot be
/// captured by a namespace that shares a segment with the assembly name.
/// </remarks>
internal static class ModuleSource
{
    public const string ServiceCollection = "global::Microsoft.Extensions.DependencyInjection.IServiceCollection";

    /// <summary>Raise it when a change to the fact attributes would make an older reader misread them.</summary>
    public const int FactFormat = 1;

    private const string _GeneratorName = "Headless.Modules.Generator";

    /// <summary>
    /// The part of the declared class that implements the contract and calls each section that has something to register.
    /// </summary>
    /// <param name="module">The declared class.</param>
    /// <param name="sections">The sections that have something to register, in order.</param>
    /// <param name="extras">The classes beyond the first, which get an empty method.</param>
    public static string WriteModule(
        ModuleTarget module,
        EquatableArray<string> sections,
        EquatableArray<ModuleTarget> extras
    )
    {
        var writer = _OpenFile();
        _WriteContract(writer, module, sections);

        foreach (var extra in extras)
        {
            writer.NewLine();
            _WriteContract(writer, extra, EquatableArray<string>.Empty);
        }

        return writer.ToString();
    }

    /// <summary>
    /// Opens a section's part of the module and its <c>Register{Name}</c> method. The caller writes the method's body,
    /// closes it, writes its other members, and ends with <see cref="CloseSection"/>.
    /// </summary>
    /// <param name="module">The declared class.</param>
    /// <param name="section">The section's name.</param>
    /// <param name="interfaces">The interfaces the module implements for this section, fully qualified.</param>
    public static SourceCodeBuilder OpenSection(ModuleTarget module, string section, params string[] interfaces)
    {
        var writer = _OpenFile();
        var bases = interfaces.Length == 0 ? "" : " : " + string.Join(", ", interfaces);

        _OpenClass(writer, module, bases);
        writer.AppendLine($"private static void Register{section}({ServiceCollection} services)");
        writer.OpenBracket();

        return writer;
    }

    /// <summary>Closes what <see cref="OpenSection"/> opened around the section's method, and returns the file.</summary>
    public static string CloseSection(SourceCodeBuilder writer, ModuleTarget module)
    {
        _CloseClass(writer, module);

        return writer.ToString();
    }

    /// <summary>The assembly attributes that tell the host's build what this project declares.</summary>
    public static string WriteFacts(string? moduleTypeName, EquatableArray<ModuleFact> facts)
    {
        var writer = _OpenFile();
        var module = moduleTypeName is null ? "" : $", Module = typeof({moduleTypeName})";

        writer.AppendLine($"[assembly: global::Headless.Hosting.ModuleManifest({FactFormat}{module})]");

        // The compiler binds each attribute on its own, and a cold one takes most of the time of this file for that. So the
        // facts that say nothing but their types share one attribute for each kind, with one fact on each line.
        foreach (var fact in facts.Where(fact => !_IsPlain(fact)))
        {
            var identity = fact.Identity is null ? "" : $", Identity = {HandlerSource.Literal(fact.Identity)}";
            var related = fact.RelatedTypeName is null ? "" : $", Related = typeof({fact.RelatedTypeName})";
            var member = fact.Member is null ? "" : $", Member = {HandlerSource.Literal(fact.Member)}";
            var consumedElsewhere = fact.IsConsumedElsewhere ? ", ConsumedElsewhere = true" : "";

            writer.AppendLine(
                $"[assembly: global::Headless.Hosting.ModuleFact({HandlerSource.Literal(fact.Kind)}, typeof({fact.SubjectTypeName}){identity}{related}{member}{consumedElsewhere})]"
            );
        }

        foreach (var isPair in new[] { false, true })
        {
            var ofShape = facts.Where(fact => _IsPlain(fact) && (fact.RelatedTypeName is not null) == isPair);

            foreach (var ofKind in ofShape.GroupBy(fact => fact.Kind, StringComparer.Ordinal))
            {
                _WriteTogether(writer, ofKind.Key, isPair, [.. ofKind]);
            }
        }

        return writer.ToString();
    }

    private static void _WriteTogether(SourceCodeBuilder writer, string kind, bool isPair, List<ModuleFact> facts)
    {
        writer.AppendLine($"[assembly: global::Headless.Hosting.{(isPair ? "ModuleFactPairs" : "ModuleFacts")}(");
        writer.AppendLine($"    {HandlerSource.Literal(kind)},");

        for (var i = 0; i < facts.Count; i++)
        {
            var related = isPair ? $", typeof({facts[i].RelatedTypeName})" : "";
            var separator = i == facts.Count - 1 ? "" : ",";

            writer.AppendLine($"    typeof({facts[i].SubjectTypeName}){related}{separator}");
        }

        writer.AppendLine(")]");
    }

    private static bool _IsPlain(ModuleFact fact) =>
        fact is { Identity: null, Member: null, IsConsumedElsewhere: false };

    private static void _WriteContract(SourceCodeBuilder writer, ModuleTarget module, EquatableArray<string> sections)
    {
        _OpenClass(writer, module, " : global::Headless.Hosting.IModule");
        writer.AppendLine($"static void global::Headless.Hosting.IModule.Register({ServiceCollection} services)");
        writer.OpenBracket();

        foreach (var section in sections)
        {
            writer.AppendLine($"Register{section}(services);");
        }

        writer.CloseBracket();
        _CloseClass(writer, module);
    }

    // No accessibility and no other modifier, because the declaration of the user owns them.
    private static void _OpenClass(SourceCodeBuilder writer, ModuleTarget module, string bases)
    {
        if (module.Namespace.Length > 0)
        {
            writer.AppendLine($"namespace {module.Namespace}");
            writer.OpenBracket();
        }

        writer.AppendLine($"partial class {module.Name}{bases}");
        writer.OpenBracket();
    }

    private static void _CloseClass(SourceCodeBuilder writer, ModuleTarget module)
    {
        writer.CloseBracket();

        if (module.Namespace.Length > 0)
        {
            writer.CloseBracket();
        }
    }

    private static SourceCodeBuilder _OpenFile()
    {
        var writer = new SourceCodeBuilder();
        writer.AppendSourceHeader(_GeneratorName);

        // [Obsolete] and [Experimental] address whoever uses the class by hand, and an application cannot suppress a warning
        // in this file. An [Experimental] ID is the author's own, so no list can name it.
        writer.AppendLine("#pragma warning disable");

        return writer.NewLine();
    }
}
