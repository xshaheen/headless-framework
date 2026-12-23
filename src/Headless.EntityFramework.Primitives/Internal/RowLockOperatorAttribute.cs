// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework.Internal;

/// <summary>Marks a public queryable operator that <see cref="RowLockQueryInterceptor" /> rewrites into a row lock.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RowLockOperatorAttribute(RowLockStrength strength) : Attribute
{
    public RowLockStrength Strength { get; } = strength;
}
