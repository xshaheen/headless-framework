// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Checks;

/// <summary>
/// Marks a type or method whose returned value must be used by the caller.
/// </summary>
/// <remarks>
/// <para>
/// Enforced at build time by <c>Headless.Analyzers</c> (<c>HF3001</c>): calling a marked method, or any method whose
/// return type (directly or wrapped in <see cref="Task{TResult}"/> or <see cref="ValueTask{TResult}"/>) is marked,
/// fails the build when the call is used as a statement or its task is passed on as a plain <see cref="Task"/>.
/// </para>
/// <para>
/// When applied to a base class, interface, or virtual/interface method, the requirement applies to derived types,
/// implementing types, and overrides as well. A caller can intentionally discard the value with <c>_ = ...</c>.
/// </para>
/// </remarks>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Method,
    Inherited = true,
    AllowMultiple = false
)]
public sealed class MustUseAttribute : Attribute
{
    /// <summary>Initializes a new instance with no custom guidance text.</summary>
    public MustUseAttribute() { }

    /// <summary>
    /// Initializes a new instance with guidance describing how the caller should handle the returned value.
    /// </summary>
    /// <param name="guidance">
    /// Short guidance text embedded in the <c>HF3001</c> diagnostic when the returned value is ignored (for example,
    /// <c>"check Success or FailureError"</c>).
    /// </param>
    public MustUseAttribute(string? guidance)
    {
        Guidance = string.IsNullOrWhiteSpace(guidance) ? null : guidance;
    }

    /// <summary>Gets optional guidance text describing how the caller should handle the returned value.</summary>
    public string? Guidance { get; }
}
