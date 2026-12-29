// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;

namespace Tests;

/// <summary>
/// Calls every public extension member of a class by reflection, so a member added later is covered with no new test. The
/// first parameter of each compiled method is the receiver.
/// </summary>
/// <remarks>
/// To use this class, link it: <c>&lt;Compile Include="..\ExtensionMembers.cs" Link="ExtensionMembers.cs" /&gt;</c>.
/// </remarks>
internal static class ExtensionMembers
{
    /// <summary>The name of each typed key that <see cref="CreateArguments"/> makes.</summary>
    public const string KeyName = "orders";

    public static IEnumerable<MethodInfo> Of(Type holder)
    {
        return holder
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(method =>
                method.IsGenericMethodDefinition
                    ? method.MakeGenericMethod([.. method.GetGenericArguments().Select(_ => typeof(string))])
                    : method
            );
    }

    /// <summary>
    /// Every other argument is null or zero too, so only a member that checks its receiver before anything else names it.
    /// </summary>
    public static async Task ShouldCheckTheReceiverFirstAsync(Type holder)
    {
        var methods = Of(holder).ToList();

        methods.Should().NotBeEmpty();

        foreach (var method in methods)
        {
            var parameters = method.GetParameters();

            await FluentActions
                .Awaiting(() => InvokeAsync(method, new object?[parameters.Length]))
                .Should()
                .ThrowAsync<ArgumentNullException>($"{method} has no receiver")
                .WithParameterName(parameters[0].Name!);
        }
    }

    /// <summary>
    /// Calls each member that takes a typed key on a substitute, and expects one call of the string member with the same
    /// name, the formed key, and the caller's other arguments in their order.
    /// </summary>
    public static async Task ShouldForwardToTheStringMemberAsync(
        IEnumerable<MethodInfo> methods,
        Func<Type, object> createReceiver,
        CancellationToken cancellationToken
    )
    {
        foreach (var method in methods)
        {
            var receiver = createReceiver(method.GetParameters()[0].ParameterType);
            var arguments = CreateArguments(method, receiver, cancellationToken);

            await InvokeAsync(method, arguments);

            receiver
                .ReceivedCalls()
                .Where(call => string.Equals(call.GetMethodInfo().Name, method.Name, StringComparison.Ordinal))
                .Should()
                .ContainSingle($"{method} forwards once")
                .Which.GetArguments()
                .Select(Flatten)
                .Should()
                .ContainInOrder(GetForwarded(method, arguments), $"{method} forwards what it was given");
        }
    }

    /// <summary>The arguments after the receiver, with the typed key and its value replaced by the string they form.</summary>
    public static IEnumerable<object?> GetForwarded(MethodInfo method, object?[] arguments)
    {
        // Only a typed key that takes a value has a second constructor, for the function that formats the value.
        var takesValue = method.GetParameters()[1].ParameterType.GetConstructors().Length > 1;

        return takesValue
            ? [$"{KeyName}:{Flatten(arguments[2])}", .. arguments.Skip(3).Select(Flatten)]
            : [KeyName, .. arguments.Skip(2).Select(Flatten)];
    }

    /// <summary>Makes a receiver, and one value for each other parameter that a swapped or dropped argument would show.</summary>
    public static object?[] CreateArguments(MethodInfo method, object receiver, CancellationToken cancellationToken)
    {
        return
        [
            receiver,
            .. method
                .GetParameters()
                .Skip(1)
                .Select((parameter, index) => _Create(parameter, index, cancellationToken)),
        ];
    }

    /// <summary>Writes a sequence of strings as one string, so two lists of arguments compare by value.</summary>
    public static object? Flatten(object? argument)
    {
        return argument switch
        {
            string text => text,
            IEnumerable<KeyValuePair<string, string>> pairs => string.Join(
                ',',
                pairs.Select(pair => $"{pair.Key}={pair.Value}")
            ),
            IEnumerable<string> texts => string.Join(',', texts),
            _ => argument,
        };
    }

    public static async Task InvokeAsync(MethodInfo method, object?[] arguments)
    {
        var result = method.Invoke(null, BindingFlags.DoNotWrapExceptions, binder: null, arguments, culture: null);

        if (result is ValueTask valueTask)
        {
            await valueTask;
        }
        else if (result is Task task)
        {
            await task;
        }
        else if (result?.GetType().GetMethod(nameof(ValueTask.AsTask)) is { } asTask)
        {
            await (Task)asTask.Invoke(result, null)!;
        }
    }

    private static object? _Create(ParameterInfo parameter, int index, CancellationToken cancellationToken)
    {
        var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;

        return type switch
        {
            _ when type == typeof(string) => $"{parameter.Name}{index}",
            _ when type == typeof(int) => index + 1,
            _ when type == typeof(long) => index + 1L,
            _ when type == typeof(double) => index + 1D,
            _ when type == typeof(TimeSpan) => TimeSpan.FromMinutes(index + 1),
            _ when type == typeof(CancellationToken) => cancellationToken,
            _ when type == typeof(IEnumerable<string>) => new[] { $"{parameter.Name}{index}" },
            _ when type == typeof(IReadOnlyDictionary<string, string>) => new Dictionary<string, string>(
                StringComparer.Ordinal
            )
            {
                [$"{parameter.Name}{index}"] = "value",
            },
            { IsInterface: true } => Substitute.For([type], []),
            _ when type.IsSubclassOf(typeof(Delegate)) => Substitute.For([type], []),
            _ when type.GetConstructor([typeof(string)]) is { } named => named.Invoke([KeyName]),
            _ => Activator.CreateInstance(type),
        };
    }
}
