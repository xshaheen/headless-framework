// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;
using AwesomeAssertions;
using Headless.Api;
using Headless.Checks;
using Headless.Testing.AspNetCore.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Headless.Testing.AspNetCore;

/// <summary>
/// Asserts that the endpoints a host maps work as they are declared: ASP.NET Core accepts some mistakes without an error
/// and fails only the requests that meet them.
/// </summary>
/// <remarks>
/// <para>
/// The assertion reports endpoints that ASP.NET Core cannot tell apart, MVC actions included. Each request that reaches
/// them answers 500 with an <c>AmbiguousMatchException</c>. Constraints that overlap, such as <c>{id:int}</c> and
/// <c>{id:long}</c>, are not reported.
/// </para>
/// <para>
/// With <see cref="EndpointAssertionOptions.RequireValidators"/>, it also reports mediator requests without a validator.
/// </para>
/// <para>
/// With <see cref="EndpointAssertionOptions.RequireErrorCodes"/>, it also reports an error code that an endpoint can answer
/// but does not declare, and one it declares but cannot answer.
/// </para>
/// <para>It reports these declarations of a Minimal API request:</para>
/// <list type="bullet">
///   <item><description>
///     a settable member of an <c>[AsParameters]</c> type with a default, such as <c>int Size { get; init; } = 10</c>.
///     ASP.NET Core never applies it: a request without the value answers 400 for a non-nullable member and binds
///     <see langword="null"/> for a nullable one. An array whose default is empty passes, because a missing array binds
///     empty anyway;
///   </description></item>
///   <item><description>
///     an <c>[AsParameters]</c> type the assertion cannot create to read its defaults;
///   </description></item>
///   <item><description>
///     an <c>IEnumerable&lt;T&gt;</c> without a source attribute, which binds from the registered services instead of the
///     request and is therefore always empty;
///   </description></item>
///   <item><description>
///     an array of simple values without a source attribute on an endpoint that takes a body, which binds from the JSON
///     body and ignores the query string;
///   </description></item>
///   <item><description>
///     a <see langword="required"/> nullable member of a form type, or one a named <c>[DataMember]</c> requires, which
///     answers 400 when the field is not sent but another one of its object is;
///   </description></item>
///   <item><description>
///     an optional object of a form that holds a list of files and requires another member, such as
///     <c>Attachment? Attachment</c> for <c>record Attachment(string Note, IFormFileCollection Files)</c>. ASP.NET Core
///     finds a list of files in every form and so creates the object, and a form without the note answers 400;
///   </description></item>
///   <item><description>
///     a constructor parameter of a form type that is nullable or has a default, such as the members of
///     <c>record Profile(string Name, string? Nickname)</c>. ASP.NET Core requires every constructor parameter of an
///     object it creates, so a form with the name alone answers 400;
///   </description></item>
///   <item><description>
///     a nullable struct of several values in a form, such as <c>Point? Location</c>, which ASP.NET Core never fills, so it
///     is always <see langword="null"/>;
///   </description></item>
///   <item><description>
///     a form type, or the type of one of its members, that ASP.NET Core cannot create: an interface, an abstract class,
///     or a type with several public constructors or none. The whole form then binds <see langword="null"/> without an
///     error.
///   </description></item>
/// </list>
/// <para>
/// ASP.NET Core creates an object of a form type once any of its members is sent. An object with a single member a form
/// can fill is therefore absent, not refused, when that member is, and is not reported. <see cref="IFormFileCollection"/>
/// and <c>IReadOnlyList&lt;IFormFile&gt;</c> are never missing, because a form without files binds them empty. A member of
/// a form type declared as a type parameter, such as <c>T Value</c>, counts as non-nullable even for
/// <c>Box&lt;string?&gt;</c>.
/// </para>
/// <para>
/// MVC actions bind by other rules and are skipped. ASP.NET Core itself refuses to build an endpoint with a
/// <c>List&lt;T&gt;</c>, <c>IReadOnlyList&lt;T&gt;</c>, or <c>IReadOnlyCollection&lt;T&gt;</c> query value, so such an
/// endpoint fails the assertion with ASP.NET Core's own exception, one endpoint at a time.
/// </para>
/// </remarks>
public static class EndpointAssertions
{
    /// <summary>
    /// Reads every endpoint from the host's <see cref="EndpointDataSource"/> and fails once with every finding, grouped
    /// by kind.
    /// </summary>
    /// <param name="services">
    /// The services of a started host, such as <c>WebApplicationFactory.Services</c> or <c>WebApplication.Services</c>.
    /// A host maps its endpoints when it starts, so an unstarted host lists none.
    /// </param>
    /// <param name="configure">Turns on the optional checks.</param>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static void ShouldBeValid(IServiceProvider services, Action<EndpointAssertionOptions>? configure = null)
    {
        Argument.IsNotNull(services);

        var options = new EndpointAssertionOptions();
        configure?.Invoke(options);

        var endpoints = services.GetService<EndpointDataSource>()?.Endpoints ?? [];

        // An empty inventory would pass for the wrong reason, typically because the host has not started yet.
        if (endpoints.Count == 0)
        {
            _Fail(
                "Expected the host to map endpoints, but its EndpointDataSource lists none. Start the host before "
                    + "the assertion, for example by creating a client from the WebApplicationFactory, so its "
                    + "endpoints are mapped."
            );
        }

        var (missing, stale) = MissingValidators.Find(services, options);
        var report = new StringBuilder();

        _Report(report, "declaration(s) that do not bind as declared", _FindBindings(endpoints, services));
        _Report(
            report,
            "set(s) of endpoints that take the same request, which answers 500 because ASP.NET Core cannot choose. Change "
                + "a route or a verb, or remove the copy",
            new EndpointClashes(services)
                .Find(endpoints)
                .Select(static clash => string.Join("; ", clash.Select(_DescribeWithHandler)))
                .Order(StringComparer.Ordinal)
        );
        _Report(
            report,
            "message(s) without a validator. Register an IValidator<T>, or pass the type to AllowWithoutValidator when "
                + "any value is acceptable",
            missing.Select(_FullNameOf)
        );
        _Report(
            report,
            "type(s) passed to AllowWithoutValidator that need no entry, because each has a validator, has no "
                + "properties, or is no message of an assembly passed to RequireValidators. Remove them",
            stale.Select(_FullNameOf)
        );

        var errorCodes = ErrorCodeCheck.Find(endpoints, services, options);

        _Report(
            report,
            "error code(s) an endpoint can answer but does not declare. Declare each one, or pass it to AllowUndeclared "
                + "with the reason it never reaches a client",
            errorCodes.Undeclared
        );
        _Report(
            report,
            "error code(s) an endpoint declares but no code it reaches creates. Remove the declaration, or pass it to "
                + "AllowUnreachable with what answers the code",
            errorCodes.Unreachable
        );
        _Report(
            report,
            "call(s) the error code check cannot follow, so it does not know what they answer. Declare the codes behind "
                + "each one and pass its method to AllowUnseenCalls with the reason",
            errorCodes.Unseen
        );
        _Report(
            report,
            "assembly(ies) that can create errors but were not passed to RequireErrorCodes. Pass them as well",
            errorCodes.Outside
        );
        _Report(
            report,
            "error code allowance(s) that excuse nothing. Remove them, or write the endpoint and the method as the "
                + "failure does",
            errorCodes.Stale
        );

        if (report.Length > 0)
        {
            _Fail($"Expected every endpoint to be valid, but found:{report}");
        }
    }

    private static void _Report(StringBuilder report, string kind, IEnumerable<string> findings)
    {
        string[] lines = [.. findings];

        if (lines.Length == 0)
        {
            return;
        }

        report.Append(CultureInfo.InvariantCulture, $"{Environment.NewLine}{lines.Length} {kind}:");

        foreach (var line in lines)
        {
            report.Append(CultureInfo.InvariantCulture, $"{Environment.NewLine}  {line}");
        }
    }

    private static IEnumerable<string> _FindBindings(IReadOnlyList<Endpoint> endpoints, IServiceProvider services)
    {
        var isService = services.GetService<IServiceProviderIsService>();
        var findings = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        foreach (var endpoint in endpoints)
        {
            if (
                endpoint.Metadata.GetMetadata<ActionDescriptor>() is not null
                || endpoint.Metadata.GetMetadata<MethodInfo>() is not { } method
            )
            {
                continue;
            }

            foreach (var finding in _Inspect(method, _TakesBody(endpoint), isService))
            {
                if (!findings.TryGetValue(finding, out var users))
                {
                    findings.Add(finding, users = [with(StringComparer.Ordinal)]);
                }

                users.Add(Describe(endpoint));
            }
        }

        return findings.Select(static x => $"{x.Key} Used by {string.Join("; ", x.Value)}.");
    }

    private static IEnumerable<string> _Inspect(MethodInfo method, bool takesBody, IServiceProviderIsService? isService)
    {
        foreach (var parameter in method.GetParameters())
        {
            var type = parameter.ParameterType;

            if (!parameter.IsDefined(typeof(AsParametersAttribute), inherit: true))
            {
                foreach (
                    var finding in _InspectValue(parameter, type, $"Parameter '{parameter.Name}'", takesBody, isService)
                )
                {
                    yield return finding;
                }

                continue;
            }

            foreach (var finding in _InspectDefaults(type, isService))
            {
                yield return finding;
            }

            foreach (var (attributes, memberType, name) in AsParametersMembers.Of(type))
            {
                var member = $"'{_NameOf(type)}.{name}'";

                foreach (var finding in _InspectValue(attributes, memberType, member, takesBody, isService))
                {
                    yield return finding;
                }
            }
        }
    }

    // ASP.NET Core assigns every settable property of a type it creates through a parameterless constructor, with null
    // or an error for a missing value, so an initializer's value is always overwritten.
    private static IEnumerable<string> _InspectDefaults(Type type, IServiceProviderIsService? isService)
    {
        if (AsParametersMembers.IsConstructed(type))
        {
            yield break;
        }

        object? instance = null;
        string? failure = null;

        try
        {
            instance = Activator.CreateInstance(type);
        }
#pragma warning disable CA1031 // The type's own constructor or initializers ran, so any exception means "not checked".
        catch (Exception exception)
#pragma warning restore CA1031
        {
            failure = (exception.InnerException ?? exception).Message;
        }

        if (failure is not null)
        {
            yield return $"'{_NameOf(type)}' could not be created, so its defaults are unchecked: {failure}";
            yield break;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (
                !AsParametersMembers.IsSettable(property)
                || property.GetGetMethod() is null
                || _IsFromServices(property, property.PropertyType, isService)
                || !_HasDefault(property.GetValue(instance), property.PropertyType)
            )
            {
                continue;
            }

            var outcome = _IsNullable(property) ? "binds null" : "answers 400";

            yield return $"'{_NameOf(type)}.{property.Name}' has a default that never applies: a request without the value "
                + $"{outcome}. Declare it nullable without a default and apply the default where the value is read, or "
                + "declare a positional record parameter with a default.";
        }
    }

    private static IEnumerable<string> _InspectValue(
        ICustomAttributeProvider attributes,
        Type type,
        string subject,
        bool takesBody,
        IServiceProviderIsService? isService
    )
    {
        var metadata = attributes.GetCustomAttributes(inherit: true);

        if (metadata.Any(static x => x is IFromFormMetadata))
        {
            // Any TryParse makes the form parameter itself one value. Its members follow form mapping's own rules.
            if (_IsSimple(type) || (type.IsArray && _IsSimple(type.GetElementType()!)))
            {
                yield break;
            }

            foreach (var finding in _InspectForm(type, subject, _IsOptional(attributes), []))
            {
                yield return finding;
            }

            yield break;
        }

        if (metadata.Any(_IsSource))
        {
            yield break;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            var item = type.GetGenericArguments()[0];

            if (isService?.IsService(item) is not true)
            {
                yield return $"{subject} is an IEnumerable<{_NameOf(item)}>, which binds from the registered services, so it "
                    + $"is always empty. Declare it as {_NameOf(item)}[].";
            }

            yield break;
        }

        if (takesBody && type.IsArray && _IsSimple(type.GetElementType()!))
        {
            yield return $"{subject} is an array without a source, which binds from the JSON body on an endpoint that takes "
                + "one and ignores the query string. Mark it [FromQuery], or [FromBody] when the body is the array.";
        }
    }

    private static IEnumerable<string> _InspectForm(Type type, string subject, bool isOptional, HashSet<Type> visited)
    {
        if (isOptional && _WithoutFields(type) is UnsentValue.Refused)
        {
            yield return $"{subject} is optional, but it holds a list of files, which ASP.NET Core finds in every form, so a "
                + "form without it answers 400 for the other members it requires. Move the list of files out of "
                + $"{_NameOf(type)}, or declare its other members as nullable properties without 'required'.";
        }

        // A collection type may hold itself, so each one is unwrapped once.
        HashSet<Type> unwrapped = [];

        while (!_IsFormValue(type) && _ItemType(type) is { } item && unwrapped.Add(type))
        {
            type = item;
        }

        if (_IsFormValue(type))
        {
            yield break;
        }

        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            yield return $"{subject} holds a nullable struct, {_NameOf(type)}, which ASP.NET Core never fills from a form, so it is "
                + $"always null. Declare {_NameOf(underlying)} as a class, or the value as non-nullable.";
            yield break;
        }

        if (typeof(IEnumerable).IsAssignableFrom(type) || !visited.Add(type))
        {
            yield break;
        }

        var constructors = type.GetConstructors();

        if (type.IsAbstract || constructors.Length > 1 || (constructors.Length == 0 && !type.IsValueType))
        {
            yield return $"{subject} holds {_NameOf(type)}, which ASP.NET Core cannot create from a form, so the whole form binds "
                + "null without an error. Declare a class with exactly one public constructor.";
            yield break;
        }

        var members = _FormMembers(type);

        foreach (var member in members)
        {
            var name = $"'{_NameOf(type)}.{member.Name}'";
            var isOptionalMember = _IsOptional(member.Declaration);

            // Binding creates the object once any field was found, and only then refuses a missing one.
            if (
                isOptionalMember
                && member.IsRequired
                && _WithoutFields(member.Type) is UnsentValue.Absent
                && members.Exists(x => !_SameField(x, member) && _CanBeFound(x.Type, []))
            )
            {
                yield return member.Declaration is ParameterInfo
                    ? $"{name} is an optional constructor parameter of a form type, which ASP.NET Core requires, so a form "
                        + "without the field answers 400. Declare it as a nullable property with a setter, and apply a "
                        + "default where the value is read."
                    : $"{name} is required and nullable, so a form without the field answers 400 instead of binding null. "
                        + "Remove 'required', or IsRequired from its [DataMember].";
            }

            foreach (var finding in _InspectForm(member.Type, name, isOptionalMember, visited))
            {
                yield return finding;
            }
        }
    }

    // The members form mapping fills: every constructor parameter, which it always requires, and every settable property
    // no parameter initializes.
    private static List<FormMember> _FormMembers(Type type)
    {
        var parameters = type.GetConstructors() is [var constructor] ? constructor.GetParameters() : [];
        var candidates = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        // A property that a subclass hides with 'new' is not bound.
        var properties = Array.FindAll(candidates, property =>
            !Array.Exists(candidates, x =>
                string.Equals(x.Name, property.Name, StringComparison.Ordinal)
                && x.DeclaringType!.IsSubclassOf(property.DeclaringType!)
            )
        );

        return
        [
            .. parameters.Select(parameter => new FormMember(
                parameter,
                parameter.ParameterType,
                parameter.Name!,
                _FieldOf(AsParametersMembers.Initialized(properties, parameter)) ?? parameter.Name!,
                IsRequired: true
            )),
            .. properties
                .Where(property =>
                    AsParametersMembers.IsSettable(property)
                    && !property.IsDefined(typeof(IgnoreDataMemberAttribute), inherit: true)
                    && !Array.Exists(parameters, x =>
                        string.Equals(x.Name, property.Name, StringComparison.OrdinalIgnoreCase)
                    )
                )
                .Select(property => new FormMember(
                    property,
                    property.PropertyType,
                    property.Name,
                    _FieldOf(property) ?? property.Name,
                    property.IsDefined(typeof(RequiredMemberAttribute), inherit: true)
                        || property.GetCustomAttribute<DataMemberAttribute>()
                            is { IsNameSetExplicitly: true, IsRequired: true }
                )),
        ];
    }

    private static string? _FieldOf(PropertyInfo? property) =>
        property?.GetCustomAttribute<DataMemberAttribute>() is { IsNameSetExplicitly: true } field ? field.Name : null;

    // Two members read from one field are sent, and missed, together.
    private static bool _SameField(FormMember first, FormMember second) =>
        string.Equals(first.Field, second.Field, StringComparison.OrdinalIgnoreCase);

    // What binding makes of a value when the form holds none of its fields.
    private static UnsentValue _WithoutFields(Type type)
    {
        // Binding finds a list of files in every form, empty when the form holds none, and so finds the object around it.
        if (_IsFileList(type))
        {
            return UnsentValue.Bound;
        }

        // Binding looks for a field before it enters a type that holds itself, or it would never stop.
        if (
            _IsFormValue(type)
            || Nullable.GetUnderlyingType(type) is not null
            || typeof(IEnumerable).IsAssignableFrom(type)
            || _IsRecursive(type)
        )
        {
            return UnsentValue.Absent;
        }

        var members = _FormMembers(type).ConvertAll(static x => (x.IsRequired, Value: _WithoutFields(x.Type)));

        if (members.TrueForAll(static x => x.Value is UnsentValue.Absent))
        {
            return UnsentValue.Absent;
        }

        return members.Exists(static x =>
            x.Value is UnsentValue.Refused || (x.IsRequired && x.Value is UnsentValue.Absent)
        )
            ? UnsentValue.Refused
            : UnsentValue.Bound;
    }

    private static bool _IsRecursive(Type type)
    {
        HashSet<Type> visited = [];

        return holds(type);

        bool holds(Type current)
        {
            if (visited.Count > 0 && (current == type || current.IsSubclassOf(type)))
            {
                return true;
            }

            if (_IsFormValue(current) || !visited.Add(current))
            {
                return false;
            }

            return _ItemType(current) is { } item ? holds(item) : _FormMembers(current).Exists(x => holds(x.Type));
        }
    }

    // Whether any form can fill a value of the type.
    private static bool _CanBeFound(Type type, HashSet<Type> visited)
    {
        if (_IsFormValue(type) || _IsFileList(type))
        {
            return true;
        }

        if (Nullable.GetUnderlyingType(type) is not null || !visited.Add(type))
        {
            return false;
        }

        return _ItemType(type) is { } item
            ? _CanBeFound(item, visited)
            : _FormMembers(type).Exists(x => _CanBeFound(x.Type, visited));
    }

    private static bool _IsFileList(Type type) =>
        type == typeof(IFormFileCollection) || type == typeof(IReadOnlyList<IFormFile>);

    // What a collection or a dictionary holds, found through the interface as binding does, so a subclass of one counts.
    private static Type? _ItemType(Type type)
    {
        var item = type.GetInterfaces()
            .Prepend(type)
            .FirstOrDefault(static x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            ?.GetGenericArguments()[0];

        return item is { IsGenericType: true } && item.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)
            ? item.GetGenericArguments()[1]
            : item;
    }

    private static bool _HasDefault(object? value, Type type)
    {
        return value switch
        {
            null => false,
            Array { Length: 0 } => false,
            _ when type.IsValueType => !value.Equals(RuntimeHelpers.GetUninitializedObject(value.GetType()))
                || Nullable.GetUnderlyingType(type) is not null,
            _ => true,
        };
    }

    private static bool _IsOptional(ICustomAttributeProvider declaration)
    {
        return declaration switch
        {
            ParameterInfo parameter => parameter.HasDefaultValue || _IsDeclaredNullable(parameter),
            PropertyInfo property => _IsDeclaredNullable(property),
            _ => false,
        };
    }

    private static bool _IsNullable(PropertyInfo property)
    {
        return property.PropertyType.IsValueType
            ? Nullable.GetUnderlyingType(property.PropertyType) is not null
            : new NullabilityInfoContext().Create(property).WriteState is NullabilityState.Nullable;
    }

    private static bool _IsNullable(ParameterInfo parameter)
    {
        return parameter.ParameterType.IsValueType
            ? Nullable.GetUnderlyingType(parameter.ParameterType) is not null
            : new NullabilityInfoContext().Create(parameter).WriteState is NullabilityState.Nullable;
    }

    // NullabilityInfoContext calls a member declared as an unconstrained T nullable, whatever its argument is, because T
    // could be. The declaration means it only when it says T?.
    private static bool _IsDeclaredNullable(PropertyInfo property)
    {
        if (property.PropertyType.IsValueType || property.DeclaringType is not { IsConstructedGenericType: true } owner)
        {
            return _IsNullable(property);
        }

        var definition = (PropertyInfo)owner.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(property);

        return definition.PropertyType.IsGenericParameter
            ? _IsAnnotated(definition, definition.DeclaringType)
            : _IsNullable(property);
    }

    private static bool _IsDeclaredNullable(ParameterInfo parameter)
    {
        if (
            parameter.ParameterType.IsValueType
            || parameter.Member.DeclaringType is not { IsConstructedGenericType: true } owner
        )
        {
            return _IsNullable(parameter);
        }

        var method = (MethodBase)
            owner.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(parameter.Member);
        var definition = method.GetParameters()[parameter.Position];

        return definition.ParameterType.IsGenericParameter ? _IsAnnotated(definition, method) : _IsNullable(parameter);
    }

    // The compiler writes the annotation on the member, or once on the nearest scope whose members mostly share it.
    private static bool _IsAnnotated(ICustomAttributeProvider member, MemberInfo? scope)
    {
        const byte annotated = 2;

        if (
            member.GetCustomAttributes(typeof(NullableAttribute), inherit: false)
            is [NullableAttribute { NullableFlags: [var flag, ..] }]
        )
        {
            return flag == annotated;
        }

        for (; scope is not null; scope = scope.DeclaringType)
        {
            if (scope.GetCustomAttribute<NullableContextAttribute>(inherit: false) is { } context)
            {
                return context.Flag == annotated;
            }
        }

        return false;
    }

    private static bool _IsFromServices(PropertyInfo property, Type type, IServiceProviderIsService? isService)
    {
        var metadata = property.GetCustomAttributes(inherit: true);

        return metadata.Any(static x => x is IFromServiceMetadata or FromKeyedServicesAttribute)
            || (!metadata.Any(_IsSource) && isService?.IsService(type) is true);
    }

    private static bool _IsSource(object attribute)
    {
        return attribute
            is IFromRouteMetadata
                or IFromQueryMetadata
                or IFromHeaderMetadata
                or IFromBodyMetadata
                or IFromFormMetadata
                or IFromServiceMetadata
                or FromKeyedServicesAttribute;
    }

    // A type form mapping reads from one field. Unlike a parameter's own binding, it finds a parser only through
    // IParsable<T>, so a type with nothing but a static TryParse is filled member by member.
    private static bool _IsFormValue(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        return type == typeof(Uri) || type == typeof(IFormFile) || type.IsEnum || _ImplementsIParsable(type);
    }

    // A type ASP.NET Core reads from one text value when a parameter or an [AsParameters] member has it.
    private static bool _IsSimple(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        return type == typeof(string)
            || type == typeof(StringValues)
            || type == typeof(Uri)
            || type.IsEnum
            || _ImplementsIParsable(type)
            || _HasStaticTryParse(type);
    }

    private static bool _ImplementsIParsable(Type type) =>
        type.GetInterfaces()
            .Any(x =>
                x.IsGenericType
                && x.GetGenericTypeDefinition() == typeof(IParsable<>)
                && x.GetGenericArguments()[0] == type
            );

    private static bool _HasStaticTryParse(Type type)
    {
        var byRef = type.MakeByRefType();

        return type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
                .Any(x => _IsTryParseMethod(x, byRef))
            || type.GetInterfaces()
                .SelectMany(static x => x.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Any(x => _IsTryParseMethod(x, byRef));
    }

    private static bool _IsTryParseMethod(MethodInfo method, Type byRef)
    {
        if (
            method.Name is not "TryParse"
            || method.IsGenericMethod
            || method.IsAbstract
            || method.ReturnType != typeof(bool)
        )
        {
            return false;
        }

        return method.GetParameters() switch
        {
            [{ ParameterType: var text }, { IsOut: true, ParameterType: var result }] => text == typeof(string)
                && result == byRef,
            [{ ParameterType: var text }, { ParameterType: var format }, { IsOut: true, ParameterType: var result }] =>
                text == typeof(string) && format == typeof(IFormatProvider) && result == byRef,
            _ => false,
        };
    }

    // ASP.NET Core infers the body for a complex value or an array only when no method of the endpoint lacks one.
    private static bool _TakesBody(Endpoint endpoint)
    {
        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];

        return !methods.Any(static method =>
            HttpMethods.IsGet(method)
            || HttpMethods.IsDelete(method)
            || HttpMethods.IsHead(method)
            || HttpMethods.IsOptions(method)
            || HttpMethods.IsTrace(method)
            || HttpMethods.IsConnect(method)
        );
    }

    private static string _NameOf(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return _NameOf(underlying) + "?";
        }

        // A type nested in a generic one is generic too, but its own name carries no arity.
        var arity = type.Name.IndexOf('`', StringComparison.Ordinal);

        if (arity < 0)
        {
            return type.Name;
        }

        return $"{type.Name.AsSpan(0, arity)}<{string.Join(", ", type.GetGenericArguments().Select(_NameOf))}>";
    }

    internal static string Describe(Endpoint endpoint)
    {
        if (endpoint is not RouteEndpoint route)
        {
            return endpoint.DisplayName ?? endpoint.GetType().Name;
        }

        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        var verb = methods is null || methods.Count == 0 ? "ANY" : string.Join(',', methods);

        return $"{verb} /{(route.RoutePattern.RawText ?? string.Empty).TrimStart('/')}";
    }

    // Two clashing endpoints often share a route, so the handler is what tells the reader which two they are.
    private static string _DescribeWithHandler(Endpoint endpoint)
    {
        const string separator = " => ";
        var name = endpoint.DisplayName ?? "";
        var handler = name.IndexOf(separator, StringComparison.Ordinal);

        if (handler >= 0)
        {
            return $"{Describe(endpoint)} ({name[(handler + separator.Length)..]})";
        }

        // The default name of a lambda repeats the verb and the route, which the description already has.
        var isDefault =
            name.Length == 0
            || (
                endpoint is RouteEndpoint { RoutePattern.RawText: { } route }
                && endpoint.Metadata.GetMetadata<ActionDescriptor>() is null
                && name.EndsWith(route, StringComparison.Ordinal)
            );

        return isDefault ? Describe(endpoint) : $"{Describe(endpoint)} ({name})";
    }

    // The name as C# writes it, so a reader can copy it into typeof.
    private static string _FullNameOf(Type type) => type.ToString().Replace('+', '.');

    [DoesNotReturn]
    private static void _Fail(string message)
    {
        AssertionEngine.TestFramework.Throw(message);
        throw new InvalidOperationException(message);
    }

    /// <summary>A value form mapping reads into a form type.</summary>
    /// <param name="Declaration">The constructor parameter or the property that declares it.</param>
    /// <param name="Type">The declared type.</param>
    /// <param name="Name">The declared name.</param>
    /// <param name="Field">The name of the form field.</param>
    /// <param name="IsRequired">Whether binding refuses an object without it.</param>
    private sealed record FormMember(
        ICustomAttributeProvider Declaration,
        Type Type,
        string Name,
        string Field,
        bool IsRequired
    );

    private enum UnsentValue
    {
        /// <summary>Binding finds nothing and leaves the value out.</summary>
        Absent = 0,

        /// <summary>Binding creates the value anyway.</summary>
        Bound = 1,

        /// <summary>Binding creates the value anyway and misses a member it requires.</summary>
        Refused = 2,
    }
}
