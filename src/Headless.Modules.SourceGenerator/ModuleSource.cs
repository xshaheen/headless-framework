// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator;

/// <summary>Writes the generated module.</summary>
/// <remarks>
/// Every type is written fully qualified, so a generated file never depends on a <see langword="using"/> and cannot be
/// captured by a namespace that shares a segment with the assembly name.
/// </remarks>
internal static class ModuleSource
{
    public const string ClassName = "AppModule";
    public const string ServiceCollection = "global::Microsoft.Extensions.DependencyInjection.IServiceCollection";

    /// <summary>Raise it when a change to the fact attributes would make an older reader misread them.</summary>
    public const int FactFormat = 1;

    private const string _GeneratorName = "Headless.Modules.SourceGenerator";

    /// <summary>The part that declares the module and calls each section that has something to register.</summary>
    /// <param name="assemblyName">The project's assembly name.</param>
    /// <param name="sections">The sections that have something to register, in order.</param>
    /// <param name="isInternal">
    /// Whether only the project itself can name the module. A shared library asks for that, so <c>AppModule</c> in an
    /// application that imports the library's namespace never binds to the library's module.
    /// </param>
    public static string WriteModule(string assemblyName, EquatableArray<string> sections, bool isInternal)
    {
        var writer = _Open(assemblyName);

        writer.AppendLine("/// <summary>");

        if (isInternal)
        {
            writer.AppendLine(
                "/// Everything this project declares, as one registration. Only this project can name it, so a setup"
            );
            writer.AppendLine("/// method of the project adds it for the host.");
        }
        else
        {
            writer.AppendLine("/// Everything this project declares, as one registration. The host adds it once, with");
            writer.AppendLine(
                $"/// <c>services.AddModule&lt;{ClassName}&gt;()</c>, and never again when the project gains a feature."
            );
        }

        writer.AppendLine("/// </summary>");
        writer.AppendLine(
            $"{(isInternal ? "internal" : "public")} sealed partial class {ClassName} : global::Headless.Hosting.IModule"
        );
        writer.OpenBracket();
        writer.AppendLine($"private {ClassName}() {{ }}");
        writer.NewLine();
        writer.AppendLine($"static void global::Headless.Hosting.IModule.Register({ServiceCollection} services)");
        writer.OpenBracket();

        foreach (var section in sections)
        {
            writer.AppendLine($"Register{section}(services);");
        }

        writer.CloseBracket();
        writer.CloseBracket();
        writer.CloseBracket();

        return writer.ToString();
    }

    /// <summary>
    /// Opens a section's part of the module and its <c>Register{Name}</c> method. The caller writes the method's body,
    /// closes it, writes its other members, and closes the class and the namespace.
    /// </summary>
    /// <param name="assemblyName">The project's assembly name.</param>
    /// <param name="section">The section's name.</param>
    /// <param name="interfaces">The interfaces the module implements for this section, fully qualified.</param>
    public static SourceCodeBuilder OpenSection(string assemblyName, string section, params string[] interfaces)
    {
        var writer = _Open(assemblyName);
        var bases = interfaces.Length == 0 ? "" : " : " + string.Join(", ", interfaces);

        writer.AppendLine($"partial class {ClassName}{bases}");
        writer.OpenBracket();
        writer.AppendLine($"private static void Register{section}({ServiceCollection} services)");
        writer.OpenBracket();

        return writer;
    }

    /// <summary>The fully qualified name of the module of <paramref name="assemblyName"/>.</summary>
    public static string TypeNameOf(string assemblyName) => $"global::{NamespaceName.From(assemblyName)}.{ClassName}";

    /// <summary>The assembly attributes that tell the host's build what this project declares.</summary>
    public static string WriteFacts(string assemblyName, bool hasModule, EquatableArray<ModuleFact> facts)
    {
        var writer = _OpenFile();
        var module = hasModule ? $", Module = typeof({TypeNameOf(assemblyName)})" : "";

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

    private static SourceCodeBuilder _Open(string assemblyName)
    {
        var writer = _OpenFile();
        writer.AppendLine($"namespace {NamespaceName.From(assemblyName)}");

        return writer.OpenBracket();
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
