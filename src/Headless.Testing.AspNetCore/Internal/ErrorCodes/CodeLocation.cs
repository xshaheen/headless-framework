// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>Code the walk can enter: a method, or the initializer of a static field.</summary>
/// <param name="Method">The method closed over its type arguments; the static constructor when a field is given.</param>
/// <param name="Self">
/// The exact type of the instance the method runs on when the walk knows it. In a lambda or a local function it is the
/// instance of the method around it.
/// </param>
/// <param name="Field">The static field whose initializer is meant.</param>
internal readonly record struct CodeLocation(MethodBase Method, Type? Self = null, FieldInfo? Field = null);
