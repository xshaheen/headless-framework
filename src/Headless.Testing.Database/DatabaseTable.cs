// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Testing.Database;

/// <summary>
/// Identifies a database table by optional schema and name. A <see langword="null"/> <see cref="Schema"/> matches
/// <see cref="Name"/> in every schema.
/// </summary>
[PublicAPI]
public readonly record struct DatabaseTable
{
    /// <summary>Creates a schema-less table identifier that matches <paramref name="name"/> in every schema.</summary>
    /// <param name="name">The unquoted table name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty, or whitespace.</exception>
    public DatabaseTable(string name)
        : this(schema: null, name) { }

    /// <summary>Creates a table identifier with an optional <paramref name="schema"/> and <paramref name="name"/>.</summary>
    /// <param name="schema">
    /// The unquoted schema name, or <see langword="null"/> to match <paramref name="name"/> in every schema.
    /// </param>
    /// <param name="name">The unquoted table name.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is null, empty, or whitespace, or <paramref name="schema"/> is empty or whitespace.
    /// </exception>
    public DatabaseTable(string? schema, string name)
    {
        Schema = schema is null ? null : Argument.IsNotNullOrWhiteSpace(schema);
        Name = Argument.IsNotNullOrWhiteSpace(name);
    }

    /// <summary>The unquoted schema name, or <see langword="null"/> when matching across all schemas.</summary>
    public string? Schema { get; }

    /// <summary>The unquoted table name.</summary>
    public string Name { get; }

    /// <inheritdoc />
    public override string ToString() => Schema is null ? Name : $"{Schema}.{Name}";
}
