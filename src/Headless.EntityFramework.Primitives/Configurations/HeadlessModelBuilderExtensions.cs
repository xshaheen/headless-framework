// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.EntityFrameworkCore;

public static class HeadlessModelBuilderExtensions
{
    /// <summary>
    /// Applies configuration from all <see cref="IEntityTypeConfiguration{T}" />
    /// instances that are defined in provided assembly and satisfy provided predicate,
    /// resolving constructor dependencies from <paramref name="serviceProvider" />.
    /// </summary>
    [RequiresUnreferencedCode(
        "This API isn't safe for trimming, since it searches for types in an arbitrary assembly."
    )]
    public static ModelBuilder ApplyConfigurationsFromAssembly(
        this ModelBuilder builder,
        Assembly assembly,
        IServiceProvider serviceProvider,
        Func<Type, bool>? predicate = null
    )
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(assembly);
        Argument.IsNotNull(serviceProvider);

        var methodInfo = typeof(ModelBuilder)
            .GetMethods()
            .Single(info =>
                info is { Name: nameof(ModelBuilder.ApplyConfiguration), ContainsGenericParameters: true }
                && info.GetParameters().SingleOrDefault()?.ParameterType.GetGenericTypeDefinition()
                    == typeof(IEntityTypeConfiguration<>)
            );

        foreach (
            var typeInfo in assembly.GetConstructibleDefinedTypes().OrderBy(t => t.FullName, StringComparer.Ordinal)
        )
        {
            if (!typeInfo.IsValueType && typeInfo.GetConstructors().Length == 0)
            {
                continue;
            }

            if (predicate is not null && !predicate(typeInfo))
            {
                continue;
            }

            object? instance = null;

            foreach (var @interface in typeInfo.GetInterfaces())
            {
                if (
                    @interface.IsGenericType
                    && @interface.GetGenericTypeDefinition() == typeof(IEntityTypeConfiguration<>)
                )
                {
                    instance ??= ActivatorUtilities.CreateInstance(serviceProvider, typeInfo);
                    methodInfo.MakeGenericMethod(@interface.GenericTypeArguments[0]).Invoke(builder, [instance]);
                }
            }
        }

        return builder;
    }
}
