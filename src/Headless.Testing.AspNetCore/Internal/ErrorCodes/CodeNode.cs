// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>Code the walk entered, with what it found there and where it leads.</summary>
internal sealed class CodeNode(CodeLocation location)
{
    public CodeLocation Location { get; } = location;

    public string Name { get; } = MemberNames.Of(location);

    /// <summary>Whether an endpoint starts here, so nothing the walk reads supplies the arguments.</summary>
    public bool IsRoot { get; set; }

    public HashSet<CodeNode> Next { get; } = [];

    /// <summary>The calls that lead here. <see langword="null"/> is a way without arguments the walk can read.</summary>
    public HashSet<(CodeNode From, MethodCall? Call)> Callers { get; } = [];

    /// <summary>The errors the code creates.</summary>
    public HashSet<CreatedError> Errors { get; } = [];

    /// <summary>What the walk could not follow in the code, as the predicate of a sentence.</summary>
    public SortedSet<string> Unseen { get; } = [with(StringComparer.Ordinal)];

    /// <summary>What the caller's argument decides.</summary>
    public HashSet<ParameterUse> ParameterUses { get; } = [];
}

/// <summary>An error the code creates.</summary>
/// <param name="Code">The error code.</param>
/// <param name="Name">How the code creates it, such as <c>OrderErrors.Closed</c>.</param>
/// <param name="Type">The kind of the error.</param>
internal sealed record CreatedError(string Code, string Name, Type Type);

/// <summary>A parameter that decides what the code creates or sends.</summary>
/// <param name="Position">The position of the parameter.</param>
/// <param name="Name">What creates the error, or <see langword="null"/> when the parameter is a request to send.</param>
/// <param name="Type">The kind of the error, or the declared type of the request.</param>
internal sealed record ParameterUse(int Position, string? Name, Type Type);
