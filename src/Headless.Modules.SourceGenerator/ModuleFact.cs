// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator;

/// <summary>One <c>ModuleFactAttribute</c>. Type names are fully qualified.</summary>
internal sealed record ModuleFact(
    string Kind,
    string SubjectTypeName,
    string? Identity = null,
    string? RelatedTypeName = null,
    string? Member = null,
    bool IsConsumedElsewhere = false
);
