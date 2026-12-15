// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Api;

namespace ConformanceHost;

/// <summary>An in-memory resource with a version, so a write can be made conditional on the tag a read returned.</summary>
public sealed class NoteStore
{
    private readonly ConcurrentDictionary<Guid, NoteView> _notes = new();
    private readonly Lock _writeLock = new();

    public NoteView Create(string text)
    {
        var note = new NoteView(Guid.CreateVersion7(), text, Version: 1);
        _notes[note.Id] = note;

        return note;
    }

    public NoteView? Find(Guid id) => _notes.GetValueOrDefault(id);

    /// <summary>Replaces the text when <paramref name="expected"/> is the note's current tag.</summary>
    /// <exception cref="PreconditionFailedException">The note changed since the caller read the tag.</exception>
    public NoteView? Update(Guid id, string text, EntityTag expected)
    {
        lock (_writeLock)
        {
            if (!_notes.TryGetValue(id, out var current))
            {
                return null;
            }

            if (current.GetEntityTag() != expected)
            {
                throw new PreconditionFailedException("The note changed since its entity tag was read.");
            }

            var updated = current with { Text = text, Version = current.Version + 1 };
            _notes[id] = updated;

            return updated;
        }
    }
}

/// <summary>A note as the API returns it; its entity tag is its version.</summary>
public sealed record NoteView(Guid Id, string Text, uint Version) : IHasEntityTag
{
    public EntityTag GetEntityTag() => EntityTag.FromUInt32(Version);
}
