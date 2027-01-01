// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Analyzers;

/// <summary>A unit of work a call can still write through.</summary>
/// <param name="Text">
/// The expression that reads the unit at the call: the name of a local or parameter, or a member of a consumer's context
/// such as <c>context.GetRequiredUnitOfWork()</c>.
/// </param>
/// <param name="IsNamed">
/// Whether the code at the call can write <paramref name="Text"/>. It cannot inside a block that takes no unit, until the
/// block takes one.
/// </param>
internal sealed record UnitInScope(string Text, bool IsNamed = true);
