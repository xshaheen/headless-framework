// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>What a method body can do, as far as error codes are concerned. It holds for every host.</summary>
/// <param name="Calls">The calls on a path that can run.</param>
/// <param name="StaticFields">The static fields read.</param>
/// <param name="Problem">Why the body, or a part of it, could not be read.</param>
internal sealed record MethodFacts(
    IReadOnlyList<MethodCall> Calls,
    IReadOnlyList<FieldInfo> StaticFields,
    IReadOnlyList<FieldInfo> CapturedDelegates,
    string? Problem = null
);
