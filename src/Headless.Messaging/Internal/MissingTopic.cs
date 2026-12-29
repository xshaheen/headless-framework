// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Hosting;

namespace Headless.Messaging.Internal;

/// <summary>Says how to give a message type the topic that this host does not know.</summary>
internal static class MissingTopic
{
    /// <summary>
    /// The two ways, as sentences: declare a topic, or add the module of the project that declares it. The module is named
    /// when the project of <paramref name="messageType"/> has one that the host can name.
    /// </summary>
    public static string DescribeFix(Type messageType)
    {
        var module = messageType.Assembly.GetCustomAttribute<ModuleManifestAttribute>()?.Module;
        var call = module is { IsVisible: true } ? $", with services.AddModule<{module.FullName}>()" : "";

        return "If a project already declares one, add that project's module"
            + $"{call}. If none does, declare it in the project that owns the type, or beside the consumer when another "
            + $"service publishes it under that name: {_DescribeField(messageType)}";
    }

    // The host's build names the same line.
    private static string _DescribeField(Type messageType)
    {
        var element = messageType;

        while (element.IsArray)
        {
            element = element.GetElementType()!;
        }

        var name = element.Name.Split('`')[0];

        return $"public static readonly CommittedTopic<{_NameOf(messageType)}> {name} = new(\"the.name\");";
    }

    private static string _NameOf(Type type)
    {
        return type.IsArray ? $"{_NameOf(type.GetElementType()!)}[]"
            : type.IsGenericType
                ? $"{type.Name.Split('`')[0]}<{string.Join(", ", type.GetGenericArguments().Select(_NameOf))}>"
            : type.Name;
    }
}
