// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using MessagingFacts = Headless.Modules.SourceGenerator.Messaging.SourceGeneratorConstants;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>
/// A package without which one part of a module has no effect. A module with no other part matters only in a host that
/// references such a package, so the build of any other host does not ask for it.
/// </summary>
/// <param name="Assembly">
/// The assembly of the package that reads what the module registers, not of its abstractions. A project that only
/// declares something references the abstractions alone.
/// </param>
/// <param name="Loss">
/// What goes wrong in a host with the package when nobody adds the module, as a clause. <c>{0}</c> is the project.
/// </param>
internal sealed record ModuleUse(string Assembly, string Loss)
{
    /// <summary>Every package that a section names in <see cref="SectionOutput.UsedBy"/>. A new one is one entry here.</summary>
    public static ImmutableArray<ModuleUse> All { get; } =
    [
        new(
            "Headless.Permissions",
            "the start does not check the permissions that project '{0}' declares, and a misspelled or undefined one denies access silently"
        ),
        new(
            "Headless.Settings",
            "the start does not check the settings that project '{0}' declares, and a misspelled or undefined one throws only when it is read"
        ),
        new(
            "Headless.Features",
            "the start does not check the features that project '{0}' declares, and a misspelled or undefined one throws only when it is read"
        ),
        new(
            MessagingFacts.Package,
            "this host does not know the topics that project '{0}' declares: a consumer of its messages stops the start, and a save that raises one as an integration event throws"
        ),
    ];
}
