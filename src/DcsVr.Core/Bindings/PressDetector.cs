using System.Text.Json.Serialization;

namespace DcsVr.Core.Bindings;

/// <summary>How a combination is pressed. One combination can have an action for each of the first three. With Hold its action
/// is on while the combination is held, from its time on, and off when it is let go, and it has no other.</summary>
public enum KeyPress { Normal, Long, Double, Hold }

/// <summary>For how long a long press is held, how soon after the first press of a double one the second goes down, and how
/// long a While Held is held before it turns on (a button touched by accident does nothing), in milliseconds. Gap: for a
/// controller that sends pulses while a button is held, the pause between two that still counts as held; 0, none, for one
/// that says so all the time, as they normally do. The same for every combination of this PC.</summary>
public sealed record PressTimes(int Long = PressTimes.LongDefault, int Double = PressTimes.DoubleDefault, int Hold = PressTimes.HoldDefault, int Gap = 0)
{
    public const int LongDefault = 500, LongLeast = 200, LongMost = 2000, DoubleDefault = 300, DoubleLeast = 100, DoubleMost = 1000, HoldDefault = 200, HoldMost = 1000, GapMost = 500;
    public static PressTimes Default { get; } = new();

    public int Of(KeyPress press) => press switch { KeyPress.Long => Long, KeyPress.Double => Double, KeyPress.Hold => Hold, _ => 0 };
    [JsonIgnore] public string? Problem => Long is < LongLeast or > LongMost ? $"A long press takes {LongLeast} to {LongMost} ms."
        : Double is < DoubleLeast or > DoubleMost ? $"The second press of a double one comes within {DoubleLeast} to {DoubleMost} ms."
        : Hold is < 0 or > HoldMost ? $"While Held turns on after 0 to {HoldMost} ms."
        : Gap is < 0 or > GapMost ? $"The pause between pulses is 0 to {GapMost} ms." : null;
}

/// <summary>An action to do now.</summary>
/// <param name="Held">Its combination is still held. For <see cref="KeyPress.Hold"/>: on, or off again.</param>
public readonly record struct FiredBinding(KeyBinding Binding, bool Held);

/// <summary>Tells a normal, a long and a double press of the same combination apart. A combination with a normal press alone
/// acts as it goes down. With a long or a double one beside it, it acts once it is known which it was: let go before the long
/// press is due, or no second press in time. A long press acts when its time is over, still held; a double one as it goes
/// down again. What decides is how the combination was pressed: what is held or let go afterwards changes nothing.</summary>
/// <remarks>Of one thread: every change of the inputs goes to <see cref="Apply"/>, and <see cref="Look"/> is called all the
/// time, which is what notices that a time is over.</remarks>
public sealed class PressDetector
{
    /// <summary>Not called for so long, the PC was busy or asleep: when a combination was let go is not known, so what was
    /// held then is forgotten.</summary>
    internal const int Stalled = 250;

    /// <summary>A combination whose press is not decided: held since <paramref name="at"/>, or let go then.</summary>
    private sealed class Pending(KeyBinding[] bindings, long at)
    {
        public readonly KeyBinding[] Bindings = bindings;
        public long At = at;
        public bool LetGo;
        public KeyBinding? With(KeyPress press) => Array.Find(Bindings, b => b.Press == press);
        public bool Of(KeyBinding binding) => Bindings[0].SameInputs(binding);
    }

    private readonly List<Pending> _pending = [];
    /// <summary>A <see cref="KeyPress.Hold"/> combination held now: on once its time is over. LetGo: when it was, while the
    /// next pulse may still come (<see cref="PressTimes.Gap"/>).</summary>
    private sealed class Holding(KeyBinding binding, long since) { public readonly KeyBinding Binding = binding; public readonly long Since = since; public long? LetGo; public bool On; }
    private readonly List<Holding> _holding = [];
    /// <summary>Those that were on and are in use no more: still to be told off.</summary>
    private readonly List<KeyBinding> _dropped = [];
    private IReadOnlyList<KeyBinding>? _bindings;
    private PressTimes _times = PressTimes.Default;
    private long _last = long.MinValue;

    /// <summary>The combinations in use. Others than before: a press under way is forgotten, and what
    /// was on for being held goes off.</summary>
    public void Use(IReadOnlyList<KeyBinding> bindings, PressTimes times)
    {
        if (ReferenceEquals(bindings, _bindings) && times == _times) return;
        _bindings = bindings; _times = times; _pending.Clear();
        foreach (var held in _holding.Where(h => !bindings.Any(b => b.Action == h.Binding.Action && b.Press == KeyPress.Hold && b.SameInputs(h.Binding))).ToArray()) { _holding.Remove(held); if (held.On) _dropped.Add(held.Binding); }
    }

    /// <summary>Nothing is held any more, and nothing waits.</summary>
    public void Clear() { _pending.Clear(); _holding.Clear(); _dropped.Clear(); }

    /// <param name="completed">The combinations the change completes (<see cref="BindingMatcher.Completed"/>).</param>
    /// <param name="devices">The controllers connected now.</param>
    public IReadOnlyList<FiredBinding> Apply(InputChange change, IReadOnlyList<KeyBinding> completed, long now, IReadOnlyCollection<InputDevice> devices)
    {
        var fired = new List<FiredBinding>(); Advance(now, _ => true, fired);
        if (!change.Down)
        {
            LetGo(h => h.Inputs.Any(i => BindingMatcher.Is(i, change.Input, devices)), now, fired);
            foreach (var pending in _pending.Where(p => !p.LetGo && p.Bindings[0].Inputs.Any(i => BindingMatcher.Is(i, change.Input, devices))).ToArray())
                if (pending.With(KeyPress.Double) is not null) { pending.LetGo = true; pending.At = now; }
                else { _pending.Remove(pending); Fire(pending.With(KeyPress.Normal), false, fired); }
            return fired;
        }
        foreach (var same in Groups(completed))
        {
            // Button 5 was on its way to a long press, and with button 3 it is another combination.
            _pending.RemoveAll(p => !p.LetGo && same[0].Extends(p.Bindings[0]));
            _holding.RemoveAll(h => !h.On && same[0].Extends(h.Binding));
            if (Array.Find(same, b => b.Press == KeyPress.Hold) is { } hold)
            {
                if (_holding.Find(h => h.Binding.Action == hold.Action) is { } still) { still.LetGo = null; continue; }
                var holding = new Holding(hold, now) { On = _times.Hold == 0 };
                _holding.Add(holding); if (holding.On) Fire(hold, true, fired);
                continue;
            }
            var before = _pending.Find(p => p.Of(same[0]));
            if (before is not null) _pending.Remove(before);
            if (before is { LetGo: true }) Fire(before.With(KeyPress.Double), true, fired);
            else if (same.All(b => b.Press == KeyPress.Normal)) foreach (var binding in same) Fire(binding, true, fired);
            else _pending.Add(new(same, now));
        }
        return fired;
    }

    /// <summary>What became due since the last call.</summary>
    /// <param name="held">Whether a combination is still held: a controller that is unplugged says no more.</param>
    public IReadOnlyList<FiredBinding> Look(long now, Func<KeyBinding, bool> held)
    {
        if (_pending.Count + _holding.Count + _dropped.Count == 0) { _last = now; return []; }
        var fired = new List<FiredBinding>(); Advance(now, held, fired);
        // Only here: one let go while the PC was busy is not turned on to be turned off. One still held after that is.
        foreach (var holding in _holding.Where(h => !h.On && h.LetGo is null && now - h.Since >= _times.Hold)) { holding.On = true; Fire(holding.Binding, true, fired); }
        return fired;
    }

    private void Advance(long now, Func<KeyBinding, bool> held, List<FiredBinding> fired)
    {
        var stalled = _last != long.MinValue && now - _last > Stalled; _last = now;
        foreach (var dropped in _dropped) Fire(dropped, false, fired);
        _dropped.Clear(); LetGo(h => !held(h), now, fired);
        foreach (var pending in _pending.ToArray())
        {
            var over = now - pending.At >= (pending.LetGo ? _times.Double : _times.Long);
            if (pending.LetGo ? !over : !stalled && held(pending.Bindings[0]) && !over) continue;
            _pending.Remove(pending);
            if (pending.LetGo) Fire(pending.With(KeyPress.Normal), false, fired);
            // Held for so long it is not the first of a double press either: without a long one, it is a normal press.
            else if (over && !stalled && held(pending.Bindings[0])) Fire(pending.With(KeyPress.Long) ?? pending.With(KeyPress.Normal), true, fired);
        }
    }

    private void LetGo(Func<KeyBinding, bool> which, long now, List<FiredBinding> fired)
    {
        foreach (var held in _holding.Where(h => h.LetGo is null && which(h.Binding))) held.LetGo = now;
        foreach (var held in _holding.Where(h => now - h.LetGo >= _times.Gap).ToArray()) { _holding.Remove(held); if (held.On) Fire(held.Binding, false, fired); }
    }

    private static void Fire(KeyBinding? binding, bool held, List<FiredBinding> fired) { if (binding is not null) fired.Add(new(binding, held)); }

    /// <summary>The combinations of the same inputs together, in any order of them.</summary>
    private static IEnumerable<KeyBinding[]> Groups(IReadOnlyList<KeyBinding> bindings)
    {
        for (var i = 0; i < bindings.Count; i++)
            if (!bindings.Take(i).Any(bindings[i].SameInputs)) yield return [.. bindings.Skip(i).Where(bindings[i].SameInputs)];
    }
}
