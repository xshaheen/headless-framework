// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>One enum value a Minimal API handler binds outside the body, found from the handler's parameters.</summary>
/// <param name="Source">Where the request carries it.</param>
/// <param name="Name">
/// The name it arrives under. A form name below the top level is a path with empty indexes, such as
/// <c>Items[].Status</c>.
/// </param>
/// <param name="EnumType">The enum it binds to.</param>
/// <param name="IsCollection">Whether the handler takes several values under the name.</param>
internal sealed record RequestEnumValue(RequestEnumSource Source, string Name, Type EnumType, bool IsCollection)
{
    /// <summary>Whether <see cref="Name"/> is a form path rather than a plain name.</summary>
    public bool IsNested => Source == RequestEnumSource.Form && Name.AsSpan().ContainsAny('.', '[');

    /// <summary>Lists the enum values <paramref name="method"/> binds from the route, query, headers, and form.</summary>
    /// <param name="method">The endpoint's handler.</param>
    /// <param name="pattern">The endpoint's route.</param>
    /// <param name="httpMethods">The endpoint's HTTP methods; <see langword="null"/> for any.</param>
    /// <param name="formLoops">Receives where a form type contains itself.</param>
    public static List<RequestEnumValue> Collect(
        MethodInfo method,
        RoutePattern? pattern,
        IReadOnlyList<string>? httpMethods,
        List<RequestEnumFormLoop>? formLoops = null
    )
    {
        // ASP.NET Core reads an array without an attribute from the body unless a method of the endpoint has none.
        var infersArrayFromBody = httpMethods?.Any(_HasNoBody) != true;
        var routeNames = pattern?.Parameters.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new List<RequestEnumValue>();
        formLoops ??= [];

        foreach (var parameter in method.GetParameters())
        {
            _CollectParameter(
                parameter,
                parameter.ParameterType,
                parameter.Name,
                routeNames,
                infersArrayFromBody,
                values,
                formLoops
            );
        }

        // Two parameters may read the same request value, which is checked and rewritten once. It may repeat only when
        // every one of them takes several values.
        return
        [
            .. values
                .GroupBy(x => (x.Source, x.Name.ToUpperInvariant(), x.EnumType))
                .Select(x => x.First() with { IsCollection = x.All(value => value.IsCollection) }),
        ];
    }

    private static void _CollectParameter(
        ICustomAttributeProvider attributes,
        Type type,
        string? name,
        HashSet<string> routeNames,
        bool infersArrayFromBody,
        List<RequestEnumValue> values,
        List<RequestEnumFormLoop> formLoops
    )
    {
        if (name is null)
        {
            return;
        }

        var metadata = attributes.GetCustomAttributes(inherit: true);

        if (metadata.OfType<AsParametersAttribute>().Any())
        {
            foreach (var (member, memberType, memberName) in _ParameterMembers(type))
            {
                _CollectParameter(member, memberType, memberName, routeNames, infersArrayFromBody, values, formLoops);
            }

            return;
        }

        if (metadata.Any(x => x is IFromBodyMetadata or IFromServiceMetadata or FromKeyedServicesAttribute))
        {
            return;
        }

        if (metadata.OfType<IFromRouteMetadata>().FirstOrDefault() is { } fromRoute)
        {
            _AddEnum(RequestEnumSource.Route, fromRoute.Name ?? name, type, values);
        }
        else if (metadata.OfType<IFromQueryMetadata>().FirstOrDefault() is { } fromQuery)
        {
            _AddEnum(RequestEnumSource.Query, fromQuery.Name ?? name, type, values);
        }
        else if (metadata.OfType<IFromHeaderMetadata>().FirstOrDefault() is { } fromHeader)
        {
            _AddEnum(RequestEnumSource.Header, fromHeader.Name ?? name, type, values);
        }
        else if (metadata.OfType<IFromFormMetadata>().FirstOrDefault() is { } fromForm)
        {
            // A simple form value binds under its own name; the form mapper reads any other type without a prefix.
            if (!_AddEnum(RequestEnumSource.Form, fromForm.Name ?? name, type, values) && !_IsSimple(type))
            {
                _CollectForm(type, name: "", [], values, formLoops);
            }
        }
        else if (routeNames.Contains(name))
        {
            // ASP.NET Core's inference: a simple value named in the route template is a route value, else a query one.
            _AddEnum(RequestEnumSource.Route, name, type, values);
        }
        else if (!type.IsArray || !infersArrayFromBody)
        {
            _AddEnum(RequestEnumSource.Query, name, type, values);
        }
    }

    private static bool _HasNoBody(string method) =>
        HttpMethods.IsGet(method)
        || HttpMethods.IsDelete(method)
        || HttpMethods.IsHead(method)
        || HttpMethods.IsOptions(method)
        || HttpMethods.IsTrace(method)
        || HttpMethods.IsConnect(method);

    // Adds the value when it is an enum or an array of enums, the only collection ASP.NET Core parses item by item, and
    // says whether it was.
    private static bool _AddEnum(RequestEnumSource source, string name, Type type, List<RequestEnumValue> values)
    {
        if (_EnumType(type.IsArray ? type.GetElementType()! : type) is not { } enumType)
        {
            return false;
        }

        // An array's repeated values arrive under the same name, so one lookup reaches them all.
        values.Add(new RequestEnumValue(source, name, enumType, type.IsArray));

        return true;
    }

    private static Type? _EnumType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        return type.IsEnum ? type : null;
    }

    // Form names as ASP.NET Core's form mapper builds them: Customer.Status, Items[0].Status, Statuses[0], Prices[key].
    // The index is written empty here because the client chooses it. The kinds are tried in the mapper's order.
    private static void _CollectForm(
        Type type,
        string name,
        Dictionary<Type, string> path,
        List<RequestEnumValue> values,
        List<RequestEnumFormLoop> formLoops
    )
    {
        if (_EnumType(type) is { } enumType)
        {
            values.Add(new RequestEnumValue(RequestEnumSource.Form, name, enumType, IsCollection: false));

            return;
        }

        if (_IsSimple(type) || _IsFile(type))
        {
            return;
        }

        // A type that contains itself has no finite list of names, so its inner levels are read as the outer one.
        if (!path.TryAdd(type, name))
        {
            formLoops.Add(new RequestEnumFormLoop(name, path[type]));

            return;
        }

        _CollectFormMembers(type, name, path, values, formLoops);
        path.Remove(type);
    }

    private static void _CollectFormMembers(
        Type type,
        string name,
        Dictionary<Type, string> path,
        List<RequestEnumValue> values,
        List<RequestEnumFormLoop> formLoops
    )
    {
        if ((_Arguments(type, typeof(IDictionary<,>)) ?? _Arguments(type, typeof(IReadOnlyDictionary<,>))) is { } entry)
        {
            _CollectForm(entry[1], $"{name}[]", path, values, formLoops);

            return;
        }

        if (_Arguments(type, typeof(IEnumerable<>)) is { } item)
        {
            // The mapper reads a collection of simple values from repeated names too.
            if (name.Length > 0 && _EnumType(item[0]) is { } itemType)
            {
                values.Add(new RequestEnumValue(RequestEnumSource.Form, name, itemType, IsCollection: true));
            }

            _CollectForm(item[0], $"{name}[]", path, values, formLoops);

            return;
        }

        foreach (var (memberType, memberName) in _FormMembers(type))
        {
            _CollectForm(memberType, name.Length == 0 ? memberName : $"{name}.{memberName}", path, values, formLoops);
        }
    }

    private static bool _IsFile(Type type) =>
        typeof(IFormFile).IsAssignableFrom(type)
        || typeof(IFormFileCollection).IsAssignableFrom(type)
        || typeof(Stream).IsAssignableFrom(type);

    // A value ASP.NET Core parses from text rather than maps member by member, so the form walk does not descend into it.
    private static bool _IsSimple(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        return type.IsPrimitive
            || type == typeof(string)
            || type == typeof(decimal)
            || type == typeof(Uri)
            || type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
                .Any(x => string.Equals(x.Name, "TryParse", StringComparison.Ordinal));
    }

    private static Type[]? _Arguments(Type type, Type definition) =>
        type.GetInterfaces()
            .Prepend(type)
            .FirstOrDefault(x => x.IsGenericType && x.GetGenericTypeDefinition() == definition)
            ?.GetGenericArguments();

    // The members ASP.NET Core binds for [AsParameters]: the parameters of the only constructor, or the settable
    // properties when a parameterless one exists. A constructor parameter's attributes are read from the property it
    // initializes too, where a record declares them.
    private static IEnumerable<(ICustomAttributeProvider Attributes, Type Type, string Name)> _ParameterMembers(
        Type type
    )
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        if (type.GetConstructors() is [var constructor] && constructor.GetParameters() is { Length: > 0 } parameters)
        {
            foreach (var parameter in parameters)
            {
                var property = _Initialized(properties, parameter);

                yield return (
                    property is null ? parameter : new CombinedAttributes(parameter, property),
                    parameter.ParameterType,
                    property?.Name ?? parameter.Name!
                );
            }

            yield break;
        }

        foreach (var property in properties.Where(_IsSettable))
        {
            yield return (property, property.PropertyType, property.Name);
        }
    }

    // The members ASP.NET Core's form mapper binds: the constructor's parameters and every settable property none of
    // them initializes. It supports no type with several constructors.
    private static IEnumerable<(Type Type, string Name)> _FormMembers(Type type)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var constructors = type.GetConstructors();

        if (constructors.Length > 1)
        {
            yield break;
        }

        var initialized = new HashSet<PropertyInfo>();

        foreach (var parameter in constructors is [var constructor] ? constructor.GetParameters() : [])
        {
            var property = _Initialized(properties, parameter);

            if (property is not null)
            {
                initialized.Add(property);
            }

            yield return (
                parameter.ParameterType,
                property?.GetCustomAttribute<DataMemberAttribute>()?.Name ?? parameter.Name!
            );
        }

        foreach (var property in properties.Where(x => _IsSettable(x) && !initialized.Contains(x)))
        {
            if (!property.IsDefined(typeof(IgnoreDataMemberAttribute), inherit: true))
            {
                yield return (
                    property.PropertyType,
                    property.GetCustomAttribute<DataMemberAttribute>()?.Name ?? property.Name
                );
            }
        }
    }

    private static PropertyInfo? _Initialized(PropertyInfo[] properties, ParameterInfo parameter) =>
        Array.Find(properties, x => string.Equals(x.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));

    private static bool _IsSettable(PropertyInfo property) =>
        property.GetSetMethod() is not null && property.GetIndexParameters().Length == 0;

    private sealed class CombinedAttributes(ICustomAttributeProvider first, ICustomAttributeProvider second)
        : ICustomAttributeProvider
    {
        public object[] GetCustomAttributes(bool inherit) =>
            [.. first.GetCustomAttributes(inherit), .. second.GetCustomAttributes(inherit)];

        public object[] GetCustomAttributes(Type attributeType, bool inherit) =>
            [
                .. first.GetCustomAttributes(attributeType, inherit),
                .. second.GetCustomAttributes(attributeType, inherit),
            ];

        public bool IsDefined(Type attributeType, bool inherit) =>
            first.IsDefined(attributeType, inherit) || second.IsDefined(attributeType, inherit);
    }
}
