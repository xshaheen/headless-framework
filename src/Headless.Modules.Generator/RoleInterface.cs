// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.Generator;

/// <summary>An interface that gives its implementers a role.</summary>
/// <param name="Namespace">The interface's namespace.</param>
/// <param name="MetadataName">Its metadata name, such as <c>IRequestHandler`2</c>.</param>
/// <param name="Parse">Reduces a candidate to the section's model, or to <see langword="null"/> to leave it out.</param>
internal sealed record RoleInterface(
    string Namespace,
    string MetadataName,
    Func<RoleCandidate, CancellationToken, RoleModel?> Parse
);
