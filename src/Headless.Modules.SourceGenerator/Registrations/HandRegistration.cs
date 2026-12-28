// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.Registrations;

/// <summary>A class of the project that a hand-written registration names or creates.</summary>
/// <param name="ClassName">The class's metadata name.</param>
/// <param name="ServiceName">
/// The metadata name of the service it is registered for, or <see langword="null"/> when that is the class itself or
/// nobody can tell.
/// </param>
/// <param name="Source">Who creates the objects.</param>
/// <param name="IsSingleton">Whether the registration makes one object for the whole application.</param>
internal sealed record HandRegistration(
    string ClassName,
    string? ServiceName,
    HandRegistrationSource Source,
    bool IsSingleton
)
{
    /// <summary>
    /// Whether the project creates the objects of <paramref name="contract"/> itself, with arguments that the module does
    /// not know.
    /// </summary>
    public bool Makes(string contract) =>
        Source is HandRegistrationSource.Code && string.Equals(ServiceName, contract, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="contract"/> gets the class from this registration, as far as a build can tell.</summary>
    public bool Covers(string contract) =>
        Source is HandRegistrationSource.Unknown || string.Equals(ServiceName, contract, StringComparison.Ordinal);
}
