// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.Generator.Host;

/// <summary>One <c>ModuleFactAttribute</c>, as the host's build keeps it.</summary>
/// <param name="Kind">What <paramref name="Subject"/> is.</param>
/// <param name="Subject">The declaring type.</param>
/// <param name="Identity">The durable name of the declaration, or <see langword="null"/>.</param>
/// <param name="Related">The type the declaration is about, or <see langword="null"/>.</param>
/// <param name="RelatedArgument">
/// The first type argument of <paramref name="Related"/>, such as the request of a closed handler interface, or
/// <see langword="null"/>.
/// </param>
/// <param name="Member">The member of <paramref name="Subject"/> that holds the declaration, or <see langword="null"/>.</param>
/// <param name="IsConsumedElsewhere">Whether something this host does not run uses the declaration.</param>
/// <param name="SubjectIsOwnAssembly">
/// Whether <paramref name="Subject"/> is declared in the same assembly that stated this fact.
/// </param>
internal sealed record HostFact(
    string Kind,
    HostType Subject,
    string? Identity = null,
    HostType? Related = null,
    HostType? RelatedArgument = null,
    string? Member = null,
    bool IsConsumedElsewhere = false,
    bool SubjectIsOwnAssembly = false
)
{
    /// <summary>A fact that the project that is being built states about itself.</summary>
    public static HostFact OfOwn(ModuleFact fact) =>
        new(
            fact.Kind,
            HostType.OfOwn(fact.SubjectTypeName),
            fact.Identity,
            fact.RelatedTypeName is { } related ? HostType.OfOwn(related) : null,
            TypeNameText.FirstArgumentOf(fact.RelatedTypeName) is { } argument ? HostType.OfOwn(argument) : null,
            fact.Member,
            fact.IsConsumedElsewhere
        );
}
