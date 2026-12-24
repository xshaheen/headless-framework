// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Testing;

/// <summary>One error a framework problem body carries, with the field it belongs to when it is a field error.</summary>
internal readonly record struct ProblemError(string? Field, string Code);
