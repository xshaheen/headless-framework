// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>
/// Tells a loop over every service of one contract which entries are a second registration of one class, such as a
/// validator that the generated module and a line of the host both register.
/// </summary>
internal static class RepeatedService
{
    /// <summary>
    /// Whether the entry at <paramref name="index"/> is the module's object of a class that somebody also registered
    /// another way, so that the loop skips it.
    /// </summary>
    /// <remarks>
    /// <see cref="ModuleServices.AddRole{TService,TImplementation}"/> hands out the object that the container holds for
    /// the class itself, and that is what tells it from an object somebody made. An object that somebody made always
    /// runs, because its arguments may differ. For a class that somebody registered as transient the container has no such
    /// object, so nothing tells its entries apart and all of them run. Nothing is allocated, and the container is asked
    /// only when two entries have one class.
    /// </remarks>
    public static bool IsRepeated<TService>(this IReadOnlyList<TService> all, int index, IServiceProvider services)
        where TService : class
    {
        var current = all[index];
        var type = current.GetType();
        object? own = null;

        for (var other = 0; other < all.Count; other++)
        {
            if (other == index || all[other].GetType() != type)
            {
                continue;
            }

            own ??= services.GetService(type);

            if (!ReferenceEquals(current, own))
            {
                return false;
            }

            // Of several entries that are all the container's one object, the last runs.
            if (!ReferenceEquals(all[other], own) || other > index)
            {
                return true;
            }
        }

        return false;
    }
}
