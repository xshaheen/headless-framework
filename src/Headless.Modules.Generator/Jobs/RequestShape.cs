// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.Generator.Jobs;

/// <summary>What a JSON value of a request type looks like on the wire.</summary>
internal enum RequestShapeKind
{
    String,
    Integer,
    Number,
    Boolean,
    Enum,
    Array,
    Map,
    Object,
    Reference,
}

/// <summary>
/// One node of a request type's wire shape. The reader builds it from symbols, and the schema and example writers read
/// only this tree, so both documents always describe the same shape. It never leaves the parser: the job model keeps
/// only the written strings, so incremental caching compares values.
/// </summary>
internal sealed class RequestShape(RequestShapeKind kind)
{
    public RequestShapeKind Kind { get; } = kind;

    public bool Nullable { get; set; }

    public string? Format { get; set; }

    public string? ContentEncoding { get; set; }

    public string? Pattern { get; set; }

    /// <summary>A JSON number literal.</summary>
    public string? Minimum { get; set; }

    /// <summary>A JSON number literal.</summary>
    public string? Maximum { get; set; }

    public int? MinLength { get; set; }

    public int? MaxLength { get; set; }

    public int? MinItems { get; set; }

    public int? MaxItems { get; set; }

    public int? MinProperties { get; set; }

    public int? MaxProperties { get; set; }

    /// <summary>The JSON literal of the value the type declares as its default.</summary>
    public string? Default { get; set; }

    /// <summary>The JSON literal the example uses instead of the one derived from the kind.</summary>
    public string? Example { get; set; }

    /// <summary>The element of an array, or the value of a map.</summary>
    public RequestShape? Item { get; set; }

    public List<RequestShapeProperty> Properties { get; } = [];

    /// <summary>The JSON literal and member name of each enum value.</summary>
    public List<KeyValuePair<string, string>> EnumValues { get; } = [];

    /// <summary>The <c>$defs</c> key of a <see cref="RequestShapeKind.Reference"/> node.</summary>
    public string? Reference { get; set; }

    public RequestShape Copy()
    {
        var copy = new RequestShape(Kind)
        {
            Nullable = Nullable,
            Format = Format,
            ContentEncoding = ContentEncoding,
            Pattern = Pattern,
            Minimum = Minimum,
            Maximum = Maximum,
            MinLength = MinLength,
            MaxLength = MaxLength,
            MinItems = MinItems,
            MaxItems = MaxItems,
            MinProperties = MinProperties,
            MaxProperties = MaxProperties,
            Default = Default,
            Example = Example,
            Item = Item,
            Reference = Reference,
        };
        copy.Properties.AddRange(Properties);
        copy.EnumValues.AddRange(EnumValues);

        return copy;
    }
}

/// <summary>One member of an object shape, under its name on the wire.</summary>
internal sealed class RequestShapeProperty(string name, RequestShape shape, bool isRequired)
{
    public string Name { get; } = name;

    public RequestShape Shape { get; } = shape;

    public bool IsRequired { get; } = isRequired;
}

/// <summary>A request type's shape, with the shapes of its self-referencing types by <c>$defs</c> key.</summary>
internal sealed class RequestShapeDocument(RequestShape root, SortedDictionary<string, RequestShape> definitions)
{
    public RequestShape Root { get; } = root;

    public SortedDictionary<string, RequestShape> Definitions { get; } = definitions;
}
