// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>What the walk knows of one value while it follows a method body. <see langword="null"/> means unknown.</summary>
internal sealed record StackValue
{
    private const char _TextSeparator = '\0';

    public static readonly StackValue Unknown = new();

    public static readonly StackValue Null = new() { Truth = false };

    /// <summary>The static type, or the created type when <see cref="IsExact"/>.</summary>
    public Type? Type { get; private init; }

    /// <summary>Whether the value has exactly <see cref="Type"/>, not a type derived from it.</summary>
    public bool IsExact { get; private init; }

    /// <summary>The position of the parameter of the method being read that the value came from unchanged.</summary>
    public int? Parameter { get; init; }

    /// <summary>The method that returned the value.</summary>
    public MethodBase? Source { get; init; }

    /// <summary>The field, of a type or of a closure, that the value was read from.</summary>
    public FieldInfo? Field { get; init; }

    /// <summary>The method a function pointer names.</summary>
    public MethodBase? Function { get; init; }

    /// <summary>Whether <see cref="Function"/> is looked up on the receiver.</summary>
    public bool IsVirtualFunction { get; init; }

    /// <summary>Whether the value is neither null, false, nor zero, when that is certain.</summary>
    public bool? Truth { get; init; }

    // One string for all constants keeps the record's equality by value, which the end of the fixpoint relies on.
    private string? Text { get; init; }

    /// <summary>The string constants the value can be, or <see langword="null"/> when it can be another one.</summary>
    public string[]? Texts => Text?.Split(_TextSeparator);

    private bool IsNull => this == Null;

    /// <summary>A value of a declared type. A reference counts as the value it refers to.</summary>
    public static StackValue Of(Type type)
    {
        type = type.IsByRef ? type.GetElementType()! : type;

        return new() { Type = type, IsExact = type.IsSealed };
    }

    public static StackValue Exactly(Type type) => new() { Type = type, IsExact = true };

    public static StackValue Constant(bool value) => Of(typeof(bool)) with { Truth = value };

    public static StackValue Constant(string text) =>
        new()
        {
            Type = typeof(string),
            IsExact = true,
            Text = text,
            Truth = true,
        };

    /// <summary>The value after a cast to <paramref name="type"/>, which never makes the known type less precise.</summary>
    public StackValue As(Type type)
    {
        return IsNull || (Type is not null && type.IsAssignableFrom(Type))
            ? this
            : this with
            {
                Type = type,
                IsExact = type.IsSealed,
            };
    }

    /// <summary>The value where two paths of a method meet.</summary>
    public static StackValue Merge(StackValue left, StackValue right)
    {
        if (ReferenceEquals(left, right) || left == right)
        {
            return left;
        }

        // A null has no members to call, so the other value decides what a call reaches.
        if (right.IsNull)
        {
            return left with { Truth = null };
        }

        if (left.IsNull)
        {
            return right with { Truth = null };
        }

        return new()
        {
            Type = _Common(left.Type, right.Type),
            IsExact = left.IsExact && right.IsExact && left.Type == right.Type,
            Parameter = left.Parameter == right.Parameter ? left.Parameter : null,
            Source = left.Source == right.Source ? left.Source : null,
            Field = left.Field == right.Field ? left.Field : null,
            Function = left.Function == right.Function ? left.Function : null,
            IsVirtualFunction = left.IsVirtualFunction || right.IsVirtualFunction,
            Truth = left.Truth == right.Truth ? left.Truth : null,
            Text = _Union(left.Text, right.Text),
        };
    }

    private static Type? _Common(Type? left, Type? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        return left.IsAssignableFrom(right) ? left
            : right.IsAssignableFrom(left) ? right
            : null;
    }

    private static string? _Union(string? left, string? right)
    {
        return left is null || right is null
            ? null
            : string.Join(
                _TextSeparator,
                left.Split(_TextSeparator)
                    .Union(right.Split(_TextSeparator), StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
            );
    }
}
