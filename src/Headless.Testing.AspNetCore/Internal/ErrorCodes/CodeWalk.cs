// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Api;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>Follows calls from the endpoints of a host through the named assemblies.</summary>
/// <remarks>
/// It enters only the named assemblies. Everything it cannot follow is recorded on the code that makes the call, never
/// dropped.
/// </remarks>
internal sealed class CodeWalk
{
    private const string _DomainEventHandler = "Headless.Domain.IDomainEventHandler`1";

    // A generic method that calls itself with a type built from its own never ends.
    private const int _MaxTypeDepth = 10;

    private readonly HashSet<Assembly> _assemblies;
    private readonly HostServices _services;
    private readonly HashSet<Type> _enumerated;
    private readonly Type[] _types;
    private readonly HashSet<Type> _supertypes;
    private readonly Type? _eventHandler;
    private readonly Dictionary<CodeLocation, CodeNode> _nodes = [];
    private readonly Queue<CodeNode> _unread = [];
    private readonly Dictionary<Assembly, bool> _isOutside = [];
    private readonly Dictionary<Type, Type[]> _assignable = [];
    private readonly Dictionary<Type, MethodBase[]> _callbacks = [];
    private readonly Dictionary<Type, (IReadOnlyList<CodeLocation> Targets, string? Problem)> _requests = [];
    private readonly HashSet<Type> _createdTypes = [];
    private readonly Dictionary<Type, List<(CodeNode Node, MethodInfo Method, MethodCall Call)>> _serviceCalls = [];
    private readonly HashSet<Type> _createdDelegates = [];
    private readonly HashSet<(CodeNode Node, Type Type)> _storedDelegates = [];
    private readonly HashSet<Type> _createdClosures = [];
    private readonly HashSet<(CodeNode Node, FieldInfo Field)> _capturedDelegates = [];
    private readonly HashSet<CodeNode> _serviceConstructors = [];

    private CodeWalk(HashSet<Assembly> assemblies, HostServices services, HashSet<Type> enumerated)
    {
        _assemblies = assemblies;
        _services = services;
        _enumerated = enumerated;
        _types =
        [
            .. assemblies
                .SelectMany(static x => CodeAssembly.Of(x).Types)
                .Where(static x => !MemberNames.IsGenerated(x)),
        ];
        _supertypes = [.. _types.SelectMany(_SupertypesOf)];
        _eventHandler = AppDomain
            .CurrentDomain.GetAssemblies()
            .Select(static x => x.GetType(_DomainEventHandler, throwOnError: false))
            .FirstOrDefault(static x => x is not null);
    }

    /// <summary>The assemblies that can create errors but were not named, with the code that calls each first.</summary>
    public Dictionary<Assembly, CodeNode> Outside { get; } = [];

    /// <summary>Walks from every root and returns the node each one starts at.</summary>
    public static (CodeWalk Walk, IReadOnlyList<CodeNode> Roots) Run(
        HashSet<Assembly> assemblies,
        HostServices services,
        IReadOnlyList<CodeLocation> roots
    )
    {
        HashSet<Type> enumerated = [];

        while (true)
        {
            var known = enumerated.Count;
            var walk = new CodeWalk(assemblies, services, enumerated);
            CodeNode[] nodes = [.. roots.Select(walk._AddRoot)];
            walk._ReadAll();

            // Code that asks for every registration of a service was found after some calls had counted only the last.
            if (enumerated.Count == known)
            {
                return (walk, nodes);
            }
        }
    }

    private CodeNode _AddRoot(CodeLocation location)
    {
        location = location with { Method = _Normalize(location.Method) };
        var node = _Add(location);
        node.IsRoot = true;

        if (location.Self is { } self)
        {
            _EnterConstructors(node, self);
        }

        foreach (var parameter in location.Method.GetParameters())
        {
            _EnterParameter(node, parameter.ParameterType);

            if (!parameter.IsDefined(typeof(AsParametersAttribute), inherit: true))
            {
                continue;
            }

            foreach (var (_, type, _) in AsParametersMembers.Of(parameter.ParameterType))
            {
                _EnterParameter(node, type);
            }
        }

        if (_IsNamed(location.Method))
        {
            return node;
        }

        _CheckOutside(node, location.Method.Module.Assembly);

        // A framework helper binds the request and sends it itself.
        foreach (var parameter in location.Method.GetParameters())
        {
            if (parameter.ParameterType.IsAssignableTo(typeof(IBaseRequest)))
            {
                _Send(node, StackValue.Of(parameter.ParameterType));
            }
        }

        if (location.Self is { } controller)
        {
            _EnterCallbacks(node, controller);
        }

        return node;
    }

    // Binding creates the value from the request, or takes it from the services.
    private void _EnterParameter(CodeNode node, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type.IsAssignableTo(typeof(Delegate)))
        {
            node.Unseen.Add(
                $"takes a {MemberNames.Of(type)} from the services, and the check cannot see what it calls"
            );
        }

        if (!_IsWritten(type))
        {
            return;
        }

        _EnterService(node, type);

        foreach (
            var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy)
        )
        {
            if (method is { Name: "BindAsync" or "TryParse", IsGenericMethod: false })
            {
                _Enter(node, new(method), call: null);
            }
        }
    }

    private CodeNode _Add(CodeLocation location)
    {
        if (!_nodes.TryGetValue(location, out var node))
        {
            node = new(location);
            _nodes.Add(location, node);
            _unread.Enqueue(node);
        }

        return node;
    }

    private void _ReadAll()
    {
        while (_unread.TryDequeue(out var node))
        {
            if (!_IsNamed(node.Location.Method))
            {
                continue;
            }

            var facts = CodeAssembly.Of(node.Location.Method.Module.Assembly).Read(node.Location);

            if (facts.Problem is { } problem)
            {
                node.Unseen.Add($"has a body the check cannot read: {problem}");
            }

            foreach (var field in facts.StaticFields)
            {
                _EnterInitializer(node, field);
            }

            foreach (var call in facts.Calls)
            {
                _Visit(node, call);
            }

            _capturedDelegates.UnionWith(facts.CapturedDelegates.Select(x => (node, x)));
        }

        foreach (var (node, field) in _capturedDelegates)
        {
            if (_IsFromStartup(field))
            {
                node.Unseen.Add(
                    $"uses a {MemberNames.Of(field.FieldType)} that the code around the endpoint got as '{field.Name}', "
                        + "and the check cannot see what it calls"
                );
            }
        }

        foreach (var (node, type) in _storedDelegates)
        {
            if (!_createdDelegates.Contains(type))
            {
                node.Unseen.Add(
                    $"calls a stored {MemberNames.Of(type)}, and no code an endpoint reaches creates such a delegate"
                );
            }
        }
    }

    private void _Visit(CodeNode node, MethodCall call)
    {
        var method = call.Method;
        var owner = method.DeclaringType;

        if (CodeAssembly.TryGetError(method, out var error))
        {
            var kind = ((MethodInfo)method).ReturnType;

            if (kind != typeof(ValidationError))
            {
                node.Errors.Add(new(error.Code, MemberNames.Of(method), kind));
            }

            return;
        }

        if (_IsError(call, out var use))
        {
            if (use is not null)
            {
                _Create(node, use, call.Arguments.ElementAtOrDefault(use.Position) ?? StackValue.Unknown);
            }

            return;
        }

        if (_IsLateBound(method))
        {
            node.Unseen.Add("calls a method through reflection or 'dynamic'");
            return;
        }

        if (call.Receiver?.Field?.DeclaringType?.IsAssignableTo(typeof(CallSite)) is true)
        {
            // The delegate of a 'dynamic' call, which its binder reported.
            return;
        }

        if (call.Kind is CallKind.New && MemberNames.IsGenerated(owner!))
        {
            _createdClosures.Add(owner!);
        }

        if (owner is not null && typeof(Delegate).IsAssignableFrom(owner))
        {
            _VisitDelegate(node, call, owner);
            return;
        }

        if (method is MethodInfo { IsGenericMethod: true } && _CreatesServices(owner))
        {
            _EnterRequested(node, method.GetGenericArguments()[0], method.Name);
        }

        if (call.Kind is CallKind.New)
        {
            _EnterEventHandlers(node, owner!);
            _EnterCallbacks(node, owner!);
            _EnterServiceCalls(owner!);
        }

        if (!_IsNamed(method))
        {
            _SendArguments(node, call);

            // The framework's method may call what the application's type overrides.
            if (method is MethodInfo && owner != typeof(object) && call.Receiver?.Type is { } type)
            {
                _EnterCallbacks(node, type);
            }
        }

        _EnterTargets(node, call);
    }

    private void _VisitDelegate(CodeNode node, MethodCall call, Type type)
    {
        if (call.Kind is CallKind.New)
        {
            _createdDelegates.Add(type);
        }
        else if (
            string.Equals(call.Method.Name, nameof(Action.Invoke), StringComparison.Ordinal)
            && ((call.Receiver is { Field: { } field } && !_IsClosure(field)) || call.Receiver is { Source: not null })
        )
        {
            // A delegate from a parameter or a variable was created by code the walk reads. A stored one may come from
            // startup code.
            _storedDelegates.Add((node, type));
        }
    }

    #region Errors

    // A code counts where the application creates the error, so the walk stops at whatever creates it.
    private static bool _IsError(MethodCall call, out ParameterUse? use)
    {
        var method = call.Method;
        use = null;

        if (
            method.DeclaringType is not { } type
            || type.Assembly != typeof(Error).Assembly
            || !type.IsAssignableTo(typeof(Error))
        )
        {
            return false;
        }

        var isCode = string.Equals(method.Name, $"set_{nameof(Error.Code)}", StringComparison.Ordinal);

        if (!isCode && method is not ConstructorInfo and not { IsStatic: true })
        {
            return false;
        }

        var parameter = isCode
            ? method.GetParameters()[0]
            : Array.Find(method.GetParameters(), static x =>
                x.ParameterType == typeof(string) && string.Equals(x.Name, "code", StringComparison.Ordinal)
            );
        var created =
            !isCode && method is MethodInfo { ReturnType: var returned } ? returned
            : isCode && call.Receiver?.Type is { } changed && changed.IsAssignableTo(type) ? changed
            : type;

        // Without a code of its own it is a common error, which says no more than its status. Validation codes belong to
        // the validators.
        if (parameter is not null && created != typeof(ValidationError))
        {
            use = new(parameter.Position, MemberNames.Of(method), created);
        }

        return true;
    }

    private void _Create(CodeNode node, ParameterUse use, StackValue code)
    {
        if (code.Texts is { } texts)
        {
            node.Errors.UnionWith(texts.Select(x => new CreatedError(x, use.Name!, use.Type)));
        }
        else if (code.Parameter is { } position)
        {
            _Use(node, use with { Position = position });
        }
        else if (
            code.Source is not { Name: "get_Code" } source
            || source.DeclaringType?.IsAssignableTo(typeof(Error)) is not true
        )
        {
            // The code of another error was counted where that one was created.
            node.Unseen.Add($"creates an error ({use.Name}) whose code is no constant");
        }
    }

    private void _Use(CodeNode node, ParameterUse use)
    {
        if (!node.ParameterUses.Add(use))
        {
            return;
        }

        if (node.IsRoot)
        {
            _Supply(node, use, node, call: null);
        }

        foreach (var (from, call) in node.Callers.ToArray())
        {
            _Supply(node, use, from, call);
        }
    }

    private void _Supply(CodeNode node, ParameterUse use, CodeNode from, MethodCall? call)
    {
        if (call is null || use.Position >= call.Arguments.Length)
        {
            node.Unseen.Add(
                use.Name is null
                    ? $"sends a request it gets as an argument, and the check knows it only as {MemberNames.Of(use.Type)}"
                    : $"creates an error ({use.Name}) whose code is an argument the check cannot read"
            );
        }
        else if (use.Name is null)
        {
            _Send(from, call.Arguments[use.Position].As(use.Type));
        }
        else
        {
            _Create(from, use, call.Arguments[use.Position]);
        }
    }

    #endregion

    #region Requests and events

    private void _SendArguments(CodeNode node, MethodCall call)
    {
        if (call.Kind is not CallKind.Call)
        {
            return;
        }

        var parameters = call.Method.GetParameters();

        for (var index = 0; index < parameters.Length; index++)
        {
            var type = parameters[index].ParameterType;

            if (!type.IsAssignableTo(typeof(IBaseRequest)))
            {
                continue;
            }

            var declared = _DefinitionOf(call.Method).GetParameters()[index].ParameterType;

            // A method that takes any T does not send it.
            if (
                !declared.IsGenericParameter
                || Array.Exists(declared.GetGenericParameterConstraints(), static x =>
                    x.IsAssignableTo(typeof(IBaseRequest))
                )
            )
            {
                _Send(node, call.Arguments[index].As(type));
            }
        }
    }

    private void _Send(CodeNode node, StackValue request)
    {
        if (request.Type is not { } type || !type.IsAssignableTo(typeof(IBaseRequest)))
        {
            // A null request, which the receiver refuses.
            return;
        }

        if (type.IsInterface && type.Assembly == typeof(IBaseRequest).Assembly)
        {
            if (request.Parameter is { } position)
            {
                _Use(node, new(position, Name: null, type));
            }
            else
            {
                node.Unseen.Add($"sends a request the check knows only as {MemberNames.Of(type)}");
            }

            return;
        }

        foreach (var sent in request.IsExact ? [type] : _AssignableTo(type))
        {
            var (targets, problem) = _HandlersOf(sent);

            if (problem is not null)
            {
                node.Unseen.Add(problem);
            }

            foreach (var target in targets)
            {
                _EnterCreated(node, target);
            }
        }
    }

    private (IReadOnlyList<CodeLocation> Targets, string? Problem) _HandlersOf(Type request)
    {
        if (_requests.TryGetValue(request, out var found))
        {
            return found;
        }

        var behaviors = _FindAll(typeof(IRequestBehavior), out var problem);
        var targets = new List<CodeLocation>();

        foreach (var contract in request.GetInterfaces())
        {
            Type response;
            Type service;

            if (contract == typeof(IRequest))
            {
                // Dispatch uses a type of its own for "no response", which no behavior can name.
                response = typeof(ValueTuple);
                service = typeof(IRequestHandler<>).MakeGenericType(request);
            }
            else if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IRequest<>))
            {
                response = contract.GetGenericArguments()[0];
                service = typeof(IRequestHandler<,>).MakeGenericType(request, response);
            }
            else
            {
                continue;
            }

            if (_services.Find(service, all: false) is not { Count: > 0 } handlers)
            {
                problem = $"sends {MemberNames.Of(request)}, for which the host has no handler it can create";
                continue;
            }

            var handle = service.GetMethod(nameof(IRequestHandler<>.Handle))!;
            var next = typeof(IRequestBehavior).GetMethod(nameof(IRequestBehavior.Handle))!;

            targets.AddRange(handlers.SelectMany(x => _Created(x, handle)));
            targets.AddRange(behaviors.SelectMany(x => _Created(x, next.MakeGenericMethod(request, response))));
        }

        found = (targets, problem);
        _requests.Add(request, found);

        return found;
    }

    // An event counts as raised where it is created. Its handlers run before the request ends, and their errors fail it.
    private void _EnterEventHandlers(CodeNode node, Type type)
    {
        if (_eventHandler is null || type.IsValueType || type.IsByRefLike || !_IsWritten(type))
        {
            return;
        }

        var service = _eventHandler.MakeGenericType(type);

        var handlers = _FindAll(service, out var problem);

        foreach (var handler in handlers)
        {
            foreach (var target in _Created(handler, service.GetMethods()[0]))
            {
                _EnterCreated(node, target);
            }
        }

        if (problem is not null)
        {
            node.Unseen.Add(problem);
        }
    }

    // One registration that needs a request to be created would otherwise hide all the others.
    private IReadOnlyCollection<Type> _FindAll(Type service, out string? problem)
    {
        var found = _services.Find(service, all: true);
        var types = found ?? _AssignableTo(service);

        problem =
            found is null && types.Count == 0
                ? $"runs every {MemberNames.Of(service)} of the host, and the host cannot create one outside a request"
                : null;

        return types;
    }

    #endregion

    #region Targets

    private void _EnterTargets(CodeNode node, MethodCall call)
    {
        var method = call.Method;
        var receiver = call.Receiver;

        if (!call.IsVirtual || method is not MethodInfo { IsVirtual: true } named)
        {
            var self =
                call.Kind is CallKind.New ? method.DeclaringType
                : receiver is { IsExact: true } ? receiver.Type
                : null;

            _Enter(node, new(method, self), call);
            return;
        }

        var owner = method.DeclaringType!;
        var type = receiver?.Type is { } known && known.IsAssignableTo(owner) ? known : owner;

        if (type is { IsInterface: false } && (receiver is { IsExact: true } || type.IsSealed))
        {
            _EnterImplementation(node, type, named, call);
            return;
        }

        foreach (var candidate in _CandidatesFor(node, type, named, call))
        {
            _EnterImplementation(node, candidate, named, call);
        }
    }

    // Code can also hand out an instance it creates itself where the host registers another type.
    private void _EnterServiceCalls(Type created)
    {
        if (!_IsWritten(created) || created.IsByRefLike || !_createdTypes.Add(created))
        {
            return;
        }

        foreach (var (service, calls) in _serviceCalls)
        {
            if (!created.IsAssignableTo(service))
            {
                continue;
            }

            foreach (var (node, method, call) in calls)
            {
                _EnterImplementation(node, created, method, call);
            }
        }
    }

    private void _EnterImplementation(CodeNode node, Type type, MethodInfo method, MethodCall call)
    {
        if (_Implement(type, method) is { } target)
        {
            _Enter(node, target, call);
        }
    }

    private Type[] _CandidatesFor(CodeNode node, Type type, MethodInfo method, MethodCall call)
    {
        var named = _AssignableTo(type);

        if (type is { IsInterface: false, IsAbstract: false })
        {
            return named;
        }

        var isEnumerated = _enumerated.Contains(type) || _assemblies.Any(x => CodeAssembly.Of(x).TakesAll(type));
        var registered = _services.Find(type, isEnumerated);

        // What the framework does behind its own interface is its own answer, and what the application does there needs
        // its assembly.
        if (named.Length == 0 && !_IsWritten(type))
        {
            _CheckOutside(node, type.Assembly);

            foreach (var implementation in registered ?? [])
            {
                _CheckOutside(node, implementation.Assembly);
            }

            return [];
        }

        if (registered is null && named.Length > 0)
        {
            // Which one the host picks is unknown, so each of them counts.
            foreach (var candidate in named)
            {
                _EnterConstructors(node, candidate);
            }

            return named;
        }

        if (registered is { Count: > 0 })
        {
            foreach (var created in registered)
            {
                _EnterConstructors(node, created);
            }

            // A decorator gets the service it wraps from its own registration, not from the provider.
            var isDecorator = MemberNames.WrittenTypeOf(node.Location.Method)?.IsAssignableTo(type) is true;

            if (isDecorator)
            {
                return [.. registered.Union(named)];
            }

            if (!_serviceCalls.TryGetValue(type, out var calls))
            {
                _serviceCalls.Add(type, calls = []);
            }

            calls.Add((node, method, call));

            // An object that startup code captured can be of any type.
            return call.Receiver?.Field is { } field && _IsFromStartup(field)
                ? [.. registered.Union(named)]
                : [.. registered.Union(_createdTypes.Where(x => x.IsAssignableTo(type)))];
        }

        if (!_IsWritten(type))
        {
            // The walk entered the implementation where the code creates it.
            return [];
        }

        if (named.Length == 0)
        {
            node.Unseen.Add(
                $"calls {MemberNames.Of(method)}, and neither the host nor a named assembly has an implementation the "
                    + "check can find"
            );
        }

        return named;
    }

    private void _EnterInitializer(CodeNode node, FieldInfo field)
    {
        if (
            field.DeclaringType is not { TypeInitializer: { } initializer } type
            || field.FieldType.IsPrimitive
            || field.FieldType == typeof(string)
            || !_IsWritten(type)
        )
        {
            return;
        }

        _Enter(node, new(initializer, Self: null, field), call: null);
    }

    private void _EnterConstructors(CodeNode node, Type type)
    {
        foreach (var constructor in _ConstructorsOf(type))
        {
            _EnterCreated(node, constructor);
        }
    }

    // The service provider creates what a constructor takes before it runs it.
    private void _EnterCreated(CodeNode node, CodeLocation target)
    {
        var next = _Enter(node, target, call: null);

        if (next is null || target.Method is not ConstructorInfo || !_serviceConstructors.Add(next))
        {
            return;
        }

        foreach (var parameter in target.Method.GetParameters())
        {
            _EnterService(next, parameter.ParameterType);
        }
    }

    // An interface is entered where it is called.
    private void _EnterService(CodeNode node, Type type)
    {
        if (_IsWritten(type) && type is { IsInterface: false, IsAbstract: false })
        {
            _EnterServiceCalls(type);
            _EnterConstructors(node, type);
        }
    }

    private void _EnterRequested(CodeNode node, Type type, string method)
    {
        if (method.EndsWith("Services", StringComparison.Ordinal))
        {
            _enumerated.Add(type);
        }
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            _enumerated.Add(type.GetGenericArguments()[0]);
        }
        else
        {
            _EnterService(node, type);
        }
    }

    // "new T()" compiles to a call of Activator.
    private static bool _CreatesServices(Type? type) =>
        type == typeof(ServiceProviderServiceExtensions)
        || type == typeof(ServiceProviderKeyedServiceExtensions)
        || type == typeof(ActivatorUtilities)
        || type == typeof(Activator);

    // What the service provider runs when it creates the type, and then the call.
    private IEnumerable<CodeLocation> _Created(Type type, MethodInfo method)
    {
        return _Implement(type, method) is { } target ? [.. _ConstructorsOf(type), target] : [];
    }

    private IEnumerable<CodeLocation> _ConstructorsOf(Type type)
    {
        return _IsWritten(type)
            ? type.GetConstructors(BindingFlags.Instance | BindingFlags.Public).Select(x => new CodeLocation(x, type))
            : [];
    }

    // Code outside the named assemblies gets the object and may call what its type implements for it.
    private void _EnterCallbacks(CodeNode node, Type type)
    {
        if (!_IsWritten(type) || type.IsInterface)
        {
            return;
        }

        if (!_callbacks.TryGetValue(type, out var callbacks))
        {
            callbacks = _FindCallbacks(type);
            _callbacks.Add(type, callbacks);
        }

        foreach (var callback in callbacks)
        {
            _Enter(node, new(callback, type), call: null);
        }
    }

    private MethodBase[] _FindCallbacks(Type type)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        if (type.IsByRefLike)
        {
            return [];
        }

        var overrides = type.GetMethods(instance)
            .Where(x =>
                x.IsVirtual
                && _IsNamed(x)
                && x.GetBaseDefinition().DeclaringType is { } origin
                && origin != typeof(object)
                && !_assemblies.Contains(origin.Assembly)
            );
        var implementations = type.GetInterfaces()
            .Where(x =>
                !_assemblies.Contains(x.Assembly)
                && !(x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IEquatable<>))
            )
            .SelectMany(x => type.GetInterfaceMap(x).TargetMethods)
            .Where(x => x is { ContainsGenericParameters: false } && _IsNamed(x));

        return
        [
            .. overrides
                .Where(static x => !x.ContainsGenericParameters)
                .Concat(implementations)
                .Select(_Normalize)
                .Distinct(),
        ];
    }

    private CodeNode? _Enter(CodeNode node, CodeLocation target, MethodCall? call)
    {
        var method = _Normalize(target.Method);

        if (!_IsNamed(method))
        {
            _CheckOutside(node, method.Module.Assembly);
            return null;
        }

        if (_NestsTooDeep(method, target.Self))
        {
            node.Unseen.Add($"calls {MemberNames.Of(method)} with type arguments that nest without an end");
            return null;
        }

        if (method.GetMethodBody() is null)
        {
            return null;
        }

        var type = method.DeclaringType!;

        // The instance of a closure says nothing, but the code in it works on the instance around it.
        var self =
            MemberNames.IsGenerated(type) ? node.Location.Self
            : method.IsStatic || type.IsSealed ? null
            : target.Self;
        var next = _Add(new(method, self, target.Field));

        node.Next.Add(next);

        if (call is { Kind: CallKind.Reference })
        {
            call = null;
        }

        if (next.Callers.Add((node, call)))
        {
            foreach (var use in next.ParameterUses.ToArray())
            {
                _Supply(next, use, node, call);
            }
        }

        return next;
    }

    private static bool _NestsTooDeep(MethodBase method, Type? self)
    {
        return (self is not null && nests(self, 0))
            || nests(method.DeclaringType!, 0)
            || (method.IsGenericMethod && Array.Exists(method.GetGenericArguments(), static x => nests(x, 1)));

        static bool nests(Type type, int depth) =>
            depth > _MaxTypeDepth
            || (type.HasElementType && nests(type.GetElementType()!, depth + 1))
            || (type.IsGenericType && Array.Exists(type.GetGenericArguments(), x => nests(x, depth + 1)));
    }

    private void _CheckOutside(CodeNode node, Assembly assembly)
    {
        if (!_assemblies.Contains(assembly) && _CanCreateErrors(assembly))
        {
            Outside.TryAdd(assembly, node);
        }
    }

    // An assembly that creates none itself still hides the ones it calls. The framework answers its own codes, and
    // declares them itself.
    private bool _CanCreateErrors(Assembly assembly)
    {
        if (_isOutside.TryGetValue(assembly, out var known))
        {
            return known;
        }

        var canCreate =
            !assembly.IsDynamic
            && !_IsFramework(assembly.GetName())
            && Array.Exists(assembly.GetReferencedAssemblies(), x =>
                string.Equals(x.Name, typeof(Error).Assembly.GetName().Name, StringComparison.Ordinal)
                || (!_IsFramework(x) && _Load(x) is { } referenced && _CanCreateErrors(referenced))
            );
        _isOutside.Add(assembly, canCreate);

        return canCreate;
    }

    private static bool _IsFramework(AssemblyName name)
    {
        return name.Name is null or "System" or "mscorlib" or "netstandard"
            || name.Name.StartsWith("Headless.", StringComparison.Ordinal)
            || name.Name.StartsWith("System.", StringComparison.Ordinal)
            || name.Name.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    private static Assembly? _Load(AssemblyName name)
    {
        var loaded = Array.Find(AppDomain.CurrentDomain.GetAssemblies(), x =>
            string.Equals(x.GetName().Name, name.Name, StringComparison.Ordinal)
        );

        if (loaded is not null)
        {
            return loaded;
        }

        try
        {
            return Assembly.Load(name);
        }
        catch (Exception exception) when (exception is BadImageFormatException or IOException)
        {
            // What is not deployed cannot run.
            return null;
        }
    }

    private static CodeLocation? _Implement(Type type, MethodInfo method)
    {
        var found = method.DeclaringType!.IsInterface ? _ImplementInterface(type, method) : _Override(type, method);

        return found is null ? null : new(found, type);
    }

    private static MethodInfo? _ImplementInterface(Type type, MethodInfo method)
    {
        if (type.IsArray || type.IsInterface || type.ContainsGenericParameters)
        {
            return null;
        }

        var definition = method.IsGenericMethod ? method.GetGenericMethodDefinition() : method;

        // A variant interface is implemented under other type arguments than the call names.
        foreach (var contract in type.GetInterfaces().Where(x => x.IsAssignableTo(method.DeclaringType)))
        {
            var map = type.GetInterfaceMap(contract);
            var index = Array.FindIndex(map.InterfaceMethods, x => x.HasSameMetadataDefinitionAs(definition));

            if (index >= 0 && map.TargetMethods[index] is { } target)
            {
                return method.IsGenericMethod ? target.MakeGenericMethod(method.GetGenericArguments()) : target;
            }
        }

        return null;
    }

    private static MethodInfo? _Override(Type type, MethodInfo method)
    {
        const BindingFlags declared =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        var definition = (method.IsGenericMethod ? method.GetGenericMethodDefinition() : method).GetBaseDefinition();

        for (var current = type; current is not null && current != method.DeclaringType; current = current.BaseType)
        {
            var found = Array.Find(current.GetMethods(declared), x =>
                x.IsVirtual
                && string.Equals(x.Name, method.Name, StringComparison.Ordinal)
                && x.GetBaseDefinition().HasSameMetadataDefinitionAs(definition)
            );

            if (found is not null)
            {
                return method.IsGenericMethod ? found.MakeGenericMethod(method.GetGenericArguments()) : found;
            }
        }

        return method;
    }

    /// <summary>
    /// The types of the named assemblies that code can create and that are <paramref name="type"/>, itself included. A
    /// generic type counts closed over the arguments of <paramref name="type"/>, as far as those decide its own.
    /// </summary>
    private Type[] _AssignableTo(Type type)
    {
        if (!_assignable.TryGetValue(type, out var types))
        {
            types =
            [
                .. (_supertypes.Contains(type.IsGenericType ? type.GetGenericTypeDefinition() : type) ? _types : [])
                    .Where(static x => x is { IsAbstract: false, IsInterface: false })
                    .Select(x => x.IsGenericTypeDefinition ? _Close(x, type) : x)
                    .OfType<Type>()
                    .Where(x => x.IsAssignableTo(type))
                    .Union(type is { IsAbstract: false, IsInterface: false } ? [type] : []),
            ];
            _assignable.Add(type, types);
        }

        return types;
    }

    private static IEnumerable<Type> _SupertypesOf(Type type)
    {
        foreach (var contract in type.GetInterfaces())
        {
            yield return contract.IsGenericType ? contract.GetGenericTypeDefinition() : contract;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current.IsGenericType ? current.GetGenericTypeDefinition() : current;
        }
    }

    private static Type? _Close(Type definition, Type type)
    {
        if (!type.IsConstructedGenericType)
        {
            return null;
        }

        var generic = type.GetGenericTypeDefinition();
        List<Type> contracts = [.. definition.GetInterfaces()];

        for (var current = definition; current is not null; current = current.BaseType)
        {
            contracts.Add(current);
        }

        if (contracts.Find(x => x.IsGenericType && x.GetGenericTypeDefinition() == generic) is not { } matched)
        {
            return null;
        }

        var parameters = matched.GetGenericArguments();
        var arguments = type.GetGenericArguments();
        var closed = Array.ConvertAll(definition.GetGenericArguments(), x =>
            Array.IndexOf(parameters, x) is >= 0 and var index ? arguments[index] : null
        );

        if (Array.Exists(closed, static x => x is null))
        {
            return null;
        }

        try
        {
            return definition.MakeGenericType(closed!);
        }
        catch (ArgumentException)
        {
            // A constraint refuses the arguments, so the type cannot be the implementation.
            return null;
        }
    }

    #endregion

    private bool _IsNamed(MethodBase method) => _assemblies.Contains(method.Module.Assembly);

    // An array belongs to the assembly of its items.
    private bool _IsWritten(Type type) =>
        !type.HasElementType && _assemblies.Contains(type.Assembly) && !MemberNames.IsGenerated(type);

    private static bool _IsClosure(FieldInfo field) => MemberNames.IsGenerated(field.DeclaringType!);

    // The code that maps an endpoint creates the closure of its lambda, and the walk starts inside it. A closure that is
    // a struct never leaves the method that fills it.
    private bool _IsFromStartup(FieldInfo field) =>
        field.DeclaringType is { IsValueType: false } type && _IsClosure(field) && !_createdClosures.Contains(type);

    private static bool _IsLateBound(MethodBase method)
    {
        if (method.DeclaringType is not { } type)
        {
            return false;
        }

        if (string.Equals(type.FullName, "Microsoft.CSharp.RuntimeBinder.Binder", StringComparison.Ordinal))
        {
            return true;
        }

        return method.Name switch
        {
            nameof(MethodBase.Invoke) => type.IsAssignableTo(typeof(MethodBase))
                || type == typeof(MethodInvoker)
                || type == typeof(ConstructorInvoker),
            nameof(PropertyInfo.GetValue) or nameof(PropertyInfo.SetValue) => type.IsAssignableTo(typeof(PropertyInfo)),
            nameof(Delegate.DynamicInvoke) => type.IsAssignableTo(typeof(Delegate)),
            nameof(Activator.CreateInstance) => !method.IsGenericMethod
                && (type == typeof(Activator) || type == typeof(ActivatorUtilities)),
            _ => false,
        };
    }

    private static MethodBase _DefinitionOf(MethodBase method)
    {
        if (method is MethodInfo { IsGenericMethod: true } generic)
        {
            method = generic.GetGenericMethodDefinition();
        }

        return method.DeclaringType is { IsConstructedGenericType: true } type
            ? (MethodBase)type.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(method)
            : method;
    }

    // Reflection tells an inherited method apart from the same method of its own type. The walk must not.
    private static MethodBase _Normalize(MethodBase method)
    {
        return method.DeclaringType is { } type && method.ReflectedType != type
            ? MethodBase.GetMethodFromHandle(method.MethodHandle, type.TypeHandle)!
            : method;
    }
}
