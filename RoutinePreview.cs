#nullable enable
using System;
using System.Collections.Generic;

namespace RuntimeNPCEditor;

// Temporary, per-selection rows only. Keys match the per-save override keys;
// a repeated action remains one editable action, not 24 independent edits.
internal sealed class RoutinePreview<T> where T : class
{
    private readonly Func<T, string> keyOf;
    private readonly Action<T, string, bool> append;
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);

    internal RoutinePreview(Func<T, string> keyOf, Action<T, string, bool> append)
    {
        this.keyOf = keyOf;
        this.append = append;
    }

    internal void Add(T? routine, string source, bool active = false)
    {
        if (routine != null && seen.Add(keyOf(routine)))
            append(routine, source, active);
    }

    internal void AddSchedule<TState>(bool custom, Func<int, T?> lookup,
        Func<TState> capture, Action<TState> restore)
    {
        // The custom branch executes arbitrary Lua. Read possibleRoutines
        // instead, even when a dynamic NPC has no definitions yet.
        if (custom)
            return;
        TState state = capture();
        try
        {
            for (int hour = 0; hour < 24; hour++)
            {
                T? routine = lookup(hour);
                if (routine != null)
                    Add(routine, hour.ToString("00") + ":00");
            }
        }
        finally
        {
            restore(state);
        }
    }

    internal void AddSaved<TEdit>(Dictionary<string, TEdit> edits, Func<string, TEdit, T> preview)
    {
        foreach (var pair in edits)
            if (seen.Add(pair.Key))
                append(preview(pair.Key, pair.Value), "SAVED", false);
    }
}
