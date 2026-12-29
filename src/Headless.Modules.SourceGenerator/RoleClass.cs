// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator;

/// <summary>A class that has at least one role.</summary>
internal sealed record RoleClass(EquatableArray<RoleModel> Roles, DiagnosticInfo? UnresolvedDependency);
