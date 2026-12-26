// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork.Analyzers;

/// <summary>A unit of work a call can still write through.</summary>
/// <param name="Text">
/// The expression that reads the unit at the call: the name of a local or parameter, or a member of a consumer's context
/// such as <c>context.GetRequiredUnitOfWork()</c>.
/// </param>
internal sealed record UnitInScope(string Text);
