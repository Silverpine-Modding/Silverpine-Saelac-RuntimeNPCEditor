#nullable enable
using System;
using System.Collections.Generic;

namespace RuntimeNPCEditor;

// Track only entries installed by this editor. Never replace the whole game's
// list with an old snapshot: other mods can add or replace entries at runtime.
internal sealed class KnowledgeOverlay<T> where T : class
{
    private readonly List<(T installed, T? original)> changes = new();
    private List<T>? current;
    private int count;
    private object? revision;
    private string player = "";

    internal bool IsCurrent(List<T> entries, object version, string playerName)
    {
        if (!ReferenceEquals(entries, current) || count != entries.Count
            || !ReferenceEquals(revision, version) || playerName != player)
            return false;
        foreach (var change in changes)
            if (IndexOf(entries, change.installed) < 0)
                return false;
        return true;
    }

    internal void Install(List<T> entries, int index, T replacement)
    {
        if (index < 0)
        {
            changes.Add((replacement, null));
            entries.Add(replacement);
        }
        else
        {
            changes.Add((replacement, entries[index]));
            entries[index] = replacement;
        }
    }

    internal void Finish(List<T> entries, object version, string playerName)
    {
        current = entries;
        count = entries.Count;
        revision = version;
        player = playerName;
    }

    internal List<T> Originals(List<T> entries)
    {
        var result = new List<T>(entries);
        Undo(result);
        return result;
    }

    internal void Clear(List<T> entries)
    {
        Undo(entries);
        changes.Clear();
        current = null;
        revision = null;
    }

    private void Undo(List<T> entries)
    {
        for (int i = changes.Count - 1; i >= 0; i--)
        {
            var change = changes[i];
            int index = IndexOf(entries, change.installed);
            if (index < 0)
                continue;
            if (change.original == null)
                entries.RemoveAt(index);
            else
                entries[index] = change.original;
        }
    }

    private static int IndexOf(List<T> entries, T target)
    {
        for (int i = 0; i < entries.Count; i++)
            if (ReferenceEquals(entries[i], target))
                return i;
        return -1;
    }
}
