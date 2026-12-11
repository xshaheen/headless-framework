// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Context;

namespace Headless.EntityFramework;

/// <summary>Per-entity actor overrides set by <see cref="Microsoft.EntityFrameworkCore.ChangeTracking.HeadlessEntityEntryExtensions.StampAs{TEntry}"/>.</summary>
internal static class HeadlessEntryStampActors
{
    // Keyed weakly by the entity instance: an override lives at most as long as the entity, with no cleanup step for a
    // context that is disposed or a save that never happens.
    private static readonly ConditionalWeakTable<object, StrongBox<StampActor>> _Overrides = [];

    public static void Set(object entity, StampActor actor) => _Overrides.AddOrUpdate(entity, new(actor));

    public static bool TryGet(object entity, out StampActor actor)
    {
        if (_Overrides.TryGetValue(entity, out var box))
        {
            actor = box.Value;
            return true;
        }

        actor = default;
        return false;
    }

    public static void Remove(object entity) => _Overrides.Remove(entity);
}
