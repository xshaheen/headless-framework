// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;

namespace Headless.Modules.Generator;

/// <summary>A class that has at least one role.</summary>
internal sealed record RoleClass(EquatableArray<RoleModel> Roles, DiagnosticInfo? UnresolvedDependency);
