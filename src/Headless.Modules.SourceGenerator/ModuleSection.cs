// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>
/// One kind of declaration the generated module registers, such as endpoint groups. A section finds its declarations,
/// writes its own part of the module, and reports its own rules. It joins by its entry in
/// <see cref="AppModuleGenerator.Sections"/>; no other section changes.
/// </summary>
internal abstract class ModuleSection
{
    /// <summary>
    /// The section's name, a valid identifier part. Its source is the file <c>AppModule.{Name}.g.cs</c>, a part of the
    /// module that declares <c>private static void Register{Name}(IServiceCollection services)</c>, which the module calls
    /// in the order of the section list. <see cref="ModuleSource.OpenSection"/> opens such a part.
    /// </summary>
    public abstract string Name { get; }

    /// <summary>
    /// The interfaces that give a class a role in this section. One scan finds them for every section, so a section reads
    /// its models with <see cref="ModuleSectionContext.RolesOf{TModel}"/> and never binds the classes itself. A section
    /// that finds its declarations by an attribute leaves this empty and uses <c>ForAttributeWithMetadataName</c>.
    /// </summary>
    public virtual ImmutableArray<RoleInterface> Roles => [];

    /// <summary>Builds the pipeline that ends in what this section adds to the module.</summary>
    public abstract IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context);
}
