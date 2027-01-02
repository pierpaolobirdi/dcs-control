namespace DcsVr.Core.Bindings;

/// <summary>How an action stands in DCS.</summary>
/// <param name="On">Null when nobody says.</param>
/// <param name="Switches">How often a key switched it: another number after a press is its answer.</param>
internal readonly record struct ActionState(bool? On, int Switches);

/// <summary>The actions of the <see cref="KeyPress.Hold"/> combinations: on while held, off when let go. The modules only know
/// a press that switches, so this presses until the action stands as it should: one that is on already is not
/// switched, and a tap ends off although a module takes one switch every 300 ms. Where no module says how it stands, it presses
/// once as the combination goes down and once as it is let go. DLSS 5 and the headset panel refuse a press while another window
/// is in front of DCS: what was refused waits until DCS is in front again.</summary>
/// <remarks><see cref="Set"/> comes from the reader's thread and never waits for a press; <see cref="Poll"/> is the presser's.</remarks>
internal sealed class HeldActions(Func<string, ActionState> stateOf, Func<KeyBinding, BridgePress> press, Action<KeyBinding> gaveUp, Func<bool> dcsInFront, Func<long>? clock = null)
{
    /// <summary>Between two presses of an action, in milliseconds: more than the modules' own 300.</summary>
    internal const int Gap = 350;
    /// <summary>How long an answer is waited for: the first start of DLSS 5 can hold the frame that switches it.</summary>
    internal const int Patience = 3000;
    /// <summary>More for off: nothing is left on because DCS was busy.</summary>
    internal const int Look = 15, MostTries = 5, MostTriesOff = 30;

    private sealed class Entry
    {
        public required KeyBinding Binding;
        public bool Wanted, Settled, PressedOn, Refused;
        public int Tries;
        public long PressedAt = long.MinValue / 2;
        public int? Before; // the switches before a press that has no answer yet
    }

    private readonly Func<long> _now = clock ?? (() => Environment.TickCount64);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = [];

    public void Set(KeyBinding binding, bool on)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(binding.Action, out var entry)) _entries[binding.Action] = entry = new() { Binding = binding };
            entry.Binding = binding; entry.Wanted = on; entry.Settled = false; entry.Tries = 0; entry.Refused = false;
        }
    }

    /// <summary>Another DCS, or none: what was held belongs to the one before.</summary>
    public void Clear() { lock (_lock) _entries.Clear(); }

    /// <summary>Presses what is due. False when every action stands as it should.</summary>
    public bool Poll()
    {
        Entry[] open; lock (_lock) open = [.. _entries.Values.Where(e => !e.Settled)];
        foreach (var entry in open)
        {
            KeyBinding binding; ActionState state; bool given;
            lock (_lock)
            {
                binding = entry.Binding; state = stateOf(binding.Action);
                if (entry.Before is { } before && state.On is not null && state.Switches == before)
                {
                    if (_now() - entry.PressedAt < Patience) continue;
                    entry.Refused = true;
                }
                entry.Before = null;
                if ((state.On ?? entry.PressedOn) == entry.Wanted) { entry.Settled = true; if (state.On is not null) entry.PressedOn = false; continue; }
                if (_now() - entry.PressedAt < Gap) continue;
                if (entry.Refused && !dcsInFront()) continue;
                given = entry.Settled = entry.Tries++ >= (entry.Wanted ? MostTries : MostTriesOff);
            }
            if (given) { gaveUp(binding); continue; }
            var done = press(binding); // may take a second: the reader goes on
            lock (_lock)
            {
                entry.PressedAt = _now();
                if (done != BridgePress.Pressed) continue;
                if (state.On is not null) entry.Before = state.Switches; else entry.PressedOn = !entry.PressedOn;
            }
        }
        lock (_lock) return _entries.Values.Any(e => !e.Settled);
    }
}
